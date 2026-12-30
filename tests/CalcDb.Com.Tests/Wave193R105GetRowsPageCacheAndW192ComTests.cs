using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Foundation;
using System.Text.Json;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 193 Track 2 COM DAO tests (<c>R-CURSOR-1</c>, <c>R-DAO-1</c>, <c>R-COMPLEX-1</c>, <c>II-03</c>, <c>II-15</c>):
/// <list type="bullet">
/// <item>Lift <c>NotModelled.GetRowsCountCeiling</c> up to <c>65,536</c> rows across all 4 DAO cursor types
/// (<c>dbOpenForwardOnly=8</c>, <c>dbOpenSnapshot=4</c>, <c>dbOpenDynaset=2</c>, <c>dbOpenTable=1</c>) and <c>1..N</c>
/// columns on ACCDB and Jet 4 MDB, with <c>GetRows(int.MaxValue)</c> failing DAO <c>3035</c> (<c>0x800A0BDB</c>)
/// leaving <c>EOF=False</c>
/// (<c>evidence/r-q105-ready-gate/dao-getrows-large-blocks-and-ceilings-accdb-mdb</c>, <c>745e81e868.a1</c>).</item>
/// <item>Demand-allocated <see cref="PageCache"/> (<c>16,384</c>-frame cap) on uncompacted <c>&gt;300</c>-page ACCDB:
/// zero post-warmup cache misses and zero evictions across mixed-order <c>Seek</c> and index walk.</item>
/// <item>Wave 192 <c>r-q104</c> <c>Field.Attributes</c> on ACCDB <c>IIf</c> expression projections (<c>2</c> for
/// <c>GUID=15</c>, <c>Binary/VarBinary/LongBinary=9</c>, <c>BigInt=16</c>, <c>DateTime2=26</c>; <c>1</c> for
/// <c>Dec18-&gt;Double=7</c> and <c>Null</c> literal)
/// (<c>evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb</c>, <c>db321fee93.a1</c>
/// calls <c>201..299</c> and <c>554..595</c>).</item>
/// <item>Wave 192 <c>r-q103</c> full COM DAO replay of Attachment edge blobs (<c>0</c>-byte <c>empty.bin</c>,
/// incompressible 512B <c>incomp.bin</c>, compressible 512B <c>rep.txt</c>, flag-0 uncompressed <c>raw.zip</c>,
/// multi-attachment add/dup <c>3820</c>/delete/edit, <c>FieldSize</c>/<c>GetChunk</c>/<c>SaveToFile</c>, flattened SQL),
/// 7-edit <c>AppendOnly</c> history + <c>CompactDatabase</c> roundtrip
/// (<c>evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb</c>, <c>e8f4a78f50.a1</c>
/// calls <c>1..477</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave193R105GetRowsPageCacheAndW192ComTests : IDisposable
{
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const string GeneralLocale = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private static ulong s_nextBinding = 0xDA0_1930;

    private readonly string _tempDir;
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = [];
    private readonly List<nint> _cells = [];

    public Wave193R105GetRowsPageCacheAndW192ComTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w193-t2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i] != 0)
            {
                Marshal.Release(_held[i]);
            }
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Type == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if (v->Type == (VarType.Array | VarType.UI1) && v->Pointer != 0)
            {
                OwnedVariant.TakeArray(v->Pointer, VarType.UI1).Dispose();
            }
            NativeMemory.Free(v);
        }
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup for temp test files.
        }
    }

    // =========================================================================
    // Deliverable 1: r-q105 DAO GetRows large blocks & int.MaxValue -> 3035
    // =========================================================================

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void R_q105_dao_getrows_large_blocks_and_int_max_3035_across_all_four_cursors(int dbVersion, string ext)
    {
        // evidence/r-q105-ready-gate/dao-getrows-large-blocks-and-ceilings-accdb-mdb (745e81e868.a1):
        // calls 4..254 (ACCDB) & 255..470 (Jet 4 MDB).
        string dbPath = Path.Combine(_tempDir, $"q105-getrows{ext}");
        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", dbPath, GeneralLocale, dbVersion));

        OkVoid(Method(db, "Execute",
            "CREATE TABLE T6 (ID LONG CONSTRAINT PK_T6 PRIMARY KEY, S1 LONG, D1 DATETIME, A1 DOUBLE, T1 TEXT(20), B1 YESNO)",
            DbFailOnError));
        for (int i = 1; i <= 12; i++)
        {
            string b = (i % 2 == 1) ? "-1" : "0";
            OkVoid(Method(db, "Execute",
                $"INSERT INTO T6 VALUES ({i}, {100 + i}, #2025-01-{i:00}#, {i * 10 + 0.5:0.0}, 'r{i:00}', {b})",
                DbFailOnError));
        }

        // All 3 SELECT cursor types (ForwardOnly=8, Snapshot=4, Dynaset=2) across 1, 2, 3, and 6 columns:
        (string Sql, int Cols, bool TestMax)[] selectCases =
        [
            ("SELECT ID FROM T6 ORDER BY ID", 1, true),
            ("SELECT ID, S1 FROM T6 ORDER BY ID", 2, false),
            ("SELECT ID, S1, D1 FROM T6 ORDER BY ID", 3, false),
            ("SELECT ID, S1, D1, A1, T1, B1 FROM T6 ORDER BY ID", 6, true),
        ];

        foreach (int rsType in new[] { 8, 4, 2 })
        {
            foreach (var c in selectCases)
            {
                foreach (int count in new[] { 4096, 10_000, 65_536 })
                {
                    SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", c.Sql, rsType));
                    using (OwnedVariant grid = TakeArray(Ok(Method(rs, "GetRows", count))))
                    {
                        Assert.Equal([(0, c.Cols), (0, 12)], SafeArrays.Shape(grid.Pointer->Pointer));
                        NativeVariant* firstId = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                        NativeVariant* lastId = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 11);
                        Assert.Equal(1, (int)firstId->Int64);
                        Assert.Equal(12, (int)lastId->Int64);
                    }
                    Assert.True(BoolVal(Ok(Get(rs, "EOF"))));
                    OkVoid(Method(rs, "Close"));
                }

                if (c.TestMax)
                {
                    SelectRecordsetObject rsMax = As<SelectRecordsetObject>(Method(db, "OpenRecordset", c.Sql, rsType));
                    AssertDaoError(Method(rsMax, "GetRows", int.MaxValue), 3035, "DAO.Recordset", publishesErrorInfo: false);
                    Assert.False(BoolVal(Ok(Get(rsMax, "EOF"))));
                    OkVoid(Method(rsMax, "Close"));
                }
            }
        }

        // Table-type cursor (dbOpenTable=1) across 4096, 10000, 65536, and int.MaxValue -> 3035 leaving EOF=False.
        foreach (int count in new[] { 4096, 10_000, 65_536 })
        {
            DaoRecordsetObject trs = As<DaoRecordsetObject>(Method(db, "OpenRecordset", "T6", 1));
            using (OwnedVariant grid = TakeArray(Ok(Method(trs, "GetRows", count))))
            {
                Assert.Equal([(0, 6), (0, 12)], SafeArrays.Shape(grid.Pointer->Pointer));
            }
            Assert.True(BoolVal(Ok(Get(trs, "EOF"))));
            OkVoid(Method(trs, "Close"));
        }

        DaoRecordsetObject trsMax = As<DaoRecordsetObject>(Method(db, "OpenRecordset", "T6", 1));
        AssertDaoError(Method(trsMax, "GetRows", int.MaxValue), 3035, "DAO.Recordset", publishesErrorInfo: false);
        Assert.False(BoolVal(Ok(Get(trsMax, "EOF"))));
        // r-q124-getrows-ceiling: exact 6-col x64 3035 threshold (29_826_162) and shrunk middle-band 1_000_001.
        AssertDaoError(Method(trsMax, "GetRows", 29_826_162), 3035, "DAO.Recordset", publishesErrorInfo: false);
        Assert.False(BoolVal(Ok(Get(trsMax, "EOF"))));
        using (OwnedVariant midGrid = TakeArray(Ok(Method(trsMax, "GetRows", 1_000_001))))
        {
            Assert.Equal([(0, 6), (0, 12)], SafeArrays.Shape(midGrid.Pointer->Pointer));
        }
        Assert.True(BoolVal(Ok(Get(trsMax, "EOF"))));
        OkVoid(Method(trsMax, "Close"));

        // ACCDB T400 (calls 18..40, 241..252): 400 rows in one GetRows(4096) call and two-block 250 + 250 = 250 + 150.
        if (dbVersion == DbVersion120)
        {
            OkVoid(Method(db, "Execute", "CREATE TABLE H20 (N LONG CONSTRAINT PK_H20 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 20; n++)
            {
                OkVoid(Method(db, "Execute", $"INSERT INTO H20 VALUES ({n})", DbFailOnError));
            }
            OkVoid(Method(db, "Execute", "CREATE TABLE T400 (ID LONG CONSTRAINT PK_T400 PRIMARY KEY, S1 LONG, A1 DOUBLE)", DbFailOnError));
            OkVoid(Method(db, "Execute",
                "INSERT INTO T400 (ID, S1, A1) SELECT a.N * 20 + b.N + 1, a.N + 1, (a.N * 20 + b.N + 1) * 1.25 FROM H20 AS a, H20 AS b ORDER BY a.N, b.N",
                DbFailOnError));

            SelectRecordsetObject rsAll = As<SelectRecordsetObject>(Method(db, "OpenRecordset",
                "SELECT ID, S1, A1 FROM T400 ORDER BY ID", 8));
            using (OwnedVariant gridAll = TakeArray(Ok(Method(rsAll, "GetRows", 4096))))
            {
                Assert.Equal([(0, 3), (0, 400)], SafeArrays.Shape(gridAll.Pointer->Pointer));
                Assert.Equal(1, (int)((NativeVariant*)SafeArrays.ElementPointer(gridAll.Pointer->Pointer, 0, 0))->Int64);
                Assert.Equal(400, (int)((NativeVariant*)SafeArrays.ElementPointer(gridAll.Pointer->Pointer, 0, 399))->Int64);
                Assert.Equal(500.0, ((NativeVariant*)SafeArrays.ElementPointer(gridAll.Pointer->Pointer, 2, 399))->Double);
            }
            Assert.True(BoolVal(Ok(Get(rsAll, "EOF"))));
            OkVoid(Method(rsAll, "Close"));

            SelectRecordsetObject rsBlk = As<SelectRecordsetObject>(Method(db, "OpenRecordset",
                "SELECT ID, S1, A1 FROM T400 ORDER BY ID", 8));
            using (OwnedVariant blk1 = TakeArray(Ok(Method(rsBlk, "GetRows", 250))))
            {
                Assert.Equal([(0, 3), (0, 250)], SafeArrays.Shape(blk1.Pointer->Pointer));
                Assert.Equal(1, (int)((NativeVariant*)SafeArrays.ElementPointer(blk1.Pointer->Pointer, 0, 0))->Int64);
                Assert.Equal(250, (int)((NativeVariant*)SafeArrays.ElementPointer(blk1.Pointer->Pointer, 0, 249))->Int64);
            }
            Assert.False(BoolVal(Ok(Get(rsBlk, "EOF"))));
            using (OwnedVariant blk2 = TakeArray(Ok(Method(rsBlk, "GetRows", 250))))
            {
                Assert.Equal([(0, 3), (0, 150)], SafeArrays.Shape(blk2.Pointer->Pointer));
                Assert.Equal(251, (int)((NativeVariant*)SafeArrays.ElementPointer(blk2.Pointer->Pointer, 0, 0))->Int64);
                Assert.Equal(13, (int)((NativeVariant*)SafeArrays.ElementPointer(blk2.Pointer->Pointer, 1, 0))->Int64);
                Assert.Equal(313.75, ((NativeVariant*)SafeArrays.ElementPointer(blk2.Pointer->Pointer, 2, 0))->Double);
                Assert.Equal(400, (int)((NativeVariant*)SafeArrays.ElementPointer(blk2.Pointer->Pointer, 0, 149))->Int64);
            }
            Assert.True(BoolVal(Ok(Get(rsBlk, "EOF"))));
            OkVoid(Method(rsBlk, "Close"));
        }

        OkVoid(Method(db, "Close"));
    }

    // =========================================================================
    // Deliverable 2: Uncompacted >300-page ACCDB PageCache zero misses & Seek
    // =========================================================================

    [Fact]
    public void Uncompacted_over_300_page_accdb_has_zero_cache_misses_and_evictions_after_warmup_on_mixed_seek_and_walk()
    {
        string dbPath = Path.Combine(_tempDir, "uncompacted-300p.accdb");
        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", dbPath, GeneralLocale, DbVersion120));

        // Build an uncompacted >300-page table: rows inserted in day-outer / series-inner order (each row ~220 bytes,
        // 4,500 rows => ~350+ data pages), indexed by (SeriesId, ObsDay) so walking one series jumps across pages!
        OkVoid(Method(db, "Execute",
            "CREATE TABLE Obs (SeriesId LONG, ObsDay LONG, Val DOUBLE, Pad TEXT(200), CONSTRAINT PK_Obs PRIMARY KEY (SeriesId, ObsDay))",
            DbFailOnError));

        string pad = new('X', 190);
        DaoRecordsetObject w = As<DaoRecordsetObject>(Method(db, "OpenRecordset", "Obs", 1));
        DispatchObject wf = As<DispatchObject>(Get(w, "Fields"));
        DispatchObject wfSid = As<DispatchObject>(Get(wf, "Item", "SeriesId"));
        DispatchObject wfDay = As<DispatchObject>(Get(wf, "Item", "ObsDay"));
        DispatchObject wfVal = As<DispatchObject>(Get(wf, "Item", "Val"));
        DispatchObject wfPad = As<DispatchObject>(Get(wf, "Item", "Pad"));

        const int SeriesCount = 30;
        const int DaysPerSeries = 150; // 4,500 rows total
        WorkspaceObject ws = As<WorkspaceObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        OkVoid(Method(ws, "BeginTrans"));
        for (int day = 1; day <= DaysPerSeries; day++)
        {
            for (int sid = 1; sid <= SeriesCount; sid++)
            {
                OkVoid(Method(w, "AddNew"));
                OkVoid(Put(wfSid, "Value", sid));
                OkVoid(Put(wfDay, "Value", day));
                OkVoid(Put(wfVal, "Value", sid * 1000.0 + day));
                OkVoid(Put(wfPad, "Value", pad));
                OkVoid(Method(w, "Update"));
            }
        }
        OkVoid(Method(ws, "CommitTrans"));
        OkVoid(Method(w, "Close"));
        OkVoid(Method(db, "Close"));

        // Confirm the uncompacted file exceeds 300 4KiB pages (>1.2 MiB, exceeding old 256-page cache!).
        long fileBytes = new FileInfo(dbPath).Length;
        Assert.True(fileBytes > 300L * 4096L, $"Expected >300 pages (>1.2 MiB), got {fileBytes} bytes ({fileBytes / 4096} pages).");

        // Reopen fresh read-only database so PageCache starts cold with 16,384-frame demand-allocated cap.
        DaoDatabaseObject dbRo = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, true));
        Assert.Equal(16_384, dbRo.Cache.FrameCount);
        Assert.True(dbRo.Cache.AllocatedFrameCount < 16_384,
            $"Demand-allocated cache should allocate only touched blocks, not all 16,384 (allocated={dbRo.Cache.AllocatedFrameCount}).");

        DaoRecordsetObject rs = As<DaoRecordsetObject>(Method(dbRo, "OpenRecordset", "Obs", 1));
        OkVoid(Put(rs, "Index", "PK_Obs"));
        DispatchObject rf = As<DispatchObject>(Get(rs, "Fields"));
        DispatchObject rfSid = As<DispatchObject>(Get(rf, "Item", "SeriesId"));
        DispatchObject rfDay = As<DispatchObject>(Get(rf, "Item", "ObsDay"));
        DispatchObject rfVal = As<DispatchObject>(Get(rf, "Item", "Val"));

        // Warm-up pass: walk all 4,500 rows in PK (SeriesId, ObsDay) index order (maximally scattered across >300 pages).
        int warmed = 0;
        OkVoid(Method(rs, "MoveFirst"));
        while (!BoolVal(Ok(Get(rs, "EOF"))))
        {
            _ = DoubleVal(Ok(Get(rfVal, "Value")));
            warmed++;
            OkVoid(Method(rs, "MoveNext"));
        }
        Assert.Equal(SeriesCount * DaysPerSeries, warmed);

        CacheCounters afterWarmup = dbRo.Cache.Counters;
        Assert.True(afterWarmup.ResidentImages > 300, $"Expected >300 resident pages, got {afterWarmup.ResidentImages}.");
        Assert.Equal(0, afterWarmup.Evictions);
        Assert.True(dbRo.Cache.AllocatedFrameCount < 2048,
            $"Expected demand-allocated frames well below 16,384 cap (got {dbRo.Cache.AllocatedFrameCount}).");

        // Post-warmup pass: mixed-order composite Seek("=", sid, day) + index walk -> 0 additional misses, 0 evictions!
        for (int sid = SeriesCount; sid >= 1; sid -= 3)
        {
            OkVoid(Method(rs, "Seek", "=", sid, 1));
            Assert.False(BoolVal(Ok(Get(rs, "NoMatch"))));
            int count = 0;
            while (!BoolVal(Ok(Get(rs, "EOF"))) && Int32Val(Ok(Get(rfSid, "Value"))) == sid)
            {
                int day = Int32Val(Ok(Get(rfDay, "Value")));
                Assert.Equal(sid * 1000.0 + day, DoubleVal(Ok(Get(rfVal, "Value"))));
                count++;
                OkVoid(Method(rs, "MoveNext"));
            }
            Assert.Equal(DaysPerSeries, count);
        }

        // Also exercise Seek fast path on mixed integer VarTypes (I2/UI1), negative I2/I4, and negative NoMatch.
        OkVoid(Method(rs, "Seek", "=", (short)5, (byte)10));
        Assert.False(BoolVal(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(5010.0, DoubleVal(Ok(Get(rfVal, "Value"))));

        OkVoid(Method(rs, "Seek", "=", (short)-1, -5));
        Assert.True(BoolVal(Ok(Get(rs, "NoMatch"))));

        OkVoid(Method(rs, "Seek", "=", 999, 1));
        Assert.True(BoolVal(Ok(Get(rs, "NoMatch"))));

        CacheCounters afterPostWarmup = dbRo.Cache.Counters;
        Assert.Equal(afterWarmup.Misses, afterPostWarmup.Misses);
        Assert.Equal(0, afterPostWarmup.Evictions);
        Assert.True(afterPostWarmup.Hits > afterWarmup.Hits);

        OkVoid(Method(rs, "Close"));
        OkVoid(Method(dbRo, "Close"));

        // Exercise SeekKeyOf scalar fast paths on retained r-sort-3b-mix.accdb tables (MY Byte, MN Long, MR Double,
        // MD DateTime, MC Currency, MB Yes/No) including Byte range-overflow 3421.
        string mixPath = Path.Combine(_tempDir, "r-sort-3b-mix.accdb");
        File.WriteAllBytes(mixPath, CalcDb.Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root())
            .ReadAll("b2ce06328efc99cd7f9d422ec16f173656f75b0a23dce96912884ede2cd8fe51"));
        DaoDatabaseObject dbMix = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", mixPath, false, true));

        DaoRecordsetObject rsByte = As<DaoRecordsetObject>(Method(dbMix, "OpenRecordset", "MY", 1));
        OkVoid(Put(rsByte, "Index", "IX_VK"));
        OkVoid(Method(rsByte, "Seek", "=", (byte)0));
        Assert.False(BoolVal(Ok(Get(rsByte, "NoMatch"))));
        OkVoid(Method(rsByte, "Seek", "=", (short)0));
        Assert.False(BoolVal(Ok(Get(rsByte, "NoMatch"))));
        OkVoid(Method(rsByte, "Seek", "=", 0));
        Assert.False(BoolVal(Ok(Get(rsByte, "NoMatch"))));
        AssertDaoError(Method(rsByte, "Seek", "=", 256), 3421, "DAO.Recordset", publishesErrorInfo: false);
        AssertDaoError(Method(rsByte, "Seek", "=", (short)-1), 3421, "DAO.Recordset", publishesErrorInfo: false);
        OkVoid(Method(rsByte, "Close"));

        DaoRecordsetObject rsLong = As<DaoRecordsetObject>(Method(dbMix, "OpenRecordset", "MN", 1));
        OkVoid(Put(rsLong, "Index", "IX_VK"));
        OkVoid(Method(rsLong, "Seek", "=", (short)-1));
        Assert.False(BoolVal(Ok(Get(rsLong, "NoMatch"))));
        OkVoid(Method(rsLong, "Seek", "=", (byte)0));
        Assert.False(BoolVal(Ok(Get(rsLong, "NoMatch"))));
        OkVoid(Method(rsLong, "Close"));

        DaoRecordsetObject rsDbl = As<DaoRecordsetObject>(Method(dbMix, "OpenRecordset", "MR", 1));
        OkVoid(Put(rsDbl, "Index", "IX_VK"));
        OkVoid(Method(rsDbl, "Seek", "=", 0.0));
        Assert.False(BoolVal(Ok(Get(rsDbl, "NoMatch"))));
        OkVoid(Method(rsDbl, "Close"));

        DaoRecordsetObject rsDate = As<DaoRecordsetObject>(Method(dbMix, "OpenRecordset", "MD", 1));
        OkVoid(Put(rsDate, "Index", "IX_VK"));
        OkVoid(Method(rsDate, "Seek", "=", new OleDateArg(0.0)));
        Assert.False(BoolVal(Ok(Get(rsDate, "NoMatch"))));
        OkVoid(Method(rsDate, "Close"));

        DaoRecordsetObject rsCur = As<DaoRecordsetObject>(Method(dbMix, "OpenRecordset", "MC", 1));
        OkVoid(Put(rsCur, "Index", "IX_VK"));
        OkVoid(Method(rsCur, "Seek", "=", new OleCurrencyArg(0L)));
        Assert.False(BoolVal(Ok(Get(rsCur, "NoMatch"))));
        OkVoid(Method(rsCur, "Close"));

        DaoRecordsetObject rsBool = As<DaoRecordsetObject>(Method(dbMix, "OpenRecordset", "MB", 1));
        OkVoid(Put(rsBool, "Index", "IX_VK"));
        OkVoid(Method(rsBool, "Seek", "=", true));
        Assert.False(BoolVal(Ok(Get(rsBool, "NoMatch"))));
        OkVoid(Method(rsBool, "Close"));

        OkVoid(Method(dbMix, "Close"));
    }

    // =========================================================================
    // Deliverable 3a: r-q104 IIf Field.Attributes (db321fee93.a1 calls 201-299, 554-595)
    // =========================================================================

    [Fact]
    public void R_q104_iif_field_attributes_match_sealed_record_and_preserve_null_literal_and_mdb_boundaries()
    {
        // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1):
        // calls 201-254 (ACCDB FT IIf metadata + Attributes + GetRows) & 554-590 (MDB FT IIf metadata + GetRows)
        // replayed directly against the sealed record's kept accdb-seeded and mdb-seeded database snapshots.
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots(
            "r-q104-ready-gate",
            "dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb");
        string accdbPath = WriteWorkFile("q104-p2-rc-ft.accdb", snaps["accdb-seeded"]);
        string mdbPath = WriteWorkFile("q104-p2-rc-ft.mdb", snaps["mdb-seeded"]);

        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", accdbPath, false, true));

        // Calls 201-253: ACCDB Snapshot IIf projections -> exact Name, Type, Size, Attributes.
        SelectRecordsetObject rsIif = As<SelectRecordsetObject>(Method(db, "OpenRecordset",
            "SELECT ID, IIf(ID = 1, G, Null) AS IG, IIf(ID = 1, Bin16, Null) AS IB16, IIf(ID = 1, VBin, Null) AS IVB, "
            + "IIf(ID = 1, LBin, Null) AS ILB, IIf(ID = 1, Dec18, Null) AS IDec, IIf(ID = 1, B, Null) AS IB, "
            + "IIf(ID = 1, D2, Null) AS ID2 FROM FT ORDER BY ID", 4));
        DispatchObject flds = As<DispatchObject>(Get(rsIif, "Fields"));
        Assert.Equal((short)8, Int16Val(Ok(Get(flds, "Count"))));

        (string Name, short Type, int Size, int Attrs)[] expectedAccdb =
        [
            ("ID", 4, 4, 1),
            ("IG", 15, 16, 2),
            ("IB16", 9, 0, 2),
            ("IVB", 9, 0, 2),
            ("ILB", 9, 0, 2),
            ("IDec", 7, 8, 1),
            ("IB", 16, 8, 2),
            ("ID2", 26, 42, 2),
        ];
        for (int i = 0; i < expectedAccdb.Length; i++)
        {
            DispatchObject f = As<DispatchObject>(Get(flds, "Item", i));
            Assert.Equal(expectedAccdb[i].Name, TextVal(Ok(Get(f, "Name"))));
            Assert.Equal(expectedAccdb[i].Type, Int16Val(Ok(Get(f, "Type"))));
            Assert.Equal(expectedAccdb[i].Size, Int32Val(Ok(Get(f, "Size"))));
            Assert.Equal(expectedAccdb[i].Attrs, Int32Val(Ok(Get(f, "Attributes"))));
        }
        using (OwnedVariant grid = TakeArray(Ok(Method(rsIif, "GetRows", 5))))
        {
            Assert.Equal([(0, 8), (0, 3)], SafeArrays.Shape(grid.Pointer->Pointer));
        }
        OkVoid(Method(rsIif, "Close"));

        // Regression guard: Null AS A9 (r-def-cursor-dao/query-field-metadata-expressions 7a9ed77bec.a1 call 173)
        // MUST keep Type = 9, Size = 0, Attributes = 1 (dbFixedField), distinct from bound IIf Binary Attributes = 2.
        SelectRecordsetObject rsNull = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT Null AS A9 FROM FT", 4));
        DispatchObject fn = As<DispatchObject>(Get(As<DispatchObject>(Get(rsNull, "Fields")), "Item", 0));
        Assert.Equal((short)9, Int16Val(Ok(Get(fn, "Type"))));
        Assert.Equal(0, Int32Val(Ok(Get(fn, "Size"))));
        Assert.Equal(1, Int32Val(Ok(Get(fn, "Attributes"))));
        OkVoid(Method(rsNull, "Close"));

        // r-q120-dao-field-info-and-querydef-fields/field-info-expr-agg-join-{accdb,mdb} & field-info-base-{accdb,mdb}:
        // - LiteralKind.Bytes (0xFF) reports Attributes = 2 (dbVariableField).
        // - Dynaset (2) and Jet 4 MDB IIf projections of GUID and Binary/VarBinary/LongBinary also report Attributes = 2.
        SelectRecordsetObject rsHex = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT 0xFF AS B FROM FT", 4));
        Assert.Equal(2, Int32Val(Ok(Get(As<DispatchObject>(Get(As<DispatchObject>(Get(rsHex, "Fields")), "Item", 0)), "Attributes"))));
        OkVoid(Method(rsHex, "Close"));

        SelectRecordsetObject rsIifDyn = As<SelectRecordsetObject>(Method(db, "OpenRecordset",
            "SELECT ID, IIf(ID = 1, G, Null) AS IG, IIf(ID = 1, Bin16, Null) AS IB16 FROM FT ORDER BY ID", 2));
        DispatchObject fldsDyn = As<DispatchObject>(Get(rsIifDyn, "Fields"));
        Assert.Equal(2, Int32Val(Ok(Get(As<DispatchObject>(Get(fldsDyn, "Item", 1)), "Attributes"))));
        Assert.Equal(2, Int32Val(Ok(Get(As<DispatchObject>(Get(fldsDyn, "Item", 2)), "Attributes"))));
        OkVoid(Method(rsIifDyn, "Close"));

        OkVoid(Method(db, "Close"));

        // Jet 4 MDB (db321fee93.a1 calls 554-589 & r-q120 field-info-base-mdb): Name/Type/Size/Attributes match ACCDB.
        DaoDatabaseObject mdb = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, true));
        SelectRecordsetObject mrs = As<SelectRecordsetObject>(Method(mdb, "OpenRecordset",
            "SELECT ID, IIf(ID = 1, G, Null) AS IG, IIf(ID = 1, Bin16, Null) AS IB16, IIf(ID = 1, VBin, Null) AS IVB, "
            + "IIf(ID = 1, LBin, Null) AS ILB, IIf(ID = 1, Dec18, Null) AS IDec FROM FT ORDER BY ID", 4));
        DispatchObject mflds = As<DispatchObject>(Get(mrs, "Fields"));
        Assert.Equal((short)15, Int16Val(Ok(Get(As<DispatchObject>(Get(mflds, "Item", 1)), "Type"))));
        Assert.Equal(16, Int32Val(Ok(Get(As<DispatchObject>(Get(mflds, "Item", 1)), "Size"))));
        Assert.Equal(2, Int32Val(Ok(Get(As<DispatchObject>(Get(mflds, "Item", 1)), "Attributes"))));
        Assert.Equal(2, Int32Val(Ok(Get(As<DispatchObject>(Get(mflds, "Item", 2)), "Attributes"))));
        Assert.Equal(1, Int32Val(Ok(Get(As<DispatchObject>(Get(mflds, "Item", 5)), "Attributes"))));
        using (OwnedVariant mgrid = TakeArray(Ok(Method(mrs, "GetRows", 5))))
        {
            Assert.Equal([(0, 6), (0, 2)], SafeArrays.Shape(mgrid.Pointer->Pointer));
        }
        OkVoid(Method(mrs, "Close"));
        OkVoid(Method(mdb, "Close"));
    }

    // =========================================================================
    // Deliverable 3b: r-q103 full COM DAO Attachment & VersionHistory replay
    // =========================================================================

    [Fact]
    public void R_q103_com_dao_attachment_edges_version_history_and_compact_roundtrip_matches_sealed_record()
    {
        // evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb (e8f4a78f50.a1 calls 1..477):
        // Exact input payloads from the retained r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb probe.
        byte[] emptyBin = [];
        byte[] incompBin = Convert.FromHexString(
            "8d7c8897e98f935190a6d2b1899cfd610e9632de2c37d452ab476cd9250b60bd41c42eb3148f3cf28dd26cc10dd6ad495991683dfaefe2c5962e45c3b98bf429"
            + "d3229ed1447c2a8fb0b85ead42e575fc9e4bcec57eddd337618c60a96700ae88f0ba912e8590b8b7827976691cbc08e66554009f4d2e3f514ad39a46355a88bd"
            + "3ac527d053fc6199b375148a9876bd91013ee23a53523575dabfaf40e30da3e7b2afc73406a9816353c7809f756b31e8631f77a633fd0b5b50b8d8ad27f44c56"
            + "f366960c1963f17eab5372dbf06e18b0b2b487e83435c3d2927c18116663af3bc7d304332bdcf2f746608f8db24cdb74bf48fe91fa71831d864c2326c0597c0f"
            + "dd0f1685010654278bffb38d4c85ae025f4279bbf7d5fdb48c73fdc9b722c78ca75ab752efb50c1f8d5030c294de9615a2046ac2c8ca8305daa88ceebe214020"
            + "983babbfe1fa78a3669e3feba12772c777046a6b916c11477cb085a5c7429aa9f4ce785c7c9a24b2615e94ed32bc7bab49c63adffe72fc050739eb3fc7dc1699"
            + "b97cf6266c38e0cd1dc044fb30a09fbb3a621f32b15606bfde24d1885f52e26d9a35743b8c7106b220d805858d8a6d2043280412b8bac52475ff04482abfd445"
            + "7e67bc8dad005231610082780cd0366b30df705de3471ef32ccf54367f9dad5ad99f139b02194051e8784ef6958241ec7d1797780e84b40b4013e5c0c2f5f8c1");
        byte[] repTxt = Enumerable.Repeat("ABCD1234"u8.ToArray(), 64).SelectMany(static b => b).ToArray();
        byte[] smallTxt = "hello world!"u8.ToArray();
        byte[] midDat = "middle-attachment-02"u8.ToArray();
        byte[] thirdLog = "third-attachment-003"u8.ToArray();
        byte[] updDat = "updated-attachment-data!"u8.ToArray();
        byte[] rawZip = Convert.FromHexString("504b03041400000000000000210000000000000000000000000004000000612e747874");

        string emptyPath = WriteWorkFile("empty.bin", emptyBin);
        string incompPath = WriteWorkFile("incomp.bin", incompBin);
        string repPath = WriteWorkFile("rep.txt", repTxt);
        string smallPath = WriteWorkFile("small.txt", smallTxt);
        string midPath = WriteWorkFile("mid.dat", midDat);
        string thirdPath = WriteWorkFile("third.log", thirdLog);
        string updPath = WriteWorkFile("upd.dat", updDat);
        string zipPath = WriteWorkFile("raw.zip", rawZip);

        string dbPath = Path.Combine(_tempDir, "q103-att-vh.accdb");
        string compactPath = Path.Combine(_tempDir, "q103-att-vh-compact.accdb");

        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", dbPath, GeneralLocale, DbVersion120));
        OkVoid(Method(db, "Execute",
            "CREATE TABLE TAtt (ID COUNTER CONSTRAINT PK_TAtt PRIMARY KEY, Title TEXT(30))", DbFailOnError));

        // Calls 14-27: append dbAttachment (101) "Docs" and dbMemo (12) "Hist" with AppendOnly = True.
        DispatchObject tds = As<DispatchObject>(Get(db, "TableDefs"));
        OkVoid(Method(tds, "Refresh"));
        DispatchObject td = As<DispatchObject>(Get(tds, "Item", "TAtt"));
        DispatchObject tdf = As<DispatchObject>(Get(td, "Fields"));
        DispatchObject fDocs = As<DispatchObject>(Method(td, "CreateField", "Docs", 101));
        OkVoid(Method(tdf, "Append", fDocs));
        DispatchObject fHist = As<DispatchObject>(Method(td, "CreateField", "Hist", 12));
        OkVoid(Method(tdf, "Append", fHist));
        OkVoid(Put(fHist, "AppendOnly", true));

        // Calls 28-115: add 5 attachment rows (empty, incomp, rep, zip, multi with dup 3820).
        DaoRecordsetObject rs = As<DaoRecordsetObject>(Method(db, "OpenRecordset", "TAtt", 2));
        DispatchObject rsf = As<DispatchObject>(Get(rs, "Fields"));
        DispatchObject rsTitle = As<DispatchObject>(Get(rsf, "Item", "Title"));
        DispatchObject rsDocs = As<DispatchObject>(Get(rsf, "Item", "Docs"));

        foreach ((string title, string file) in new[]
        {
            ("r-empty", emptyPath),
            ("r-incomp", incompPath),
            ("r-rep", repPath),
            ("r-zip", zipPath),
        })
        {
            OkVoid(Method(rs, "AddNew"));
            OkVoid(Put(rsTitle, "Value", title));
            DispatchObject att = As<DispatchObject>(Get(rsDocs, "Value"));
            DispatchObject attFd = As<DispatchObject>(Get(As<DispatchObject>(Get(att, "Fields")), "Item", "FileData"));
            OkVoid(Method(att, "AddNew"));
            OkVoid(Method(attFd, "LoadFromFile", file));
            OkVoid(Method(att, "Update"));
            OkVoid(Method(att, "Close"));
            OkVoid(Method(rs, "Update"));
        }

        // Calls 85-107: r-multi -> add small.txt, mid.dat, third.log; duplicate small.txt fails 3820 -> CancelUpdate.
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(rsTitle, "Value", "r-multi"));
        DispatchObject a4 = As<DispatchObject>(Get(rsDocs, "Value"));
        DispatchObject a4fd = As<DispatchObject>(Get(As<DispatchObject>(Get(a4, "Fields")), "Item", "FileData"));
        foreach (string f in new[] { smallPath, midPath, thirdPath })
        {
            OkVoid(Method(a4, "AddNew"));
            OkVoid(Method(a4fd, "LoadFromFile", f));
            OkVoid(Method(a4, "Update"));
        }
        OkVoid(Method(a4, "AddNew"));
        OkVoid(Method(a4fd, "LoadFromFile", smallPath));
        Failure dupFail = Fail(Method(a4, "Update"));
        Assert.Equal(FailureKind.Dao, dupFail.Kind);
        Assert.Equal(unchecked((int)0x800A0EEC), dupFail.Scode);
        Assert.Equal(3820, dupFail.Number);
        Assert.Equal("DAO.Recordset", dupFail.Source);
        Assert.False(dupFail.PublishesErrorInfo);
        OkVoid(Method(a4, "CancelUpdate"));
        OkVoid(Method(a4, "Close"));
        OkVoid(Method(rs, "Update"));
        OkVoid(Method(rs, "Close"));
        OkVoid(Method(db, "Close"));

        // Calls 120-147: reopen DB, edit r-multi via SELECT dynaset (delete small.txt, replace third.log with upd.dat).
        DaoDatabaseObject db2 = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        SelectRecordsetObject rm = As<SelectRecordsetObject>(Method(db2, "OpenRecordset",
            "SELECT ID, Title, Docs FROM TAtt WHERE Title = 'r-multi'", 2));
        OkVoid(Method(rm, "Edit"));
        DispatchObject rmd = As<DispatchObject>(Get(As<DispatchObject>(Get(rm, "Fields")), "Item", "Docs"));
        DispatchObject rmc = As<DispatchObject>(Get(rmd, "Value"));
        DispatchObject rmcf = As<DispatchObject>(Get(rmc, "Fields"));
        DispatchObject rmcFn = As<DispatchObject>(Get(rmcf, "Item", "FileName"));
        DispatchObject rmcFd = As<DispatchObject>(Get(rmcf, "Item", "FileData"));
        Assert.Equal("mid.dat", TextVal(Ok(Get(rmcFn, "Value"))));
        OkVoid(Method(rmc, "MoveNext"));
        Assert.Equal("small.txt", TextVal(Ok(Get(rmcFn, "Value"))));
        OkVoid(Method(rmc, "Delete"));
        OkVoid(Method(rmc, "MoveNext"));
        Assert.Equal("third.log", TextVal(Ok(Get(rmcFn, "Value"))));
        OkVoid(Method(rmc, "Edit"));
        OkVoid(Method(rmcFd, "LoadFromFile", updPath));
        OkVoid(Method(rmc, "Update"));
        OkVoid(Method(rmc, "Close"));
        OkVoid(Method(rm, "Update"));
        OkVoid(Method(rm, "Close"));

        // Calls 148-284: snapshot readback of FileName, FileType, FileFlags (VT_NULL), FieldSize, GetChunk(0, 32).
        SelectRecordsetObject rr = As<SelectRecordsetObject>(Method(db2, "OpenRecordset",
            "SELECT ID, Title, Docs FROM TAtt ORDER BY ID", 4));
        DispatchObject rrf = As<DispatchObject>(Get(rr, "Fields"));
        DispatchObject rrT = As<DispatchObject>(Get(rrf, "Item", "Title"));
        DispatchObject rrD = As<DispatchObject>(Get(rrf, "Item", "Docs"));

        (string Title, (string FileName, string FileType, int FieldSize, string ChunkHexPrefix)[] Items)[] expectedRows =
        [
            ("r-empty", [("empty.bin", "bin", 20, "140000000100000004000000620069006e000000")]),
            ("r-incomp", [("incomp.bin", "bin", 532, "140000000100000004000000620069006e0000008d7c8897e98f935190a6d2b1")]),
            ("r-rep", [("rep.txt", "txt", 532, "1400000001000000040000007400780074000000414243443132333441424344")]),
            ("r-zip", [("raw.zip", "zip", 55, "1400000001000000040000007a00690070000000504b03041400000000000000")]),
            ("r-multi", [
                ("mid.dat", "dat", 40, "14000000010000000400000064006100740000006d6964646c652d6174746163"),
                ("upd.dat", "dat", 44, "1400000001000000040000006400610074000000757064617465642d61747461"),
            ]),
        ];

        for (int r = 0; r < expectedRows.Length; r++)
        {
            Assert.False(BoolVal(Ok(Get(rr, "EOF"))));
            Assert.Equal(expectedRows[r].Title, TextVal(Ok(Get(rrT, "Value"))));
            DispatchObject rc = As<DispatchObject>(Get(rrD, "Value"));
            DispatchObject rcf = As<DispatchObject>(Get(rc, "Fields"));
            DispatchObject rcFn = As<DispatchObject>(Get(rcf, "Item", "FileName"));
            DispatchObject rcFt = As<DispatchObject>(Get(rcf, "Item", "FileType"));
            DispatchObject rcFl = As<DispatchObject>(Get(rcf, "Item", "FileFlags"));
            DispatchObject rcFd = As<DispatchObject>(Get(rcf, "Item", "FileData"));
            foreach (var item in expectedRows[r].Items)
            {
                Assert.False(BoolVal(Ok(Get(rc, "EOF"))));
                Assert.Equal(item.FileName, TextVal(Ok(Get(rcFn, "Value"))));
                Assert.Equal(item.FileType, TextVal(Ok(Get(rcFt, "Value"))));
                Assert.True(IsNullVal(Ok(Get(rcFl, "Value"))));
                Assert.Equal(item.FieldSize, Int32Val(Ok(Get(rcFd, "FieldSize"))));
                byte[] chunk = BytesVal(Ok(Method(rcFd, "GetChunk", 0, 32)));
                Assert.Equal(item.ChunkHexPrefix, Convert.ToHexStringLower(chunk));
                OkVoid(Method(rc, "MoveNext"));
            }
            Assert.True(BoolVal(Ok(Get(rc, "EOF"))));
            OkVoid(Method(rc, "Close"));
            OkVoid(Method(rr, "MoveNext"));
        }
        Assert.True(BoolVal(Ok(Get(rr, "EOF"))));
        OkVoid(Method(rr, "Close"));

        // Calls 285-330: SaveToFile pre-compact (incomp.bin, rep.txt, empty.bin).
        SaveSingleAttachment(db2, "r-incomp", Path.Combine(_tempDir, "out-incomp.bin"), incompBin);
        SaveSingleAttachment(db2, "r-rep", Path.Combine(_tempDir, "out-rep.txt"), repTxt);
        SaveSingleAttachment(db2, "r-empty", Path.Combine(_tempDir, "out-empty.bin"), emptyBin);

        // Calls 331-334: flattened SQL projection of Docs.FileName/FileType/FileFlags.
        SelectRecordsetObject qflat = As<SelectRecordsetObject>(Method(db2, "OpenRecordset",
            "SELECT ID, Docs.FileName AS FN, Docs.FileType AS FT, Docs.FileFlags AS FL FROM TAtt ORDER BY ID, Docs.FileName", 4));
        using (OwnedVariant flatGrid = TakeArray(Ok(Method(qflat, "GetRows", 20))))
        {
            Assert.Equal([(0, 4), (0, 6)], SafeArrays.Shape(flatGrid.Pointer->Pointer));
        }
        OkVoid(Method(qflat, "Close"));

        // Calls 335-375: AppendOnly VersionHistory 7-edit lifecycle (DAO AddNew + 3 Edit/Update + deleted row + 3 SQL UPDATEs including Null).
        DaoRecordsetObject rvh = As<DaoRecordsetObject>(Method(db2, "OpenRecordset", "TAtt", 2));
        DispatchObject rvhf = As<DispatchObject>(Get(rvh, "Fields"));
        DispatchObject rvhT = As<DispatchObject>(Get(rvhf, "Item", "Title"));
        DispatchObject rvhH = As<DispatchObject>(Get(rvhf, "Item", "Hist"));

        OkVoid(Method(rvh, "AddNew"));
        OkVoid(Put(rvhT, "Value", "r-vh"));
        OkVoid(Put(rvhH, "Value", "v1-initial"));
        OkVoid(Method(rvh, "Update"));
        OkVoid(Method(rvh, "MoveLast"));
        foreach (string v in new[] { "v2-second", "v3-third", "v4-fourth" })
        {
            OkVoid(Method(rvh, "Edit"));
            OkVoid(Put(rvhH, "Value", v));
            OkVoid(Method(rvh, "Update"));
        }

        OkVoid(Method(rvh, "AddNew"));
        OkVoid(Put(rvhT, "Value", "r-vh-del"));
        OkVoid(Put(rvhH, "Value", "del-v1"));
        OkVoid(Method(rvh, "Update"));
        OkVoid(Method(rvh, "MoveLast"));
        OkVoid(Method(rvh, "Edit"));
        OkVoid(Put(rvhH, "Value", "del-v2"));
        OkVoid(Method(rvh, "Update"));
        OkVoid(Method(rvh, "Delete"));
        OkVoid(Method(rvh, "Close"));

        OkVoid(Method(db2, "Execute", "UPDATE TAtt SET Hist = 'v5-sql-update' WHERE Title = 'r-vh'", DbFailOnError));
        OkVoid(Method(db2, "Execute", "UPDATE TAtt SET Hist = Null WHERE Title = 'r-vh'", DbFailOnError));
        OkVoid(Method(db2, "Execute", "UPDATE TAtt SET Hist = 'v6-after-null' WHERE Title = 'r-vh'", DbFailOnError));

        SelectRecordsetObject qvh = As<SelectRecordsetObject>(Method(db2, "OpenRecordset",
            "SELECT ID, Title, Hist FROM TAtt ORDER BY ID", 4));
        using (OwnedVariant vhGrid = TakeArray(Ok(Method(qvh, "GetRows", 20))))
        {
            Assert.Equal([(0, 3), (0, 6)], SafeArrays.Shape(vhGrid.Pointer->Pointer));
            NativeVariant* lastHist = (NativeVariant*)SafeArrays.ElementPointer(vhGrid.Pointer->Pointer, 2, 5);
            Assert.Equal("v6-after-null", new string(Bstrs.Chars(lastHist->Pointer)));
        }
        OkVoid(Method(qvh, "Close"));
        OkVoid(Method(db2, "Close"));

        // Calls 380-477: CompactDatabase + reopen + verify all 6 exported files match input SHA-256 byte-for-byte.
        OkVoid(Method(eng, "CompactDatabase", dbPath, compactPath));
        DaoDatabaseObject dbc = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", compactPath, false, true));

        SelectRecordsetObject qc1 = As<SelectRecordsetObject>(Method(dbc, "OpenRecordset",
            "SELECT ID, Title, Hist FROM TAtt ORDER BY ID", 4));
        using (OwnedVariant c1Grid = TakeArray(Ok(Method(qc1, "GetRows", 20))))
        {
            Assert.Equal([(0, 3), (0, 6)], SafeArrays.Shape(c1Grid.Pointer->Pointer));
            NativeVariant* lastHist = (NativeVariant*)SafeArrays.ElementPointer(c1Grid.Pointer->Pointer, 2, 5);
            Assert.Equal("v6-after-null", new string(Bstrs.Chars(lastHist->Pointer)));
        }
        OkVoid(Method(qc1, "Close"));

        SelectRecordsetObject qc2 = As<SelectRecordsetObject>(Method(dbc, "OpenRecordset",
            "SELECT ID, Docs.FileName AS FN, Docs.FileType AS FT, Docs.FileFlags AS FL FROM TAtt ORDER BY ID, Docs.FileName", 4));
        using (OwnedVariant c2Grid = TakeArray(Ok(Method(qc2, "GetRows", 20))))
        {
            Assert.Equal([(0, 4), (0, 7)], SafeArrays.Shape(c2Grid.Pointer->Pointer));
        }
        OkVoid(Method(qc2, "Close"));

        SaveSingleAttachment(dbc, "r-incomp", Path.Combine(_tempDir, "out-compact-incomp.bin"), incompBin);
        SaveSingleAttachment(dbc, "r-rep", Path.Combine(_tempDir, "out-compact-rep.txt"), repTxt);
        SaveSingleAttachment(dbc, "r-empty", Path.Combine(_tempDir, "out-compact-empty.bin"), emptyBin);
        SaveSingleAttachment(dbc, "r-zip", Path.Combine(_tempDir, "out-compact-raw.zip"), rawZip);

        // r-multi post-compact: mid.dat and upd.dat.
        SelectRecordsetObject cm = As<SelectRecordsetObject>(Method(dbc, "OpenRecordset",
            "SELECT ID, Title, Docs FROM TAtt WHERE Title = 'r-multi'", 4));
        DispatchObject cmc = As<DispatchObject>(Get(As<DispatchObject>(Get(As<DispatchObject>(Get(cm, "Fields")), "Item", "Docs")), "Value"));
        DispatchObject cmcf = As<DispatchObject>(Get(cmc, "Fields"));
        DispatchObject cmcFn = As<DispatchObject>(Get(cmcf, "Item", "FileName"));
        DispatchObject cmcFd = As<DispatchObject>(Get(cmcf, "Item", "FileData"));
        Assert.Equal("mid.dat", TextVal(Ok(Get(cmcFn, "Value"))));
        string outMid = Path.Combine(_tempDir, "out-compact-mid.dat");
        OkVoid(Method(cmcFd, "SaveToFile", outMid));
        Assert.Equal(SHA256.HashData(midDat), SHA256.HashData(File.ReadAllBytes(outMid)));
        OkVoid(Method(cmc, "MoveNext"));
        Assert.Equal("upd.dat", TextVal(Ok(Get(cmcFn, "Value"))));
        string outUpd = Path.Combine(_tempDir, "out-compact-upd.dat");
        OkVoid(Method(cmcFd, "SaveToFile", outUpd));
        Assert.Equal(SHA256.HashData(updDat), SHA256.HashData(File.ReadAllBytes(outUpd)));
        OkVoid(Method(cmc, "Close"));
        OkVoid(Method(cm, "Close"));
        OkVoid(Method(dbc, "Close"));
    }

    // =========================================================================
    // Test helpers
    // =========================================================================

    private void SaveSingleAttachment(DaoDatabaseObject db, string title, string destPath, byte[] expectedBytes)
    {
        SelectRecordsetObject s = As<SelectRecordsetObject>(Method(db, "OpenRecordset",
            $"SELECT ID, Title, Docs FROM TAtt WHERE Title = '{title}'", 4));
        DispatchObject sc = As<DispatchObject>(Get(As<DispatchObject>(Get(As<DispatchObject>(Get(s, "Fields")), "Item", "Docs")), "Value"));
        DispatchObject scFd = As<DispatchObject>(Get(As<DispatchObject>(Get(sc, "Fields")), "Item", "FileData"));
        OkVoid(Method(scFd, "SaveToFile", destPath));
        OkVoid(Method(sc, "Close"));
        OkVoid(Method(s, "Close"));
        byte[] actual = File.ReadAllBytes(destPath);
        Assert.Equal(expectedBytes.Length, actual.Length);
        Assert.Equal(SHA256.HashData(expectedBytes), SHA256.HashData(actual));
    }

    private string WriteWorkFile(string name, byte[] content)
    {
        string path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private DBEngineObject OpenDaoEngine()
    {
        nint raw = 0;
        ulong id = Interlocked.Increment(ref s_nextBinding);
        Assert.Equal(0, DBEngineObject.Create(new HostBinding(id, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [Arg(value)]);

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(member, padded);
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)v);
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Empty;
                break;
            case DBNull:
                v->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case byte u1:
                v->Vt = (ushort)VarType.UI1;
                v->Int64 = u1;
                break;
            case short i2:
                v->Vt = (ushort)VarType.I2;
                v->Int64 = (ushort)i2;
                break;
            case int i4:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i4;
                break;
            case long i8:
                v->Vt = (ushort)VarType.I8;
                v->Int64 = i8;
                break;
            case float r4:
                v->Vt = (ushort)VarType.R4;
                *(float*)&v->Int64 = r4;
                break;
            case double r8:
                v->Vt = (ushort)VarType.R8;
                v->Double = r8;
                break;
            case OleDateArg d:
                v->Vt = (ushort)VarType.Date;
                v->Double = d.Value;
                break;
            case OleCurrencyArg cy:
                v->Vt = (ushort)VarType.Currency;
                v->Int64 = cy.Scaled;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case byte[] bytes:
                nint sa = SafeArrays.Create(VarType.UI1, [(0, bytes.Length)]);
                if (bytes.Length > 0)
                {
                    bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(sa, 0), bytes.Length));
                }
                v->Vt = (ushort)(VarType.Array | VarType.UI1);
                v->Pointer = sa;
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new ArgumentException($"Unsupported test arg type: {value.GetType()}");
        }
        return (nint)v;
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            r.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static CallResult Ok(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        return r;
    }

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        return r.Failure!;
    }

    private static OwnedVariant TakeArray(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        Assert.NotNull(r.Value);
        return r.Value!;
    }

    private static void AssertDaoError(CallResult r, int number, string source, bool publishesErrorInfo)
    {
        Failure f = Fail(r);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(number, f.Number);
        Assert.Equal(source, f.Source);
        Assert.Equal(publishesErrorInfo, f.PublishesErrorInfo);
    }

    private static void AssertNotModelled(CallResult r, string tag)
    {
        Failure f = Fail(r);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(tag + ":", f.Description);
    }

    private static Dictionary<string, byte[]> ReadKeptSnapshots(string folder, string question)
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root);
        }
        Assert.NotNull(root);
        string dir = Path.Combine(root!, "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(static f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= 4096)
                {
                    result[currentLabel] = bytes;
                    currentLabel = null;
                }
            }
        }
        return result;
    }

    private static bool BoolVal(CallResult r)
    {
        try
        {
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            Assert.Equal(VarType.Bool, v.Type);
            return unchecked((short)v.Int64) != 0;
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static short Int16Val(CallResult r)
    {
        try
        {
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            Assert.Equal(VarType.I2, v.Type);
            return unchecked((short)v.Int64);
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static int Int32Val(CallResult r)
    {
        try
        {
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            Assert.Equal(VarType.I4, v.Type);
            return unchecked((int)v.Int64);
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static double DoubleVal(CallResult r)
    {
        try
        {
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            Assert.Equal(VarType.R8, v.Type);
            return v.Double;
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static string TextVal(CallResult r)
    {
        try
        {
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            Assert.Equal(VarType.Bstr, v.Type);
            return v.Pointer == 0 ? "" : new string(Bstrs.Chars(v.Pointer));
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static bool IsNullVal(CallResult r)
    {
        try
        {
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            return v.Type == VarType.Null;
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private static byte[] BytesVal(CallResult r)
    {
        try
        {
            NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.UI1, v.Type);
            (int lower, int count) = SafeArrays.Shape(v.Pointer)[0];
            if (count == 0)
            {
                return [];
            }
            byte[] buf = new byte[count];
            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, lower), count).CopyTo(buf);
            return buf;
        }
        finally
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
        }
    }

    private readonly record struct OleDateArg(double Value);
    private readonly record struct OleCurrencyArg(long Scaled);
}
