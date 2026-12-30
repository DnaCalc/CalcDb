using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 222 Track A tests (<c>W-08</c>, <c>II-12</c>, <c>II-15</c>; <c>v1.3.1-master-plan.md</c> §4.2, §6, §9
/// <c>C-6</c>/<c>C-7</c>/<c>H-3</c>; <c>evidence/r-q124-getrows-ceiling/</c>):
/// <list type="bullet">
/// <item><b>Perf-1:</b> <see cref="ComDatabaseSession.IsPageTimeoutExpired"/> zero-syscall poll throttling after 5 s
/// uptime and during pending external-write windows, <c>AdvanceDiskRefreshClockForTest</c> throttle reset,
/// <c>DBEngine.SetOption(dbPageTimeout=6, ...)</c> lowering without oversleep, wiring into
/// <see cref="DatabaseObject.RefreshIfPageTimeoutExpired"/>, and single-check hoisting in <c>GetRows</c>.</item>
/// <item><b>Perf-2 (Part 2A):</b> Zero-copy <c>PageCache.ReadView</c>-per-serial lazy unordered snapshot retention
/// preserving <c>CUR-POP</c> chunk isolation across intervening committed <c>UPDATE</c>s, zero <c>ReadView</c> leaks
/// after <c>Requery</c>/<c>Close</c>, and 100k-row <c>MoveLast -&gt; MoveFirst -&gt; GetRows(100_000)</c> without
/// <c>GetRowsCountCeiling</c> / <c>GetRowsUnshrunkArray</c> refusal.</item>
/// <item><b>Perf-2 (Part 2B / <c>r-q124-getrows-ceiling</c>):</b> Exact x64 DAO <c>3035</c> threshold, empty/EOF/BOF
/// <c>3021</c> (retiring <c>NotModelled.GetRowsAtBof</c>), self-deleted row-0 degenerate <c>[0+0, 0+cols]</c>,
/// middle-band shrunk arrays (<c>5001, 65537, 100000, 1000001</c>), and exact unshrunk-array cliff across
/// <c>1..10</c> columns, Table/Dynaset/Snapshot/ForwardOnly cursors (<c>Options = 0</c> &amp; <c>256</c>), and
/// ACCDB &amp; Jet 4 MDB.</item>
/// <item><b>Perf-4:</b> Inline 16-byte <c>VT_DECIMAL</c> in <see cref="CallResult"/>, zero-LOH chunked
/// <see cref="DaoGetRowsBuffer"/> spanning multiple pooled chunks (&gt; 3,072 cells), and leak-free partial-row
/// rollback/disposal.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave222DaoPerfAndGetRowsTests : ComManagedTestBase
{
    private const int DbOpenForwardOnly = 8;
    private const int DbForwardOnlyOpt = 256;
    private const int DbFailOnError = 128;
    private const int DbPageTimeoutOption = 6;

    // =========================================================================
    // 1. Perf-1: ComDatabaseSession poll throttling & SetOption(dbPageTimeout)
    // =========================================================================

    [Fact]
    public void Perf1_IsPageTimeoutExpired_throttles_OS_syscalls_after_5s_uptime_and_during_pending_window()
    {
        string dbPath = CreateFreshDatabase("w222-perf1-throttle.accdb", DbVersion120);
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: engA);
        Ok(Method(dbA, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbFailOnError));
        Ok(Method(dbA, "Execute", "INSERT INTO T VALUES (1, 10)", DbFailOnError));
        Ok(Method(dbA, "Execute", "INSERT INTO T VALUES (2, 20)", DbFailOnError));
        DatabaseObject dbB = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: engB);
        try
        {

            // Simulate > 5 s uptime with zero external writes.
            dbA.Session.AdvanceDiskRefreshClockForTest(6000);
            long pollsBeforeClean = dbA.Session.ExternalOsPollCount;
            for (int i = 0; i < 200; i++)
            {
                Assert.False(dbA.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
            }
            // Only the first check polls the OS; subsequent 199 calls hit the lock-free Volatile.Read fast path.
            Assert.Equal(pollsBeforeClean + 1, dbA.Session.ExternalOsPollCount);

            // Peer B commits an update (creating a < 5 s pending in-proc write).
            Ok(Method(dbB, "Execute", "UPDATE T SET V = 99 WHERE ID = 1", DbFailOnError));

            // Advance clock by 1000 ms (resets throttle; pending write age ~1000 ms < 5000 ms).
            dbA.Session.AdvanceDiskRefreshClockForTest(1000);
            long pollsBeforePending = dbA.Session.ExternalOsPollCount;
            for (int i = 0; i < 200; i++)
            {
                Assert.False(dbA.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
            }
            // Still only 1 OS poll across the entire remaining pending external-write window.
            Assert.Equal(pollsBeforePending + 1, dbA.Session.ExternalOsPollCount);

            // Advance past 5000 ms total age -> IsPageTimeoutExpired flips true (and stays true until refresh).
            dbA.Session.AdvanceDiskRefreshClockForTest(4500);
            Assert.True(dbA.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
            Assert.True(dbA.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
        }
        finally
        {
            Ok(Method(dbB, "Close"));
            Ok(Method(dbA, "Close"));
        }
    }

    [Fact]
    public void Perf1_SetOption_dbPageTimeout_lowers_timeout_without_oversleep_and_hoists_in_GetRows()
    {
        string dbPath = CreateFreshDatabase("w222-perf1-setoption.accdb", DbVersion120);
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: engA);
        Ok(Method(dbA, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, S TEXT(20))", DbFailOnError));
        for (int i = 1; i <= 50; i++)
        {
            Ok(Method(dbA, "Execute", $"INSERT INTO T VALUES ({i}, {i * 10}, 'R{i}')", DbFailOnError));
        }
        DatabaseObject dbB = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: engB);
        try
        {

            SelectRecordsetObject rsA = Recover<SelectRecordsetObject>(Ok(Method(dbA, "OpenRecordset", "SELECT ID, V, S FROM T ORDER BY ID", DbOpenDynaset)));
            Assert.Equal(10, Int32Value(Ok(Get(rsA, "Collect", "V"))));

            // GetRows after > 5 s uptime hoists RefreshIfPageTimeoutExpired once across all rows × cols.
            dbA.Session.AdvanceDiskRefreshClockForTest(6000);
            long pollsBeforeGetRows = dbA.Session.ExternalOsPollCount;
            using (OwnedVariant grid = TakeArray(Ok(Method(rsA, "GetRows", 50))))
            {
                Assert.Equal([(0, 3), (0, 50)], SafeArrays.Shape(grid.Pointer->Pointer));
            }
            Assert.True(dbA.Session.ExternalOsPollCount - pollsBeforeGetRows <= 1);
            Ok(Method(rsA, "MoveFirst"));

            // Peer B commits an update; advance dbA by 700 ms (< default 5000 ms) and trigger throttle caching at 5000 ms.
            Ok(Method(dbB, "Execute", "UPDATE T SET V = 777 WHERE ID = 1", DbFailOnError));
            dbA.Session.AdvanceDiskRefreshClockForTest(700);
            Assert.False(dbA.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));
            Assert.Equal(10, Int32Value(Ok(Get(rsA, "Collect", "V"))));

            // Lower dbPageTimeout to 500 ms via DBEngine.SetOption(6, 500): must NOT oversleep the 5000 ms throttle!
            Ok(Method(engA, "SetOption", DbPageTimeoutOption, 500));
            Assert.Equal(500, engA.Engine.PageTimeoutMs);
            Assert.True(dbA.Session.IsPageTimeoutExpired(engA.Engine.PageTimeoutMs));

            // Dynaset Field.Value / Collect now honors Engine.PageTimeoutMs (500 ms) and refreshes to 777.
            Assert.Equal(777, Int32Value(Ok(Get(rsA, "Collect", "V"))));

            // Non-positive value restores ACE default (5000 ms).
            Ok(Method(engA, "SetOption", DbPageTimeoutOption, 0));
            Assert.Equal(EngineState.DefaultPageTimeoutMs, engA.Engine.PageTimeoutMs);
            Ok(Method(rsA, "Close"));
        }
        finally
        {
            Ok(Method(dbB, "Close"));
            Ok(Method(dbA, "Close"));
        }
    }

    // =========================================================================
    // 2. Perf-2 (Part 2A): Zero-copy ReadView-per-serial lazy unordered snapshot
    // =========================================================================

    [Fact]
    public void Perf2_Lazy_unordered_snapshot_preserves_CUR_POP_chunk_isolation_and_leaks_zero_ReadViews()
    {
        string dbPath = CreateFreshDatabase("w222-perf2-curpop.accdb", DbVersion120);
        ExecuteAdoDdl(dbPath, "CREATE TABLE BigPop (ID LONG CONSTRAINT PK_BigPop PRIMARY KEY, V LONG, Txt TEXT(30), DecVal DECIMAL(10, 2))");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE H10 (N LONG CONSTRAINT PK_H10 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 10; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H10 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute",
                "INSERT INTO BigPop (ID, V, Txt, DecVal) " +
                "SELECT a.N * 100 + b.N * 10 + c.N + 1, a.N * 100 + b.N * 10 + c.N + 1, 'R' & CStr(a.N * 100 + b.N * 10 + c.N + 1), (a.N * 100 + b.N * 10 + c.N + 1) + 0.25 " +
                "FROM H10 AS a, H10 AS b, H10 AS c WHERE a.N < 7",
                DbFailOnError));

            int baselineViews = db.Session.Cache.CaptureRetentionAccounting().RegisteredViews;

            // Open unordered ACCDB snapshot -> row 0 populates at S0 -> registers 1 ReadView.
            SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V, Txt, DecVal FROM BigPop", DbOpenSnapshot)));
            Assert.Equal(baselineViews + 1, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            // First MoveNext populates chunk 1 ([0, 501)) at the SAME serial S0 -> extends epoch 0 with 0 new ReadViews!
            Ok(Method(snap, "MoveNext"));
            Assert.Equal(501, Int32Value(Ok(Get(snap, "RecordCount"))));
            Assert.Equal(baselineViews + 1, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            // Another cursor updates rows in BOTH chunk 1 (ID <= 501) and unpopulated chunk 2 (ID > 501).
            Ok(Method(db, "Execute", "UPDATE BigPop SET V = V + 10000, Txt = 'AFTER' WHERE ID <= 650", DbFailOnError));

            // Advance into chunk 2 (row ordinal 550) -> populates [501, 700) at S1 -> registers 2nd ReadView.
            Ok(Method(snap, "Move", 549));
            Assert.Equal(700, Int32Value(Ok(Get(snap, "RecordCount"))));
            Assert.Equal(baselineViews + 2, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            // Chunk 2 row sees POST-UPDATE values.
            int id550 = Int32Value(Ok(Get(snap, "Collect", "ID")));
            int v550 = Int32Value(Ok(Get(snap, "Collect", "V")));
            string txt550 = TextValue(Ok(Get(snap, "Collect", "Txt")));
            Assert.Equal(id550 + 10000, v550);
            Assert.Equal("AFTER", txt550);

            // Chunk 1 row (MoveFirst -> row 0) STILL sees PRE-UPDATE values via COW ReadView epoch 0!
            Ok(Method(snap, "MoveFirst"));
            int id0 = Int32Value(Ok(Get(snap, "Collect", "ID")));
            Assert.Equal(id0, Int32Value(Ok(Get(snap, "Collect", "V"))));
            Assert.Equal($"R{id0}", TextValue(Ok(Get(snap, "Collect", "Txt"))));

            // GetRows(700) across BOTH epochs returns pre-update values for chunk 1 and post-update values for chunk 2.
            using (OwnedVariant grid = TakeArray(Ok(Method(snap, "GetRows", 700))))
            {
                nint psa = grid.Pointer->Pointer;
                Assert.Equal([(0, 4), (0, 700)], SafeArrays.Shape(psa));

                int gId0 = (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0))->Int64;
                int gV0 = (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 1, 0))->Int64;
                string gTxt0 = Marshal.PtrToStringBSTR(((NativeVariant*)SafeArrays.ElementPointer(psa, 2, 0))->Pointer);
                Assert.Equal(gId0, gV0);
                Assert.Equal($"R{gId0}", gTxt0);

                int gId550 = (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 550))->Int64;
                int gV550 = (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 1, 550))->Int64;
                string gTxt550 = Marshal.PtrToStringBSTR(((NativeVariant*)SafeArrays.ElementPointer(psa, 2, 550))->Pointer);
                Assert.Equal(gId550 + 10000, gV550);
                Assert.Equal("AFTER", gTxt550);
            }

            // Close releases all epoch ReadViews (both S0 and S1) -> zero leaks!
            Ok(Method(snap, "Close"));
            Assert.Equal(baselineViews, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            // Re-opening after Close sees post-update values and releases its ReadView cleanly on Close.
            SelectRecordsetObject snapFresh = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V, Txt, DecVal FROM BigPop", DbOpenSnapshot)));
            Assert.Equal(baselineViews + 1, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
            int freshId0 = Int32Value(Ok(Get(snapFresh, "Collect", "ID")));
            Assert.Equal(freshId0 + 10000, Int32Value(Ok(Get(snapFresh, "Collect", "V"))));
            Assert.Equal("AFTER", TextValue(Ok(Get(snapFresh, "Collect", "Txt"))));
            Ok(Method(snapFresh, "Close"));
            Assert.Equal(baselineViews, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Perf2_Lazy_unordered_snapshot_100k_MoveLast_MoveFirst_GetRows_succeeds_with_single_epoch_and_zero_leaks()
    {
        string dbPath = CreateFreshDatabase("w222-perf2-100k.accdb", DbVersion120);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE H100 (N LONG CONSTRAINT PK_H100 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 100; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H100 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute", "CREATE TABLE H10 (N LONG CONSTRAINT PK_H10 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 10; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H10 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute", "CREATE TABLE Big100k (ID LONG CONSTRAINT PK_Big100k PRIMARY KEY, V LONG, Tag TEXT(16))", DbFailOnError));
            Ok(Method(db, "Execute",
                "INSERT INTO Big100k (ID, V, Tag) " +
                "SELECT a.N * 1000 + b.N * 10 + c.N + 1, (a.N * 1000 + b.N * 10 + c.N + 1) * 2, 'T' & CStr(c.N) " +
                "FROM H100 AS a, H100 AS b, H10 AS c",
                DbFailOnError));

            int baselineViews = db.Session.Cache.CaptureRetentionAccounting().RegisteredViews;
            SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V, Tag FROM Big100k", DbOpenSnapshot)));
            Ok(Method(snap, "MoveLast"));
            Assert.Equal(100_000, Int32Value(Ok(Get(snap, "RecordCount"))));
            // Single epoch extended across all 100,000 rows without extra ReadViews or per-row materialization!
            Assert.Equal(baselineViews + 1, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            Ok(Method(snap, "MoveFirst"));
            using (OwnedVariant grid = TakeArray(Ok(Method(snap, "GetRows", 100_000))))
            {
                nint psa = grid.Pointer->Pointer;
                Assert.Equal([(0, 3), (0, 100_000)], SafeArrays.Shape(psa));
                int firstId = (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0))->Int64;
                int firstV = (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 1, 0))->Int64;
                Assert.Equal(firstId * 2, firstV);
                int lastId = (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 99_999))->Int64;
                int lastV = (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 1, 99_999))->Int64;
                Assert.Equal(lastId * 2, lastV);
            }
            Assert.True(BoolValue(Ok(Get(snap, "EOF"))));
            Ok(Method(snap, "Close"));
            Assert.Equal(baselineViews, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // 3. Perf-2 (Part 2B / r-q124): Exact 3035, 3021 (BOF/EOF/Empty),
    //    self-deleted row-0, mid-band shrunk, and unshrunk cliff on ACCDB & MDB
    // =========================================================================

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void RQ124_Exact_3035_ceiling_BOF_EOF_Empty_3021_midband_shrunk_and_deleted_row0(int dbVersion, string ext)
    {
        string dbPath = CreateFreshDatabase($"w222-rq124{ext}", dbVersion);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute",
                "CREATE TABLE T10 (C1 LONG CONSTRAINT PK_T10 PRIMARY KEY, C2 LONG, C3 LONG, C4 LONG, C5 LONG, C6 LONG, C7 LONG, C8 LONG, C9 LONG, C10 LONG)",
                DbFailOnError));
            for (int r = 1; r <= 3; r++)
            {
                Ok(Method(db, "Execute",
                    $"INSERT INTO T10 VALUES ({r}, {r * 2}, {r * 3}, {r * 4}, {r * 5}, {r * 6}, {r * 7}, {r * 8}, {r * 9}, {r * 10})",
                    DbFailOnError));
            }
            Ok(Method(db, "Execute",
                "CREATE TABLE TEmpty (C1 LONG CONSTRAINT PK_TEmpty PRIMARY KEY, C2 LONG, C3 LONG, C4 LONG, C5 LONG)",
                DbFailOnError));

            // 1. Exact x64 3035 threshold and shrunk middle-band counts (5001, 65537, 100000, 1000001) across 1..10 cols
            //    and SELECT cursors 2/4/8 with Options = 0 and 256.
            int[] colCounts = [1, 2, 3, 4, 5, 6, 8, 10];
            foreach (int cols in colCounts)
            {
                string colList = string.Join(", ", Enumerable.Range(1, cols).Select(i => $"C{i}"));
                string sql = $"SELECT {colList} FROM T10 ORDER BY C1";
                int nMax = (int)(uint.MaxValue / (cols * 24L));

                foreach ((int rsType, int opts) in new[] { (DbOpenDynaset, 0), (DbOpenSnapshot, 0), (DbOpenForwardOnly, 0), (DbOpenSnapshot, DbForwardOnlyOpt), (DbOpenDynaset, DbForwardOnlyOpt) })
                {
                    SelectRecordsetObject rs = opts == 0
                        ? Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, rsType)))
                        : Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, rsType, opts)));

                    // N_max + 1 and int.MaxValue fail DAO 3035 leaving cursor/EOF unchanged.
                    AssertDaoFailure(Method(rs, "GetRows", nMax + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                    Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
                    AssertDaoFailure(Method(rs, "GetRows", int.MaxValue), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                    Assert.False(BoolValue(Ok(Get(rs, "EOF"))));

                    // Middle-band counts return shrunk [0+cols, 0+3].
                    int midCount = cols switch { 1 => 1_000_001, 4 => 5001, 5 => 65_537, _ => 100_000 };
                    using (OwnedVariant midGrid = TakeArray(Ok(Method(rs, "GetRows", midCount))))
                    {
                        Assert.Equal([(0, cols), (0, 3)], SafeArrays.Shape(midGrid.Pointer->Pointer));
                    }
                    Assert.True(BoolValue(Ok(Get(rs, "EOF"))));

                    // At EOF: 3035 precedes 3021 at N_max + 1; <= N_max fails 3021.
                    AssertDaoFailure(Method(rs, "GetRows", nMax + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                    AssertDaoFailure(Method(rs, "GetRows", 10), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
                    Ok(Method(rs, "Close"));
                }
            }

            // 2. Table cursors (1, 2, 4, 8): exact 3035 threshold (10 cols -> N_max = 17_895_697), shrunk mid-band,
            //    and BOF/EOF/Empty 3021 (retiring NotModelled.GetRowsAtBof!).
            int nMax10 = (int)(uint.MaxValue / (10 * 24L));
            foreach (int tblType in new[] { DbOpenTable, DbOpenDynaset, DbOpenSnapshot, DbOpenForwardOnly })
            {
                RecordsetObject trs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "T10", tblType)));
                AssertDaoFailure(Method(trs, "GetRows", nMax10 + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                Assert.False(BoolValue(Ok(Get(trs, "EOF"))));

                // MovePrevious from row 0 puts scrollable table cursors at BOF -> 3035 at N_max+1, 3021 at <= N_max!
                if (tblType != DbOpenForwardOnly)
                {
                    Ok(Method(trs, "MovePrevious"));
                    Assert.True(BoolValue(Ok(Get(trs, "BOF"))));
                    AssertDaoFailure(Method(trs, "GetRows", nMax10 + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                    AssertDaoFailure(Method(trs, "GetRows", 10), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
                    Assert.True(BoolValue(Ok(Get(trs, "BOF"))));
                    Ok(Method(trs, "MoveFirst"));
                }

                using (OwnedVariant midTbl = TakeArray(Ok(Method(trs, "GetRows", 1_000_001))))
                {
                    Assert.Equal([(0, 10), (0, 3)], SafeArrays.Shape(midTbl.Pointer->Pointer));
                }
                Assert.True(BoolValue(Ok(Get(trs, "EOF"))));
                AssertDaoFailure(Method(trs, "GetRows", nMax10 + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                AssertDaoFailure(Method(trs, "GetRows", 10), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
                Ok(Method(trs, "Close"));

                // Empty table: 3035 precedes 3021 across all 4 table cursor types.
                int nMax5 = (int)(uint.MaxValue / (5 * 24L));
                RecordsetObject emptyTbl = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "TEmpty", tblType)));
                AssertDaoFailure(Method(emptyTbl, "GetRows", nMax5 + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                AssertDaoFailure(Method(emptyTbl, "GetRows", 10), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
                Ok(Method(emptyTbl, "Close"));
            }

            // 3. Self-deleted row 0 NEVER unshrinks up through N_max (SELECT dynaset & dbOpenTable), and fails 3035 at N_max + 1.
            SelectRecordsetObject delSel = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT C1, C2, C3, C4, C5 FROM T10 ORDER BY C1", DbOpenDynaset)));
            int nMaxSel5 = (int)(uint.MaxValue / (5 * 24L));
            Ok(Method(delSel, "Delete"));
            using (OwnedVariant delGrid = TakeArray(Ok(Method(delSel, "GetRows", nMaxSel5))))
            {
                Assert.Equal([(0, 0), (0, 5)], SafeArrays.Shape(delGrid.Pointer->Pointer));
            }
            AssertDaoFailure(Method(delSel, "GetRows", nMaxSel5 + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
            Ok(Method(delSel, "Close"));

            RecordsetObject delTbl = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "T10", DbOpenTable)));
            Ok(Method(delTbl, "Delete"));
            using (OwnedVariant delTblGrid = TakeArray(Ok(Method(delTbl, "GetRows", nMax10))))
            {
                Assert.Equal([(0, 0), (0, 10)], SafeArrays.Shape(delTblGrid.Pointer->Pointer));
            }
            AssertDaoFailure(Method(delTbl, "GetRows", nMax10 + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
            Ok(Method(delTbl, "Close"));

            // 4. Exact 1-row cliff formula verification across all 8 column counts (actualRows = 3 and actualRows = 5005).
            foreach (int cols in colCounts)
            {
                int cliff3 = (int)((0x8000_0000L + (cols * 24L) - 1) / (cols * 24L)) + 3;
                Assert.False(DaoGetRowsRules.ShouldReturnUnshrunk(cols, cliff3 - 1, 3));
                Assert.True(DaoGetRowsRules.ShouldReturnUnshrunk(cols, cliff3, 3));
                Assert.False(DaoGetRowsRules.ShouldReturnUnshrunk(cols, cliff3, 0));
            }
            // r-q124 actual-rows-gt-5000: 1 col with 5005 rows shifts cliff from 89_478_489 to 89_483_491.
            Assert.False(DaoGetRowsRules.ShouldReturnUnshrunk(1, 89_483_490, 5005));
            Assert.True(DaoGetRowsRules.ShouldReturnUnshrunk(1, 89_483_491, 5005));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // 4. Perf-4: Inline Decimal CallResult & Zero-LOH Chunked DaoGetRowsBuffer
    // =========================================================================

    [Fact]
    public void Perf4_Inline_Decimal_CallResult_and_Chunked_DaoGetRowsBuffer_multi_chunk_and_rollback()
    {
        string dbPath = CreateFreshDatabase("w222-perf4-dec-chunk.accdb", DbVersion120);
        ExecuteAdoDdl(dbPath, "CREATE TABLE DecT (ID LONG CONSTRAINT PK_DecT PRIMARY KEY, D DECIMAL(18, 4), S TEXT(32), N1 LONG, N2 DOUBLE)");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE H50 (N LONG CONSTRAINT PK_H50 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 50; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H50 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute",
                "INSERT INTO DecT (ID, D, S, N1, N2) " +
                "SELECT a.N * 20 + b.N + 1, (a.N * 20 + b.N + 1) + 0.1234, 'Row_' & CStr(a.N * 20 + b.N + 1), a.N, b.N * 1.5 " +
                "FROM H50 AS a, H50 AS b WHERE b.N < 20",
                DbFailOnError));

            // 1. Inline 16-byte VT_DECIMAL on BOTH table Recordset and SelectRecordset Field.Value (HasScalar=true, OwnsScalar=false, Value=null).
            RecordsetObject trs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "DecT", DbOpenTable)));
            CallResult tblDec = Ok(Get(Item(Recover<DispatchObject>(Ok(Get(trs, "Fields"))), "D"), "Value"));
            Assert.True(tblDec.HasScalar);
            Assert.False(tblDec.OwnsScalar);
            Assert.Null(tblDec.Value);
            Assert.Equal(VarType.Decimal, (VarType)tblDec.Scalar.Vt);
            NativeVariant tblDecVar = tblDec.Scalar;
            Assert.Equal(1.1234m, ToDecimal(OwnedVariant.ReadDecimal(in tblDecVar)));

            // Multi-chunk GetRows on table Recordset (1,000 rows × 5 cols = 5,000 cells > 2 * 2,048 ChunkCells).
            using (OwnedVariant tblGrid = TakeArray(Ok(Method(trs, "GetRows", 1000))))
            {
                nint psa = tblGrid.Pointer->Pointer;
                Assert.Equal([(0, 5), (0, 1000)], SafeArrays.Shape(psa));
                NativeVariant* d0 = (NativeVariant*)SafeArrays.ElementPointer(psa, 1, 0);
                NativeVariant* d999 = (NativeVariant*)SafeArrays.ElementPointer(psa, 1, 999);
                Assert.Equal(VarType.Decimal, (VarType)d0->Vt);
                Assert.Equal(1.1234m, ToDecimal(OwnedVariant.ReadDecimal(in *d0)));
                Assert.Equal(1000.1234m, ToDecimal(OwnedVariant.ReadDecimal(in *d999)));
                Assert.Equal("Row_1000", Marshal.PtrToStringBSTR(((NativeVariant*)SafeArrays.ElementPointer(psa, 2, 999))->Pointer));
            }
            Ok(Method(trs, "Close"));

            SelectRecordsetObject srs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, D, S, N1, N2 FROM DecT ORDER BY ID", DbOpenSnapshot)));
            CallResult selDec = Ok(Get(Item(Recover<DispatchObject>(Ok(Get(srs, "Fields"))), "D"), "Value"));
            Assert.True(selDec.HasScalar);
            Assert.False(selDec.OwnsScalar);
            Assert.Null(selDec.Value);
            Assert.Equal(VarType.Decimal, (VarType)selDec.Scalar.Vt);
            NativeVariant selDecVar = selDec.Scalar;
            Assert.Equal(1.1234m, ToDecimal(OwnedVariant.ReadDecimal(in selDecVar)));

            using (OwnedVariant selGrid = TakeArray(Ok(Method(srs, "GetRows", 1000))))
            {
                nint psa = selGrid.Pointer->Pointer;
                Assert.Equal([(0, 5), (0, 1000)], SafeArrays.Shape(psa));
                NativeVariant* d999 = (NativeVariant*)SafeArrays.ElementPointer(psa, 1, 999);
                Assert.Equal(1000.1234m, ToDecimal(OwnedVariant.ReadDecimal(in *d999)));
                Assert.Equal("Row_1000", Marshal.PtrToStringBSTR(((NativeVariant*)SafeArrays.ElementPointer(psa, 2, 999))->Pointer));
            }
            Ok(Method(srs, "Close"));

            // 2. Direct multi-chunk DaoGetRowsBuffer verification (> 3 * ChunkCells = 6,500 cells) including
            //    cross-chunk RollbackTo and Dispose cleanup of owned BSTRs.
            const int cols = 2;
            const int totalRows = 3_250; // 6,500 cells across 4 SOH chunks (each 2,048 × 24 = 49,152 B < 85 KB LOH)
            using (var buf = new DaoGetRowsBuffer())
            {
                for (int r = 0; r < totalRows; r++)
                {
                    int rowStart = buf.Count;
                    buf.Add(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = r });
                    string s = $"S{r}";
                    buf.Add(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromUnits(s.Length, s, static (d, t) => t.AsSpan().CopyTo(d)) });
                    // Exercise cross-chunk rollback right after chunk boundary (row 1024 -> cells 2048..2049).
                    if (r == 1024)
                    {
                        buf.Add(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromUnits(4, "ROLL", static (d, t) => t.AsSpan().CopyTo(d)) });
                        buf.RollbackTo(rowStart + 2);
                    }
                }
                Assert.Equal(totalRows * cols, buf.Count);
                CallResult res = buf.CompleteAndTransfer(cols, totalRows, totalRows);
                Assert.Equal(0, buf.Count);
                using OwnedVariant arr = TakeArray(Ok(res));
                nint psa = arr.Pointer->Pointer;
                Assert.Equal([(0, cols), (0, totalRows)], SafeArrays.Shape(psa));
                Assert.Equal(0, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0))->Int64);
                Assert.Equal("S0", Marshal.PtrToStringBSTR(((NativeVariant*)SafeArrays.ElementPointer(psa, 1, 0))->Pointer));
                Assert.Equal(1024, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, 1024))->Int64);
                Assert.Equal("S1024", Marshal.PtrToStringBSTR(((NativeVariant*)SafeArrays.ElementPointer(psa, 1, 1024))->Pointer));
                Assert.Equal(totalRows - 1, (int)((NativeVariant*)SafeArrays.ElementPointer(psa, 0, totalRows - 1))->Int64);
                Assert.Equal($"S{totalRows - 1}", Marshal.PtrToStringBSTR(((NativeVariant*)SafeArrays.ElementPointer(psa, 1, totalRows - 1))->Pointer));
            }

            // Dispose without CompleteAndTransfer frees all multi-chunk BSTRs cleanly.
            using (var aborted = new DaoGetRowsBuffer())
            {
                for (int i = 0; i < 4_500; i++)
                {
                    aborted.Add(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromUnits(3, "ABC", static (d, t) => t.AsSpan().CopyTo(d)) });
                }
                aborted.RollbackTo(2_048);
                Assert.Equal(2_048, aborted.Count);
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    private void ExecuteAdoDdl(string dbPath, string ddl)
    {
        var cn = OpenAceConnection(dbPath);
        try
        {
            Ok(Method(cn, "Execute", ddl));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    private string CreateFreshDatabase(string fileName, int dbVersion)
    {
        string dir = CreateTempDir("w222-dao-");
        string path = Path.Combine(dir, fileName);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject created = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, dbVersion)));
        Ok(Method(created, "Close"));
        return path;
    }

    private static void AssertDaoFailure(CallResult result, int expectedNumber, string expectedSource, string expectedDescription, bool publishesErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Failure f = result.Failure!;
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(publishesErrorInfo, f.PublishesErrorInfo);
    }

    private static decimal ToDecimal(DecimalValue d) =>
        new((int)d.Low64, (int)(d.Low64 >> 32), (int)d.High32, d.Negative, d.Scale);

    private static OwnedVariant TakeArray(CallResult result)
    {
        Assert.Null(result.Failure);
        Assert.NotNull(result.Value);
        return result.Value!;
    }
}
