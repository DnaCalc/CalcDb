using System.Runtime.InteropServices;
using System.Text.Json;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 151 Track 1 COM tests (<c>R-CURSOR-1</c>, <c>R-DAO-1</c>, <c>R-ADO-1</c>, <c>R-FMT-1</c>, <c>W-08</c>, <c>W-09</c>):
/// <list type="bullet">
/// <item>End-to-end replay of <c>evidence/r-q87-ready-gate/dao-setindex-from-bof-eof-accdb</c> (<c>23c58fba3d.a1</c>) and
/// <c>evidence/r-q49-dt2-draftprops/dt2-index-keys-asc-desc-accdb</c> (<c>d751b74600.a2</c> steps <c>150..221</c>):
/// <c>DAO.Recordset.Index</c> put repositions the underlying ISAM cursor to row 0 without clearing DAO's cached
/// <c>BOF</c>, <c>EOF</c>, or <c>NoMatch</c> flags.</item>
/// <item>End-to-end replay of <c>evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb</c>
/// (<c>1f7121b281.a1</c>): indexed <c>DATETIME2</c> ADO <c>AddNew</c>/<c>Update</c> <c>VT_DATE 0</c> with byte-exact
/// <c>after-ado-close</c> page parity, ADO Forward-Only &amp; Server Keyset <c>(2, 1, 3)</c> readback and
/// <c>Connection.Errors</c> (<c>0x80040E39</c>, <c>NativeError=-78972086</c>, <c>SQLState="3049"</c>), ADO Client Static
/// <c>(3, 3, 1)</c> readback (<c>VT_DATE 46058.57292825232</c>, <c>VT_NULL</c>, <c>MoveNext</c> / <c>RecordCount</c>
/// <c>0x80004005</c>), and DAO Table (<c>1</c>) / Dynaset (<c>2</c>) / Snapshot (<c>4</c>) null-pointer <c>VT_BSTR</c> readback.</item>
/// <item>Client Static <c>(3, 3, 1)</c> replay of <c>evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where</c>
/// (<c>c92cc58be8.a1</c> calls <c>211..261</c>) verifying exact 64-bit IEEE-754 <c>VT_DATE</c> bits and
/// <c>0x80040E21</c> on invalid ACE <c>DBTIMESTAMP</c> rows.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave151DaoSetIndexAndDateTime2Tests : IDisposable
{
    private const string AccdbEmptyFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string MdbEmptyFixture = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4"; // r-cat-1-mdb-empty.mdb

    private const int DbFailOnError = 128;
    private const int AdUseServer = 2;
    private const int AdUseClient = 3;
    private const int AdOpenKeyset = 1;
    private const int AdOpenStatic = 3;
    private const int AdLockReadOnly = 1;
    private const int AdLockOptimistic = 3;
    private const int AdCmdText = 1;
    private static ulong s_nextBinding = 0xDA0_1510;

    private readonly string _tempDir;
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = [];
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];

    public Wave151DaoSetIndexAndDateTime2Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w151-t1-{Guid.NewGuid():N}");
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
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Type == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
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
            // Best-effort temp cleanup.
        }
    }

    // -------------------------------------------------------------------------
    // 1. r-q87-ready-gate/dao-setindex-from-bof-eof-accdb (23c58fba3d.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q87_dao_setindex_from_bof_eof_and_nomatch_replays_exact_ace16_state_machine()
    {
        // evidence/r-q87-ready-gate/dao-setindex-from-bof-eof-accdb (23c58fba3d.a1 calls 1..235)
        string dbPath = Path.Combine(_tempDir, "q87-setindex-bof-eof.accdb");
        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db0 = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", dbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128));
        OkVoid(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, N LONG, D DATETIME2)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "CREATE INDEX IX_NA ON T (N)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "CREATE INDEX IX_ND ON T (N DESC)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "CREATE INDEX IX_DA ON T (D)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "CREATE INDEX IX_DD ON T (D DESC)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (1, 10, '0001-01-01 00:00:00.0000000')", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (2, 30, '2026-03-05 13:45:01.1234567')", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (3, 20, '1899-12-30 00:00:00.0000000')", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (4, NULL, NULL)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (5, 40, '9999-12-31 23:59:59.9999999')", DbFailOnError));
        OkVoid(Method(db0, "Close"));

        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, true));
        DaoRecordsetObject rs = As<DaoRecordsetObject>(Method(db, "OpenRecordset", "T", 1));
        DispatchObject flds = As<DispatchObject>(Get(rs, "Fields"));
        DispatchObject fid = As<DispatchObject>(Get(flds, "Item", "ID"));
        DispatchObject fn = As<DispatchObject>(Get(flds, "Item", "N"));
        DispatchObject fd = As<DispatchObject>(Get(flds, "Item", "D"));

        // Calls 27..49: initial storage order -> IX_NA -> MoveNext -> IX_ND -> MoveNext
        Assert.Equal("", TextOf(Get(rs, "Index")));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(1, Int32Of(Get(fid, "Value")));
        Assert.Equal(10, Int32Of(Get(fn, "Value")));

        OkVoid(Put(rs, "Index", "IX_NA"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(4, Int32Of(Get(fid, "Value")));
        AssertNull(Get(fn, "Value"));
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(1, Int32Of(Get(fid, "Value")));
        Assert.Equal(10, Int32Of(Get(fn, "Value")));

        OkVoid(Put(rs, "Index", "IX_ND"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(5, Int32Of(Get(fid, "Value")));
        Assert.Equal(40, Int32Of(Get(fn, "Value")));
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Of(Get(fid, "Value")));
        Assert.Equal(30, Int32Of(Get(fn, "Value")));

        // Calls 50..74: walk IX_NA to EOF
        OkVoid(Put(rs, "Index", "IX_NA"));
        OkVoid(Method(rs, "MoveFirst"));
        int[] walkIds = [4, 1, 3, 2, 5];
        for (int i = 0; i < walkIds.Length; i++)
        {
            Assert.False(BoolOf(Get(rs, "EOF")));
            Assert.Equal(walkIds[i], Int32Of(Get(fid, "Value")));
            OkVoid(Method(rs, "MoveNext"));
        }
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));

        // Calls 75..87: put_Index from EOF (same name, case-insensitive, different index) keeps EOF=-1 while reading row 0!
        OkVoid(Put(rs, "Index", "IX_NA"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.Equal(4, Int32Of(Get(fid, "Value")));

        OkVoid(Put(rs, "Index", "ix_na"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.Equal(4, Int32Of(Get(fid, "Value")));

        OkVoid(Put(rs, "Index", "IX_ND"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.Equal(5, Int32Of(Get(fid, "Value")));
        Assert.Equal(40, Int32Of(Get(fn, "Value")));

        // Gate 4 Finding #2: unrecorded operations while stale BOF/EOF/NoMatch flags are active refuse honestly by name.
        Assert.StartsWith("NotModelled.SetIndexStaleBoundaryOp", Fail(Method(rs, "GetRows", 1)).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.SetIndexStaleBoundaryOp", Fail(Method(rs, "Move", 1)).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.SetIndexStaleBoundaryOp", Fail(Method(rs, "MoveNext")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.SetIndexStaleBoundaryOp", Fail(Get(rs, "Bookmark")).Description, StringComparison.Ordinal);

        // Calls 88..91: MovePrevious from stale-EOF + row 0 -> BOF=-1, EOF=-1, Field.Value -> 3021!
        OkVoid(Method(rs, "MovePrevious"));
        Assert.True(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.Equal(3021, Fail(Get(fid, "Value")).Number);

        // Calls 92..104: MoveLast -> MoveNext (EOF) -> put_Index -> MoveFirst clears stale EOF -> MovePrevious gives BOF=-1, EOF=0
        OkVoid(Method(rs, "MoveLast"));
        OkVoid(Method(rs, "MoveNext"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        OkVoid(Put(rs, "Index", "IX_NA"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        OkVoid(Method(rs, "MoveFirst"));
        Assert.Equal(4, Int32Of(Get(fid, "Value")));
        AssertNull(Get(fn, "Value"));
        OkVoid(Method(rs, "MovePrevious"));
        Assert.True(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));

        // Calls 105..117: put_Index from BOF keeps BOF=-1 while reading row 0; MoveNext moves to row 1 and clears BOF
        OkVoid(Put(rs, "Index", "IX_NA"));
        Assert.True(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(4, Int32Of(Get(fid, "Value")));

        OkVoid(Put(rs, "Index", "IX_ND"));
        Assert.True(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(5, Int32Of(Get(fid, "Value")));
        Assert.Equal(40, Int32Of(Get(fn, "Value")));

        OkVoid(Method(rs, "MoveNext"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(2, Int32Of(Get(fid, "Value")));

        // Calls 118..168: walk IX_DD to EOF -> Index="IX_DA" -> failing Seek(3421) preserves stale EOF & row 0 (ID=4, D=NULL)
        OkVoid(Put(rs, "Index", "IX_DD"));
        OkVoid(Method(rs, "MoveFirst"));
        while (!BoolOf(Get(rs, "EOF")))
        {
            OkVoid(Method(rs, "MoveNext"));
        }
        Assert.True(BoolOf(Get(rs, "EOF")));

        OkVoid(Put(rs, "Index", "IX_DA"));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.False(BoolOf(Get(rs, "NoMatch")));
        Assert.Equal(3421, Fail(Method(rs, "Seek", "=", "0001-01-01 00:00:00.0000000")).Number);
        Assert.Equal(1, DaoErrorCount(eng));
        Assert.Equal(3421, FirstDaoErrorNumber(eng));
        Assert.False(BoolOf(Get(rs, "NoMatch")));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.Equal(4, Int32Of(Get(fid, "Value")));
        AssertNull(Get(fd, "Value"));

        OkVoid(Method(rs, "MoveFirst"));
        Assert.Equal(4, Int32Of(Get(fid, "Value")));
        Assert.Equal(3421, Fail(Method(rs, "Seek", "=", "0001-01-01 00:00:00.0000000")).Number);
        Assert.False(BoolOf(Get(rs, "NoMatch")));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(4, Int32Of(Get(fid, "Value")));
        AssertNull(Get(fd, "Value"));

        // Calls 169..199: Seek match -> failing Seek(3421) preserves row -> Seek miss (NoMatch=-1) -> put_Index preserves NoMatch=-1 & reads row 0
        OkVoid(Put(rs, "Index", "IX_NA"));
        OkVoid(Method(rs, "Seek", "=", 30));
        Assert.False(BoolOf(Get(rs, "NoMatch")));
        Assert.Equal(2, Int32Of(Get(fid, "Value")));
        Assert.Equal(3421, Fail(Method(rs, "Seek", "=", "not-a-number")).Number);
        Assert.False(BoolOf(Get(rs, "NoMatch")));
        Assert.Equal(2, Int32Of(Get(fid, "Value")));

        OkVoid(Method(rs, "Seek", "=", 999));
        Assert.True(BoolOf(Get(rs, "NoMatch")));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(3021, Fail(Get(fid, "Value")).Number);

        OkVoid(Put(rs, "Index", "IX_ND"));
        Assert.True(BoolOf(Get(rs, "NoMatch")));
        Assert.False(BoolOf(Get(rs, "BOF")));
        Assert.False(BoolOf(Get(rs, "EOF")));
        Assert.Equal(5, Int32Of(Get(fid, "Value")));

        // Calls 200..226: failing Seek(3421) from genuine EOF & genuine BOF leaves NoMatch=0, boundary flags, and Field.Value -> 3021
        OkVoid(Put(rs, "Index", "IX_NA"));
        OkVoid(Method(rs, "MoveLast"));
        OkVoid(Method(rs, "MoveNext"));
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.Equal(3421, Fail(Method(rs, "Seek", "=", "not-a-number")).Number);
        Assert.False(BoolOf(Get(rs, "NoMatch")));
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.Equal(3021, Fail(Get(fid, "Value")).Number);

        OkVoid(Method(rs, "MoveFirst"));
        OkVoid(Method(rs, "MovePrevious"));
        Assert.True(BoolOf(Get(rs, "BOF")));
        Assert.Equal(3421, Fail(Method(rs, "Seek", "=", "not-a-number")).Number);
        Assert.False(BoolOf(Get(rs, "NoMatch")));
        Assert.True(BoolOf(Get(rs, "BOF")));
        Assert.Equal(3021, Fail(Get(fid, "Value")).Number);

        // Negative boundary: clearing Index="" from BOF refuses honestly without mutating state.
        Failure emptyIdxFromBof = Fail(Put(rs, "Index", ""));
        Assert.Equal(FailureKind.NotModelled, emptyIdxFromBof.Kind);
        Assert.StartsWith("NotModelled.SetIndexFromBoundary", emptyIdxFromBof.Description, StringComparison.Ordinal);

        OkVoid(Method(rs, "Close"));
        OkVoid(Method(db, "Close"));

        // Negative boundary: MDB put_Index from EOF refuses honestly by name.
        string mdbPath = CopyFixture(MdbEmptyFixture, "q87-mdb-setindex-neg.mdb");
        DaoDatabaseObject mdb = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        OkVoid(Method(mdb, "Execute", "CREATE TABLE M (ID LONG CONSTRAINT PK_M PRIMARY KEY, N LONG)", DbFailOnError));
        OkVoid(Method(mdb, "Execute", "CREATE INDEX IX_MN ON M (N)", DbFailOnError));
        OkVoid(Method(mdb, "Execute", "INSERT INTO M VALUES (1, 10)", DbFailOnError));
        DaoRecordsetObject mrs = As<DaoRecordsetObject>(Method(mdb, "OpenRecordset", "M", 1));
        OkVoid(Method(mrs, "MoveNext"));
        Assert.True(BoolOf(Get(mrs, "EOF")));
        Failure mdbBoundary = Fail(Put(mrs, "Index", "IX_MN"));
        Assert.Equal(FailureKind.NotModelled, mdbBoundary.Kind);
        Assert.StartsWith("NotModelled.SetIndexFromBoundary", mdbBoundary.Description, StringComparison.Ordinal);
        OkVoid(Method(mrs, "Close"));
        OkVoid(Method(mdb, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. r-q49-dt2-draftprops/dt2-index-keys-asc-desc-accdb (d751b74600.a2 steps 150..221)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q49_dt2_index_keys_asc_desc_steps_150_to_221_match_ace16_parity()
    {
        // evidence/r-q49-dt2-draftprops/dt2-index-keys-asc-desc-accdb (d751b74600.a2 steps 150..221)
        string dbPath = CopyFixture(AccdbEmptyFixture, "dt2-index-keys-asc-desc.accdb");
        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        OkVoid(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, D DATETIME2)", DbFailOnError));
        OkVoid(Method(db, "Execute", "CREATE INDEX IX_D ON T (D)", DbFailOnError));
        OkVoid(Method(db, "Execute", "CREATE INDEX IX_DD ON T (D DESC)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T VALUES (1, '0001-01-01 00:00:00.0000000')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T VALUES (2, '0001-01-02 01:02:03.1234567')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T VALUES (3, '1899-12-30 00:00:00.0000000')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T VALUES (4, '2026-03-05 13:45:01.1234567')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T VALUES (5, '2026-03-05 13:45:01.1234568')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T VALUES (6, '9999-12-31 23:59:59.9999999')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T VALUES (7, Null)", DbFailOnError));
        OkVoid(Method(db, "Close"));

        DaoDatabaseObject dbr = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, true));
        DaoRecordsetObject rs = As<DaoRecordsetObject>(Method(dbr, "OpenRecordset", "T", 1));
        OkVoid(Put(rs, "Index", "IX_D"));
        DispatchObject rfs = As<DispatchObject>(Get(rs, "Fields"));
        DispatchObject fid = As<DispatchObject>(Get(rfs, "Item", "ID"));
        DispatchObject fd = As<DispatchObject>(Get(rfs, "Item", "D"));

        // Step 159: walk IX_D to EOF
        int[] expectedAsc = [7, 1, 2, 3, 4, 5, 6];
        for (int i = 0; i < expectedAsc.Length; i++)
        {
            Assert.False(BoolOf(Get(rs, "EOF")));
            Assert.Equal(expectedAsc[i], Int32Of(Get(fid, "Value")));
            OkVoid(Method(rs, "MoveNext"));
        }
        Assert.True(BoolOf(Get(rs, "EOF")));

        // Steps 160..164: Index = "IX_DD" from EOF leaves EOF = -1 so the while(!EOF) loop reads 0 rows!
        OkVoid(Put(rs, "Index", "IX_DD"));
        Assert.True(BoolOf(Get(rs, "EOF")));

        // Steps 165..217: Index = "IX_D" repositions underlying cursor to row 0 (ID=7, D=NULL); six Seek calls fail 3421 leaving ID=7, D=NULL, NoMatch=0!
        OkVoid(Put(rs, "Index", "IX_D"));
        object[] seekArgs =
        [
            "0001-01-01 00:00:00.0000000",
            "0001-01-02 01:02:03.1234567",
            "2026-03-05 13:45:01.1234567",
            "2026-03-05 13:45:01.1234568",
            "9999-12-31 23:59:59.9999999",
            new OleDateArg(0.0),
            "2025-01-01 00:00:00.0000000",
        ];
        foreach (object arg in seekArgs)
        {
            Assert.Equal(3421, Fail(Method(rs, "Seek", "=", arg)).Number);
            Assert.Equal(1, DaoErrorCount(eng));
            Assert.Equal(3421, FirstDaoErrorNumber(eng));
            Assert.False(BoolOf(Get(rs, "NoMatch")));
            Assert.Equal(7, Int32Of(Get(fid, "Value")));
            AssertNull(Get(fd, "Value"));
        }

        OkVoid(Method(rs, "Close"));
        OkVoid(Method(dbr, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q87_indexed_ado_dt2_write_and_ado_dao_readback_replay_with_exact_pages()
    {
        // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1)
        Dictionary<string, byte[]> snaps = ReadLabelSnapshots(
            "r-q87-ready-gate",
            "dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb");
        byte[] afterSetup = snaps["after-setup"];
        byte[] afterAdoClose = snaps["after-ado-close"];

        string dbPath = Path.Combine(_tempDir, "q87-corrupt-dt2-ado-dao.accdb");
        File.WriteAllBytes(dbPath, afterSetup);

        // Calls 18..67: ADO AddNew/Update VT_DATE 0 into T (unindexed) and TI (CREATE INDEX IX_D ON TI (D)).
        ConnectionObject cn = OpenAdoConnection(dbPath);
        AdoRecordsetObject rsW = CreateAdoRecordset();
        OkVoid(Put(rsW, "CursorLocation", AdUseServer));
        OkVoid(Method(rsW, "Open", "SELECT ID, D FROM T ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic));
        AdoFieldsObject wFlds = As<AdoFieldsObject>(Get(rsW, "Fields"));
        AdoFieldObject wId = As<AdoFieldObject>(Get(wFlds, "Item", "ID"));
        AdoFieldObject wD = As<AdoFieldObject>(Get(wFlds, "Item", "D"));
        OkVoid(Method(rsW, "AddNew"));
        OkVoid(Put(wId, "Value", 3));
        OkVoid(Put(wD, "Value", new OleDateArg(0.0)));
        OkVoid(Method(rsW, "Update"));
        Assert.Equal(0, ConnectionErrorCount(cn));
        ClearConnectionErrors(cn);
        OkVoid(Method(rsW, "Close"));

        AdoRecordsetObject rsWI = CreateAdoRecordset();
        OkVoid(Put(rsWI, "CursorLocation", AdUseServer));
        OkVoid(Method(rsWI, "Open", "SELECT ID, D FROM TI ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic));
        AdoFieldsObject wiFlds = As<AdoFieldsObject>(Get(rsWI, "Fields"));
        AdoFieldObject wiId = As<AdoFieldObject>(Get(wiFlds, "Item", "ID"));
        AdoFieldObject wiD = As<AdoFieldObject>(Get(wiFlds, "Item", "D"));
        OkVoid(Method(rsWI, "AddNew"));
        OkVoid(Put(wiId, "Value", 3));
        OkVoid(Put(wiD, "Value", new OleDateArg(0.0)));
        OkVoid(Method(rsWI, "Update"));
        Assert.Equal(0, ConnectionErrorCount(cn));
        ClearConnectionErrors(cn);
        OkVoid(Method(rsWI, "CancelUpdate"));
        OkVoid(Method(rsWI, "Close"));

        // Calls 68..123: ADO Forward-Only Server readback (cn.Execute)
        AdoRecordsetObject rsFwd = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT ID, D FROM T ORDER BY ID"));
        AdoFieldsObject f1 = As<AdoFieldsObject>(Get(rsFwd, "Fields"));
        AdoFieldObject f1Id = As<AdoFieldObject>(Get(f1, "Item", "ID"));
        AdoFieldObject f1D = As<AdoFieldObject>(Get(f1, "Item", "D"));
        Assert.Equal(135, Int32Of(Get(f1D, "Type")));
        Assert.Equal(42, Int32Of(Get(f1D, "DefinedSize")));

        // Row 1 (ASCII)
        Assert.False(BoolOf(Get(rsFwd, "EOF")));
        Assert.Equal(1, Int32Of(Get(f1Id, "Value")));
        Assert.Equal(42, Int32Of(Get(f1D, "ActualSize")));
        Failure fwdRow1 = Fail(Get(f1D, "Value"));
        Assert.Equal(unchecked((int)0x80040E21), fwdRow1.Scode);
        Assert.Equal(5000000, fwdRow1.HelpContext);
        AssertSingleConnectionError(cn, unchecked((int)0x80040E21), 0, "", "Microsoft Access Database Engine",
            "Multiple-step OLE DB operation generated errors. Check each OLE DB status value, if available. No work was done.");
        ClearConnectionErrors(cn);
        OkVoid(Method(rsFwd, "MoveNext"));

        // Row 2 (NULL)
        Assert.False(BoolOf(Get(rsFwd, "EOF")));
        Assert.Equal(2, Int32Of(Get(f1Id, "Value")));
        Assert.Equal(0, Int32Of(Get(f1D, "ActualSize")));
        AssertNull(Get(f1D, "Value"));
        Assert.Equal(0, ConnectionErrorCount(cn));
        OkVoid(Method(rsFwd, "MoveNext"));

        // Row 3 (raw DBTIMESTAMP)
        Assert.False(BoolOf(Get(rsFwd, "EOF")));
        Assert.Equal(3, Int32Of(Get(f1Id, "Value")));
        Assert.Equal(42, Int32Of(Get(f1D, "ActualSize")));
        Failure fwdRow3 = Fail(Get(f1D, "Value"));
        Assert.Equal(unchecked((int)0x80040E39), fwdRow3.Scode);
        Assert.Equal(5003049, fwdRow3.HelpContext);
        AssertSingleConnectionError(cn, unchecked((int)0x80040E39), -78972086, "3049", "Microsoft Access Database Engine",
            "Cannot open database ''. It may not be a database that your application recognizes, or the file may be corrupt.");
        ClearConnectionErrors(cn);
        OkVoid(Method(rsFwd, "MoveNext"));
        Assert.True(BoolOf(Get(rsFwd, "EOF")));
        OkVoid(Method(rsFwd, "Close"));

        // Calls 124..179: ADO Server Keyset (2, 1, 3) readback
        AdoRecordsetObject rsKs = CreateAdoRecordset();
        OkVoid(Put(rsKs, "CursorLocation", AdUseServer));
        OkVoid(Method(rsKs, "Open", "SELECT ID, D FROM T ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic));
        AdoFieldsObject f2 = As<AdoFieldsObject>(Get(rsKs, "Fields"));
        AdoFieldObject f2Id = As<AdoFieldObject>(Get(f2, "Item", "ID"));
        AdoFieldObject f2D = As<AdoFieldObject>(Get(f2, "Item", "D"));

        // Row 1 (ASCII)
        Assert.Equal(1, Int32Of(Get(f2Id, "Value")));
        Assert.Equal(42, Int32Of(Get(f2D, "ActualSize")));
        Assert.Equal(unchecked((int)0x80040E21), Fail(Get(f2D, "Value")).Scode);
        AssertSingleConnectionError(cn, unchecked((int)0x80040E21), 0, "", "Microsoft Access Database Engine",
            "Multiple-step OLE DB operation generated errors. Check each OLE DB status value, if available. No work was done.");
        ClearConnectionErrors(cn);
        OkVoid(Method(rsKs, "MoveNext"));

        // Row 2 (NULL)
        Assert.Equal(2, Int32Of(Get(f2Id, "Value")));
        Assert.Equal(0, Int32Of(Get(f2D, "ActualSize")));
        AssertNull(Get(f2D, "Value"));
        Assert.Equal(0, ConnectionErrorCount(cn));
        OkVoid(Method(rsKs, "MoveNext"));

        // Row 3 (raw DBTIMESTAMP)
        Assert.Equal(3, Int32Of(Get(f2Id, "Value")));
        Assert.Equal(42, Int32Of(Get(f2D, "ActualSize")));
        Failure ksRow3 = Fail(Get(f2D, "Value"));
        Assert.Equal(unchecked((int)0x80040E39), ksRow3.Scode);
        Assert.Equal(5003049, ksRow3.HelpContext);
        AssertSingleConnectionError(cn, unchecked((int)0x80040E39), -78972086, "3049", "Microsoft Access Database Engine",
            "Cannot open database ''. It may not be a database that your application recognizes, or the file may be corrupt.");
        ClearConnectionErrors(cn);

        // Negative boundary: post-error reread on KeysetRowSource refuses honestly by name.
        Failure ksPostErr = Fail(Get(f2D, "Value"));
        Assert.Equal(FailureKind.NotModelled, ksPostErr.Kind);
        Assert.StartsWith("NotModelled.AdoKeysetCorruptDateTime2AfterError", ksPostErr.Description, StringComparison.Ordinal);

        OkVoid(Method(rsKs, "MoveNext"));
        Assert.True(BoolOf(Get(rsKs, "EOF")));
        OkVoid(Method(rsKs, "Close"));

        // Calls 180..221: ADO Client Static (3, 3, 1) readback
        AdoRecordsetObject rsCli = CreateAdoRecordset();
        OkVoid(Put(rsCli, "CursorLocation", AdUseClient));
        OkVoid(Method(rsCli, "Open", "SELECT ID, D FROM T ORDER BY ID", cn, AdOpenStatic, AdLockReadOnly));
        Assert.Equal(1, Int32Of(Get(rsCli, "State")));
        Assert.Equal(0, ConnectionErrorCount(cn));
        AdoFieldsObject f3 = As<AdoFieldsObject>(Get(rsCli, "Fields"));
        AdoFieldObject f3Id = As<AdoFieldObject>(Get(f3, "Item", "ID"));
        AdoFieldObject f3D = As<AdoFieldObject>(Get(f3, "Item", "D"));

        // Row 1 (ASCII -> exact 64-bit IEEE-754 bits 0x40e67d52556da155 = 46058.57292825232)
        Assert.False(BoolOf(Get(rsCli, "EOF")));
        Assert.Equal(1, Int32Of(Get(f3Id, "Value")));
        Assert.Equal(16, Int32Of(Get(f3D, "ActualSize")));
        Assert.Equal(0x40e67d52556da155L, DateBitsOf(Get(f3D, "Value")));

        // Row 2 (NULL)
        OkVoid(Method(rsCli, "MoveNext"));
        Assert.False(BoolOf(Get(rsCli, "EOF")));
        Assert.Equal(2, Int32Of(Get(f3Id, "Value")));
        Assert.Equal(0, Int32Of(Get(f3D, "ActualSize")));
        AssertNull(Get(f3D, "Value"));

        // MoveNext onto Row 3 (raw DBTIMESTAMP) -> 0x80004005 (Microsoft Cursor Engine), stays at EOF=0 on ID=2
        Failure cliMove = Fail(Method(rsCli, "MoveNext"));
        Assert.Equal(unchecked((int)0x80004005), cliMove.Scode);
        Assert.Equal("Microsoft Cursor Engine", cliMove.Source);
        Assert.Equal("Data provider or other service returned an E_FAIL status.", cliMove.Description);
        Assert.Equal(0, cliMove.HelpContext);
        AssertSingleConnectionError(cn, unchecked((int)0x80004005), 0, "", "Microsoft Cursor Engine",
            "Data provider or other service returned an E_FAIL status.");
        ClearConnectionErrors(cn);
        Assert.False(BoolOf(Get(rsCli, "EOF")));
        Assert.Equal(2, Int32Of(Get(f3Id, "Value")));

        // RecordCount -> 0x80004005 (Microsoft Cursor Engine)
        Failure cliCount = Fail(Get(rsCli, "RecordCount"));
        Assert.Equal(unchecked((int)0x80004005), cliCount.Scode);
        Assert.Equal("Microsoft Cursor Engine", cliCount.Source);
        Assert.Equal("Data provider or other service returned an E_FAIL status.", cliCount.Description);

        // Gate 4 Finding #1: unrecorded operations on Client Static with deferred E_FAIL row refuse cleanly without crashing.
        Assert.StartsWith("NotModelled.AdoClientDeferredFetchErrorOp", Fail(Put(rsCli, "Sort", "ID")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoClientDeferredFetchErrorOp", Fail(Put(rsCli, "Filter", "ID = 1")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoClientDeferredFetchErrorOp", Fail(Method(rsCli, "Clone")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoClientDeferredFetchErrorOp", Fail(Method(rsCli, "MoveLast")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoClientDeferredFetchErrorOp", Fail(Get(rsCli, "Bookmark")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoClientDeferredFetchErrorOp", Fail(Get(rsCli, "PageCount")).Description, StringComparison.Ordinal);

        OkVoid(Method(rsCli, "Close"));

        // Negative boundary: Client Static (3, 3, 1) whose row 0 is corrupt DATETIME2 refuses by name.
        AdoRecordsetObject rsCliRow0 = CreateAdoRecordset();
        OkVoid(Put(rsCliRow0, "CursorLocation", AdUseClient));
        Failure cliRow0Fail = Fail(Method(rsCliRow0, "Open", "SELECT ID, D FROM T WHERE ID = 3", cn, AdOpenStatic, AdLockReadOnly));
        Assert.Equal(FailureKind.NotModelled, cliRow0Fail.Kind);
        Assert.StartsWith("NotModelled.AdoClientCursorCorruptDateTime2AtRow0", cliRow0Fail.Description, StringComparison.Ordinal);

        OkVoid(Method(cn, "Close"));

        // Verify exact byte-for-byte parity on pages 1..51 against 1f7121b281.a1 after-ado-close!
        byte[] actualAfterClose = File.ReadAllBytes(dbPath);
        Assert.Equal(afterAdoClose.Length, actualAfterClose.Length);
        int pageSize = FormatDescriptor.Jet4Family.PageSize;
        for (int p = 1; p < afterAdoClose.Length / pageSize; p++)
        {
            Assert.True(
                afterAdoClose.AsSpan(p * pageSize, pageSize).SequenceEqual(actualAfterClose.AsSpan(p * pageSize, pageSize)),
                $"Page {p} differed from ACE 16 after-ado-close");
        }

        // Calls 228..365: DAO readback of T via Table (1), Dynaset (2), Snapshot (4) and TI via Table (1) + IX_D!
        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject dbR = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, true));

        // Table (1) on T
        DaoRecordsetObject drs1 = As<DaoRecordsetObject>(Method(dbR, "OpenRecordset", "T", 1));
        AssertDaoThreeRows(eng, drs1, [1, 2, 3]);
        OkVoid(Method(drs1, "Close"));

        // Dynaset (2) on SELECT ID, D FROM T ORDER BY ID
        SelectRecordsetObject drs2 = As<SelectRecordsetObject>(Method(dbR, "OpenRecordset", "SELECT ID, D FROM T ORDER BY ID", 2));
        AssertDaoThreeRows(eng, drs2, [1, 2, 3]);
        OkVoid(Method(drs2, "Close"));

        // Snapshot (4) on SELECT ID, D FROM T ORDER BY ID
        SelectRecordsetObject drs4 = As<SelectRecordsetObject>(Method(dbR, "OpenRecordset", "SELECT ID, D FROM T ORDER BY ID", 4));
        AssertDaoThreeRows(eng, drs4, [1, 2, 3]);
        OkVoid(Method(drs4, "Close"));

        // Table (1) on TI (storage order, then IX_D order: ID=2 NULL, ID=1 ASCII, ID=3 null BSTR pointer)
        DaoRecordsetObject drsti = As<DaoRecordsetObject>(Method(dbR, "OpenRecordset", "TI", 1));
        AssertDaoThreeRows(eng, drsti, [1, 2, 3]);
        OkVoid(Put(drsti, "Index", "IX_D"));
        OkVoid(Method(drsti, "MoveFirst"));
        AssertDaoThreeRows(eng, drsti, [2, 1, 3]);
        OkVoid(Method(drsti, "Close"));

        OkVoid(Method(dbR, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 #211..#261)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q77_client_static_datetime2_matches_all_seven_rows_exact_bits_and_errors()
    {
        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 26..40, 211..261)
        string dbPath = CopyFixture(AccdbEmptyFixture, "q77-client-dt2.accdb");
        DBEngineObject eng = OpenDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        OkVoid(Method(db, "Execute", "CREATE TABLE TDT2 (Id LONG CONSTRAINT PK_TDT2 PRIMARY KEY, D DATETIME2)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO TDT2 VALUES (1, '2026-03-05 13:45:01.1234567')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO TDT2 VALUES (2, '2026-03-05 13:45:01')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO TDT2 VALUES (3, '0001-01-01 00:00:00.0000000')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO TDT2 VALUES (4, '9999-12-31 23:59:59.9999999')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO TDT2 VALUES (5, #2026-03-05 13:45:01#)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO TDT2 VALUES (6, '2026-03-05')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO TDT2 VALUES (7, Null)", DbFailOnError));
        OkVoid(Method(db, "Execute", "UPDATE TDT2 SET D = '2026-06-01 08:09:10.7654321' WHERE Id = 1", DbFailOnError));
        OkVoid(Method(db, "Execute", "UPDATE TDT2 SET D = #2026-06-02# WHERE Id = 2", DbFailOnError));
        OkVoid(Method(db, "Close"));

        ConnectionObject cn = OpenAdoConnection(dbPath, mode: 1);
        AdoRecordsetObject ac = CreateAdoRecordset();
        OkVoid(Put(ac, "CursorLocation", AdUseClient));
        OkVoid(Method(ac, "Open", "SELECT Id, D FROM TDT2 ORDER BY Id", cn, AdOpenStatic, AdLockReadOnly, AdCmdText));
        AdoFieldsObject acf = As<AdoFieldsObject>(Get(ac, "Fields"));
        AdoFieldObject aci = As<AdoFieldObject>(Get(acf, "Item", "Id"));
        AdoFieldObject acd = As<AdoFieldObject>(Get(acf, "Item", "D"));
        Assert.Equal(135, Int32Of(Get(acd, "Type")));
        Assert.Equal(42, Int32Of(Get(acd, "DefinedSize")));

        // Row 1: 2026-06-01 08:09:10.0000000 -> ACE month-1 (2026-05-01 08:09:10) = 0x40e687eaded097b4
        Assert.Equal(1, Int32Of(Get(aci, "Value")));
        Assert.Equal(16, Int32Of(Get(acd, "ActualSize")));
        Assert.Equal(0x40e687eaded097b4L, DateBitsOf(Get(acd, "Value")));
        OkVoid(Method(ac, "MoveNext"));

        // Row 2: 2026-06-02 00:00:00.0000000 -> ACE month-1 (2026-05-02) = 0x40e6880000000000
        Assert.Equal(2, Int32Of(Get(aci, "Value")));
        Assert.Equal(16, Int32Of(Get(acd, "ActualSize")));
        Assert.Equal(0x40e6880000000000L, DateBitsOf(Get(acd, "Value")));
        OkVoid(Method(ac, "MoveNext"));

        // Row 3: 0001-01-01 -> ActualSize 16, Value fails Cursor Engine 0x80040E21
        Assert.Equal(3, Int32Of(Get(aci, "Value")));
        Assert.Equal(16, Int32Of(Get(acd, "ActualSize")));
        Failure r3 = Fail(Get(acd, "Value"));
        Assert.Equal(unchecked((int)0x80040E21), r3.Scode);
        Assert.Equal("Microsoft Cursor Engine", r3.Source);
        Assert.Equal("Multiple-step operation generated errors. Check each status value.", r3.Description);
        // Gate 4 Finding #4: unobserved NativeError/SQLState on Cursor Engine 0x80040E21 refuse honestly by name.
        DispatchObject errs3 = As<DispatchObject>(Get(cn, "Errors"));
        Assert.Equal(1, Int32Of(Get(errs3, "Count")));
        DispatchObject err3 = As<DispatchObject>(Get(errs3, "Item", 0));
        Assert.StartsWith("NotModelled.AdoErrorDetail", Fail(Get(err3, "NativeError")).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoErrorDetail", Fail(Get(err3, "SQLState")).Description, StringComparison.Ordinal);
        ClearConnectionErrors(cn);
        OkVoid(Method(ac, "MoveNext"));

        // Row 4: 9999-12-31 (Nov 31 invalid) -> ActualSize 16, Value fails Cursor Engine 0x80040E21
        Assert.Equal(4, Int32Of(Get(aci, "Value")));
        Assert.Equal(16, Int32Of(Get(acd, "ActualSize")));
        Failure r4 = Fail(Get(acd, "Value"));
        Assert.Equal(unchecked((int)0x80040E21), r4.Scode);
        Assert.Equal("Microsoft Cursor Engine", r4.Source);
        OkVoid(Method(ac, "MoveNext"));

        // Row 5: 2026-03-05 13:45:01.0000000 -> ACE month-1 (2026-02-05 13:45:01) = 0x40e67d52556d9b1e
        Assert.Equal(5, Int32Of(Get(aci, "Value")));
        Assert.Equal(16, Int32Of(Get(acd, "ActualSize")));
        Assert.Equal(0x40e67d52556d9b1eL, DateBitsOf(Get(acd, "Value")));
        OkVoid(Method(ac, "MoveNext"));

        // Row 6: 2026-03-05 00:00:00.0000000 -> ACE month-1 (2026-02-05) = 0x40e67d4000000000
        Assert.Equal(6, Int32Of(Get(aci, "Value")));
        Assert.Equal(16, Int32Of(Get(acd, "ActualSize")));
        Assert.Equal(0x40e67d4000000000L, DateBitsOf(Get(acd, "Value")));
        OkVoid(Method(ac, "MoveNext"));

        // Row 7: NULL -> ActualSize 0, VT_NULL
        Assert.Equal(7, Int32Of(Get(aci, "Value")));
        Assert.Equal(0, Int32Of(Get(acd, "ActualSize")));
        AssertNull(Get(acd, "Value"));
        OkVoid(Method(ac, "MoveNext"));
        Assert.True(BoolOf(Get(ac, "EOF")));

        OkVoid(Method(ac, "Close"));
        OkVoid(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private readonly record struct OleDateArg(double Value);

    private void AssertDaoThreeRows(DBEngineObject eng, DispatchObject rs, int[] expectedIds)
    {
        DispatchObject flds = As<DispatchObject>(Get(rs, "Fields"));
        DispatchObject fId = As<DispatchObject>(Get(flds, "Item", "ID"));
        DispatchObject fD = As<DispatchObject>(Get(flds, "Item", "D"));

        for (int i = 0; i < expectedIds.Length; i++)
        {
            Assert.False(BoolOf(Get(rs, "EOF")));
            int id = Int32Of(Get(fId, "Value"));
            Assert.Equal(expectedIds[i], id);
            CallResult dVal = Get(fD, "Value");
            Assert.True(dVal.Failure is null, dVal.Failure?.Description);
            if (id == 1)
            {
                Assert.Equal("03/05/2026 13:45:01.1234567", TextOf(dVal));
            }
            else if (id == 2)
            {
                AssertNull(dVal);
            }
            else
            {
                AssertNullBstr(dVal);
            }
            Assert.Equal(0, DaoErrorCount(eng));
            OkVoid(Method(rs, "MoveNext"));
        }
        Assert.True(BoolOf(Get(rs, "EOF")));
    }

    private void AssertSingleConnectionError(
        ConnectionObject cn,
        int expectedNumber,
        int expectedNativeError,
        string expectedSqlState,
        string expectedSource,
        string expectedDescription)
    {
        DispatchObject errs = As<DispatchObject>(Get(cn, "Errors"));
        Assert.Equal(1, Int32Of(Get(errs, "Count")));
        DispatchObject err = As<DispatchObject>(Get(errs, "Item", 0));
        Assert.Equal(expectedNumber, Int32Of(Get(err, "Number")));
        Assert.Equal(expectedNativeError, Int32Of(Get(err, "NativeError")));
        Assert.Equal(expectedSqlState, TextOf(Get(err, "SQLState")));
        Assert.Equal(expectedSource, TextOf(Get(err, "Source")));
        Assert.Equal(expectedDescription, TextOf(Get(err, "Description")));
    }

    private int ConnectionErrorCount(ConnectionObject cn)
    {
        DispatchObject errs = As<DispatchObject>(Get(cn, "Errors"));
        return Int32Of(Get(errs, "Count"));
    }

    private void ClearConnectionErrors(ConnectionObject cn)
    {
        DispatchObject errs = As<DispatchObject>(Get(cn, "Errors"));
        OkVoid(Method(errs, "Clear"));
    }

    private int DaoErrorCount(DBEngineObject eng)
    {
        DispatchObject errs = As<DispatchObject>(Get(eng, "Errors"));
        return Int16Of(Get(errs, "Count"));
    }

    private int FirstDaoErrorNumber(DBEngineObject eng)
    {
        DispatchObject errs = As<DispatchObject>(Get(eng, "Errors"));
        DispatchObject e0 = As<DispatchObject>(Get(errs, "Item", 0));
        return Int32Of(Get(e0, "Number"));
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private string CopyFixture(string sha256, string destName)
    {
        ArtifactStore store = ArtifactStore.ForRepository(RepoRoot());
        string path = Path.Combine(_tempDir, destName);
        File.WriteAllBytes(path, store.ReadAll(sha256));
        return path;
    }

    private static Dictionary<string, byte[]> ReadLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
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
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }

    private DBEngineObject OpenDaoEngine()
    {
        nint raw = 0;
        Assert.Equal(0, DBEngineObject.Create(new HostBinding(s_nextBinding++, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private ConnectionObject OpenAdoConnection(string dbPath, int? mode = null)
    {
        nint raw = 0;
        Assert.Equal(0, ConnectionObject.Create(new HostBinding(s_nextBinding++, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        ConnectionObject cn = ComObject.Recover<ConnectionObject>(raw);
        _ptrs[cn] = raw;
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        if (mode is { } m)
        {
            OkVoid(Put(cn, "Mode", m));
        }
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint raw = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(new HostBinding(s_nextBinding++, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(raw);
        _ptrs[rs] = raw;
        return rs;
    }

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = PackOne(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.PropertyGet);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = PackOne(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [PackOne(value)]);

    private nint PackOne(object? arg)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (arg)
        {
            case null:
                cell->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case int n:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = n;
                break;
            case OleDateArg d:
                cell->Vt = (ushort)VarType.Date;
                cell->Double = d.Value;
                break;
            case string s:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = _ptrs[obj];
                break;
            default:
                throw new NotSupportedException($"Unsupported argument {arg?.GetType()}");
        }
        return (nint)cell;
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint raw = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, raw);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(raw);
            r.Value!.Dispose();
        }
        _held.Add(raw);
        T obj = ComObject.Recover<T>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return r.Failure;
    }

    private static bool BoolOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bool, v.Type);
        bool b = (short)v.Int64 != 0;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return b;
    }

    private static short Int16Of(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I2, v.Type);
        short n = (short)v.Int64;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return n;
    }

    private static int Int32Of(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I4, v.Type);
        int n = (int)v.Int64;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return n;
    }

    private static long DateBitsOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Date, v.Type);
        long bits = v.Int64;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return bits;
    }

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bstr, v.Type);
        string text = v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return text;
    }

    private static void AssertNull(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Null, v.Type);
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static void AssertNullBstr(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bstr, v.Type);
        Assert.Equal(0, v.Pointer);
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }
}
