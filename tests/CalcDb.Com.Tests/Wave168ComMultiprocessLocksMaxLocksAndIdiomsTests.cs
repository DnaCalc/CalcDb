using System.Diagnostics;
using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values;
using System.Threading;

namespace CalcDb.Com.Tests;

/// <summary>
/// End-to-end managed COM tests for Wave 168:
/// <list type="bullet">
/// <item>Multi-process / cross-handle <c>.laccdb</c>/<c>.ldb</c> live page &amp; table locks (<c>W-11</c>/<c>W-12</c>,
/// <c>evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb</c> <c>95ab69ba01.a1</c>,
/// <c>evidence/w-10-readers-only/lock-ranges-shared-readonly</c> <c>34110f93a8.a1</c>).</item>
/// <item><c>DBEngine.SetOption(dbMaxLocksPerFile=62, ...)</c> bulk <c>UPDATE</c> (<c>3035</c>) and transactional
/// <c>Recordset.Edit</c> (<c>3052</c>/<c>3020</c>) enforcement
/// (<c>evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb</c> <c>53113f13f1.a1</c> calls 23–133).</item>
/// <item><c>CopyFromRecordset</c> DAO/ADO shapes and real-world VBA DAO/ADO idioms on ACCDB &amp; Jet 4 MDB
/// (<c>53113f13f1.a1</c> calls 135–393 and <c>evidence/r-q94-ready-gate/realworld-vba-dao-ado-idioms-accdb-mdb</c>
/// <c>19c4f19c1c.a1</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave168ComMultiprocessLocksMaxLocksAndIdiomsTests : ComManagedTestBase
{
    private const string LockMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";
    private const string LockMainMdbSha = "ea5a85d97d5e9b2690100863d6786ac1e43dbc91af7431dd8825b94f621ea490";
    private const string NavAccdbSha = "49288e9c099e3b28218a88a1c5a28a0053476f2e6d078898dd091510bc93be7d";

    // =========================================================================
    // 1. Multi-process / cross-handle .laccdb/.ldb live page & table locks
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R_q96_multiprocess_laccdb_conflicts_and_retries_match_95ab69ba01(bool isAccdb)
    {
        // evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb (95ab69ba01.a1):
        // Two independent unpooled engines (distinct HostBindings & OS .laccdb/.ldb handles) on ACCDB & Jet 4 MDB.
        string ext = isAccdb ? ".accdb" : ".mdb";
        string path = CopyFixture(isAccdb ? LockMainAccdbSha : LockMainMdbSha, ext);
        string lockPath = LockFile.PathFor(path, isJet4: !isAccdb);
        int aValue = isAccdb ? 9101 : 9201;
        int bRetryValue = isAccdb ? 111 : 222;
        string afterExclTable = isAccdb ? "AfterExclA" : "AfterExclM";

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));

        // Participant A: shared RW open + pessimistic dynaset on T WHERE ID = 1 + uncommitted Edit()
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);
        DispatchObject rA = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", DbOpenDynaset, 0, 2)));
        Assert.True(BoolValue(Ok(Get(rA, "LockEdits"))));
        DispatchObject rAf = Recover<DispatchObject>(Ok(Get(rA, "Fields")));
        DispatchObject rAN = Item(rAf, "N");
        Ok(Method(rA, "Edit"));
        Ok(Put(rAN, "Value", aValue));
        Assert.True(File.Exists(lockPath));
        Assert.Equal(64L, new FileInfo(lockPath).Length);

        // Participant B: Exclusive open fails 3704 (ACCDB) / 3045 (MDB)
        Failure exclFail = Fail(Method(engB, "OpenDatabase", path, true, false));
        Assert.Equal(FailureKind.Dao, exclFail.Kind);
        Assert.Equal("DAO.Workspace", exclFail.Source);
        Assert.False(exclFail.PublishesErrorInfo);
        if (isAccdb)
        {
            Assert.Equal(3704, exclFail.Number);
            Assert.Equal(DaoErrors.AlreadyOpenedByUser("admin", Environment.MachineName), exclFail.Description);
        }
        else
        {
            Assert.Equal(3045, exclFail.Number);
            Assert.Equal(DaoErrors.FileAlreadyInUse(path), exclFail.Description);
        }

        // Participant B: Shared RW open succeeds; .laccdb/.ldb grows 64 -> 128 B
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        Assert.Equal(128L, new FileInfo(lockPath).Length);

        // Snapshot SELECT sees committed pre-edit rows
        DispatchObject bs1 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N, V FROM T WHERE ID IN (1, 64) ORDER BY ID", DbOpenSnapshot)));
        object?[,] preRows = ReadGetRows(Ok(Method(bs1, "GetRows", 4)));
        Assert.Equal(2, preRows.GetLength(1));
        Assert.Equal(1, preRows[0, 0]);
        Assert.Equal(10, preRows[1, 0]);
        Assert.Equal(0, preRows[2, 0]);
        Assert.Equal(64, preRows[0, 1]);
        Assert.Equal(640, preRows[1, 1]);
        Assert.Equal(0, preRows[2, 1]);
        Ok(Method(bs1, "Close"));

        // Pessimistic Edit on locked row ID = 1 -> DAO 3260 from DAO.Recordset (no IErrorInfo)
        DispatchObject br1 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", DbOpenDynaset, 0, 2)));
        Failure edit3260 = Fail(Method(br1, "Edit"));
        AssertDaoFailureExact(edit3260, 3260, "DAO.Recordset",
            $"Could not update; currently locked by user 'admin' on machine '{Environment.MachineName}'.",
            "jeterr40.chm", 5003260, publishesErrorInfo: false);
        AssertEngineTopError(engB, 3260, "DAO.Recordset");
        Ok(Method(br1, "Close"));

        // Execute UPDATE on locked row ID = 1 -> DAO 3260 from DAO.Database (no IErrorInfo, RecordsAffected = 0)
        Failure upd3260 = Fail(Method(dbB, "Execute", "UPDATE T SET V = 55 WHERE ID = 1", 128));
        AssertDaoFailureExact(upd3260, 3260, "DAO.Database",
            $"Could not update; currently locked by user 'admin' on machine '{Environment.MachineName}'.",
            "jeterr40.chm", 5003260, publishesErrorInfo: false);
        Assert.Equal(0, Int32Value(Ok(Get(dbB, "RecordsAffected"))));
        AssertEngineTopError(engB, 3260, "DAO.Database");

        // On ACCDB, non-dbFailOnError Database.Execute("UPDATE ...") targeting only externally locked pages skips them
        // cleanly with RecordsAffected = 0 without clobbering DBEngine.Errors
        // (evidence/r-lock-3-4-txn/txn-stmt-blocked-in-txn 3f3c4fb253.a1 call b:12,
        // evidence/r-lock-3-4-txn/txn-stmt-blocked-no-scope 11dfd6e300.a1 call b:11); mixed unlocked + locked pages
        // and unrecorded Jet 4 MDB retain NotModelled.ExternalUpdateSkipLockedPages.
        if (isAccdb)
        {
            Ok(Method(dbB, "Execute", "UPDATE T SET V = 55 WHERE ID = 1", 0));
            Assert.Equal(0, Int32Value(Ok(Get(dbB, "RecordsAffected"))));
            AssertEngineTopError(engB, 3260, "DAO.Database");

            Failure updNoFailMixed = Fail(Method(dbB, "Execute", "UPDATE T SET V = 55 WHERE ID IN (1, 64)", 0));
            Assert.Equal(FailureKind.NotModelled, updNoFailMixed.Kind);
            Assert.StartsWith("NotModelled.ExternalUpdateSkipLockedPages:", updNoFailMixed.Description);
        }
        else
        {
            Failure updNoFailMdb = Fail(Method(dbB, "Execute", "UPDATE T SET V = 55 WHERE ID = 1", 0));
            Assert.Equal(FailureKind.NotModelled, updNoFailMdb.Kind);
            Assert.StartsWith("NotModelled.ExternalUpdateSkipLockedPages:", updNoFailMdb.Description);
        }

        // Pessimistic Edit/Update on ID = 64 (different page) succeeds!
        DispatchObject br64 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM T WHERE ID = 64", DbOpenDynaset, 0, 2)));
        DispatchObject br64f = Recover<DispatchObject>(Ok(Get(br64, "Fields")));
        DispatchObject br64v = Item(br64f, "V");
        Ok(Method(br64, "Edit"));
        Ok(Put(br64v, "Value", 640));
        Ok(Method(br64, "Update"));
        Ok(Method(br64, "Close"));

        // ALTER TABLE T while Session A holds T open -> DAO 3262 from DAO.Database (no IErrorInfo)
        Failure ddl3262 = Fail(Method(dbB, "Execute", "ALTER TABLE T ADD COLUMN ExtraB LONG", 128));
        AssertDaoFailureExact(ddl3262, 3262, "DAO.Database",
            $"Could not lock table 'T'; currently in use by user 'admin' on machine '{Environment.MachineName}'.",
            "jeterr40.chm", 5003262, publishesErrorInfo: false);
        AssertEngineTopError(engB, 3262, "DAO.Database");

        // ALTER TABLE U while Session B itself holds U open -> DAO 3211 from DAO.Database (no IErrorInfo)
        DispatchObject bru = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "U", DbOpenTable)));
        Failure ddl3211 = Fail(Method(dbB, "Execute", "ALTER TABLE U ADD COLUMN ExtraU LONG", 128));
        AssertDaoFailureExact(ddl3211, 3211, "DAO.Database",
            "The database engine could not lock table 'U' because it is already in use by another person or process.",
            "jeterr40.chm", 5003211, publishesErrorInfo: false);
        AssertEngineTopError(engB, 3211, "DAO.Database");
        Ok(Method(bru, "Close"));

        // CREATE TABLE NewByB succeeds while Session A holds T
        Ok(Method(dbB, "Execute", "CREATE TABLE NewByB (Id LONG CONSTRAINT PK_NewByB PRIMARY KEY)", 128));

        // Participant A commits Update() and closes ra
        Ok(Method(rA, "Update"));
        Ok(Method(rA, "Close"));

        // Participant B retries Edit/Update on ID = 1 and ALTER TABLE T -> both succeed and observe A's update!
        DispatchObject br1r = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", DbOpenDynaset, 0, 2)));
        DispatchObject br1rf = Recover<DispatchObject>(Ok(Get(br1r, "Fields")));
        DispatchObject br1rv = Item(br1rf, "V");
        Ok(Method(br1r, "Edit"));
        Ok(Put(br1rv, "Value", bRetryValue));
        Ok(Method(br1r, "Update"));
        Ok(Method(br1r, "Close"));

        Ok(Method(dbB, "Execute", "ALTER TABLE T ADD COLUMN ExtraB LONG", 128));

        DispatchObject bs2 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N, V, ExtraB FROM T WHERE ID IN (1, 64) ORDER BY ID", DbOpenSnapshot)));
        object?[,] postRows = ReadGetRows(Ok(Method(bs2, "GetRows", 4)));
        Assert.Equal(2, postRows.GetLength(1));
        Assert.Equal(1, postRows[0, 0]);
        Assert.Equal(aValue, postRows[1, 0]);
        Assert.Equal(bRetryValue, postRows[2, 0]);
        Assert.Equal(DBNull.Value, postRows[3, 0]);
        Assert.Equal(64, postRows[0, 1]);
        Assert.Equal(640, postRows[1, 1]);
        Assert.Equal(640, postRows[2, 1]);
        Assert.Equal(DBNull.Value, postRows[3, 1]);
        Ok(Method(bs2, "Close"));
        Ok(Method(dbB, "Close"));

        // Participant A closes its database -> lock file deleted & zero tracker leaks; B opens exclusive and creates AfterExclA/M
        Ok(Method(dbA, "Close"));
        Assert.False(File.Exists(lockPath));
        Assert.Equal(0, ComDatabaseSession.ActiveSameThreadLockCountForTest(path));

        DatabaseObject dbExcl = OpenDaoPath(path, exclusive: true, readOnly: false, engine: engB);
        Ok(Method(dbExcl, "Execute", $"CREATE TABLE {afterExclTable} (Id LONG)", 128));
        Ok(Method(dbExcl, "Close"));
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void W10_open_table_recordset_holds_exact_recorded_laccdb_ranges_34110f93a8()
    {
        // evidence/w-10-readers-only/lock-ranges-shared-readonly (34110f93a8.a1 event 15):
        // Shared RO OpenDatabase holds 0x10000001+1; OpenRecordset("T", 1) adds 0x40005401+1 and 0x50005401+1;
        // Recordset.Close releases 0x40005401+1 and 0x50005401+1; Database.Close deletes .laccdb.
        string path = CopyFixture(NavAccdbSha, ".accdb");
        string lockPath = LockFile.PathFor(path, isJet4: false);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        Assert.True(File.Exists(lockPath));

        using (WindowsFile probe = WindowsFile.Open(lockPath, Admission.SharedReadOnly).File!)
        {
            AssertLockDenied(probe, 0x1000_0001UL);
            AssertLockFree(probe, 0x4000_5401UL);
            AssertLockFree(probe, 0x5000_5401UL);
        }

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenTable)));
        Ok(Method(rs, "MoveLast"));

        using (WindowsFile probe = WindowsFile.Open(lockPath, Admission.SharedReadOnly).File!)
        {
            AssertLockDenied(probe, 0x1000_0001UL);
            AssertLockDenied(probe, 0x4000_5401UL);
            AssertLockDenied(probe, 0x5000_5401UL);
        }

        Ok(Method(rs, "Close"));

        using (WindowsFile probe = WindowsFile.Open(lockPath, Admission.SharedReadOnly).File!)
        {
            AssertLockDenied(probe, 0x1000_0001UL);
            AssertLockFree(probe, 0x4000_5401UL);
            AssertLockFree(probe, 0x5000_5401UL);
        }

        Ok(Method(db, "Close"));
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void W12_cross_process_os_lockfile_contention_raises_3260_and_3262_then_succeeds_after_release()
    {
        // Real OS multi-process LockFileEx test: child pwsh process holds slot 1 ("CHILD-HOST"/"admin"),
        // T's table-open lock (0x4000_0000 + (tableDefPage<<9) + 1), and ID=1's data page lock (0x2000_0000 + dataPage).
        string path = CopyFixture(LockMainAccdbSha, ".accdb");
        string lockPath = LockFile.PathFor(path, isJet4: false);

        (ulong tableDefPage, ulong row1Page) = ProbeTableDefAndFirstRowPage(path);
        Assert.False(File.Exists(lockPath));

        File.WriteAllBytes(lockPath, LockFile.Record("CHILD-HOST", "admin"));
        long slot1Off = (long)(LockFile.SlotLockBase + 1UL);
        long tableOff = (long)LockFile.TableReadLockOffset(tableDefPage, 1);
        long pageOff = (long)LockFile.PageLockOffset(row1Page);

        string psScript = string.Join("; ",
            $"$fs = [System.IO.File]::Open('{lockPath.Replace("'", "''")}', [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)",
            $"$fs.Lock({slot1Off}L, 1L)",
            $"$fs.Lock({tableOff}L, 1L)",
            $"$fs.Lock({pageOff}L, 1L)",
            "[Console]::Out.WriteLine('LOCKED')",
            "[Console]::Out.Flush()",
            "$null = [Console]::In.ReadLine()",
            $"$fs.Unlock({pageOff}L, 1L)",
            $"$fs.Unlock({tableOff}L, 1L)",
            $"$fs.Unlock({slot1Off}L, 1L)",
            "$fs.Dispose()");

        var psi = new ProcessStartInfo("pwsh", $"-NoProfile -NonInteractive -Command \"{psScript}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using Process child = Process.Start(psi)!;
        try
        {
            string? ready = null;
            using var readyDone = new ManualResetEventSlim(false);
            var readerThread = new Thread(() =>
            {
                ready = child.StandardOutput.ReadLine();
                readyDone.Set();
            })
            {
                IsBackground = true,
            };
            readerThread.Start();
            Assert.True(readyDone.Wait(TimeSpan.FromSeconds(15)), "Child pwsh lock holder timed out starting.");
            Assert.Equal("LOCKED", ready);

            DatabaseObject dbB = OpenCrossProcessSessionAndAssertConflicts(path, lockPath);

            // Release child process locks and verify retry succeeds cleanly
            child.StandardInput.WriteLine("RELEASE");
            child.StandardInput.Flush();
            Assert.True(child.WaitForExit(10_000), "Child pwsh lock holder did not exit cleanly.");

            AssertCrossProcessRetriesSucceedAfterRelease(dbB, lockPath);
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    // =========================================================================
    // 2. DBEngine.SetOption(dbMaxLocksPerFile=62, ...) enforcement
    // =========================================================================

    [Fact]
    public void R_q94_maxlocksperfile_setoption62_bulk_update_3035_and_txn_edit_3052_match_53113f13f1()
    {
        // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 4–134)
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DispatchObject workspaces = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        DispatchObject ws = Item(workspaces, 0);

        DatabaseObject dml0 = CreateDaoDatabase(path, DbVersion120, DbLangGeneral, eng);
        Ok(Method(dml0, "Execute", "CREATE TABLE ML (Id LONG CONSTRAINT PK_ML PRIMARY KEY, V LONG)", 128));
        Ok(Method(dml0, "Execute", "CREATE TABLE MLW (Id LONG CONSTRAINT PK_MLW PRIMARY KEY, V LONG, P1 TEXT(255), P2 TEXT(255))", 128));
        string padX = new('x', 200);
        string padY = new('y', 200);
        // Insert ML and MLW in ACE 16's 3-way Seed cross-join evaluation order (c=0..9, b=0..9, a=0..2)
        // matching 53113f13f1.a1 calls 18, 20 so PK_MLW scan hits 17 pages at 22 rows (N=20) and 47 pages at 62 rows (N=50).
        Ok(Method(ws, "BeginTrans"));
        for (int c = 0; c < 10; c++)
        {
            for (int b = 0; b < 10; b++)
            {
                for (int a = 0; a < 3; a++)
                {
                    int id = (a * 100) + (b * 10) + c + 1;
                    Ok(Method(dml0, "Execute", $"INSERT INTO ML (Id, V) VALUES ({id}, 0)", 128));
                    Ok(Method(dml0, "Execute", $"INSERT INTO MLW (Id, V, P1, P2) VALUES ({id}, 0, '{padX}', '{padY}')", 128));
                }
            }
        }
        Ok(Method(ws, "CommitTrans"));
        Ok(Method(dml0, "Close"));

        DatabaseObject dml = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));

        // SetOption(62, 20): narrow ML (300 rows, ~3 pages) succeeds; wide MLW (300 rows, ~75 pages) fails 3035.
        Ok(Method(eng, "SetOption", 62, 20));
        Ok(Method(dml, "Execute", "UPDATE ML SET V = V + 1", 128));
        Assert.Equal(300, Int32Value(Ok(Get(dml, "RecordsAffected"))));

        Failure mlw20 = Fail(Method(dml, "Execute", "UPDATE MLW SET V = V + 1", 128));
        AssertDaoFailureExact(mlw20, 3035, "DAO.Database", "System resource exceeded.", null, -1, publishesErrorInfo: false);
        Assert.Equal(0, Int32Value(Ok(Get(dml, "RecordsAffected"))));
        AssertEngineTopError(eng, 3035, "DAO.Database");

        // Call 44: depth-0 partial autocommit commits rows on the first 17 locked data pages (3 + 17 = 20) -> MIN=0, MAX=1, SUM=22.
        DispatchObject rm2 = Recover<DispatchObject>(Ok(Method(dml, "OpenRecordset", "SELECT COUNT(*), MIN(V), MAX(V), SUM(V) FROM MLW", DbOpenSnapshot)));
        object?[,] mlwAfter20 = ReadGetRows(Ok(Method(rm2, "GetRows", 2)));
        Assert.Equal(300, mlwAfter20[0, 0]);
        Assert.Equal(0, mlwAfter20[1, 0]);
        Assert.Equal(1, mlwAfter20[2, 0]);
        Assert.Equal(22.0, Convert.ToDouble(mlwAfter20[3, 0]));
        Ok(Method(rm2, "Close"));

        // SetOption(62, 50): wide MLW still exceeds 50 locked pages -> 3035 after partial autocommit (call 58: MIN=0, MAX=2, SUM=84).
        Ok(Method(eng, "SetOption", 62, 50));
        Failure mlw50 = Fail(Method(dml, "Execute", "UPDATE MLW SET V = V + 1", 128));
        AssertDaoFailureExact(mlw50, 3035, "DAO.Database", "System resource exceeded.", null, -1, publishesErrorInfo: false);
        Assert.Equal(0, Int32Value(Ok(Get(dml, "RecordsAffected"))));
        AssertEngineTopError(eng, 3035, "DAO.Database");

        DispatchObject rm3 = Recover<DispatchObject>(Ok(Method(dml, "OpenRecordset", "SELECT COUNT(*), MIN(V), MAX(V), SUM(V) FROM MLW", DbOpenSnapshot)));
        object?[,] mlwAfter50 = ReadGetRows(Ok(Method(rm3, "GetRows", 2)));
        Assert.Equal(300, mlwAfter50[0, 0]);
        Assert.Equal(0, mlwAfter50[1, 0]);
        Assert.Equal(2, mlwAfter50[2, 0]);
        Assert.Equal(84.0, Convert.ToDouble(mlwAfter50[3, 0]));
        Ok(Method(rm3, "Close"));

        // Inside BeginTrans at MaxLocksPerFile=20: ML succeeds, MLW fails 3035 with per-statement rollback, Rollback preserves ML=300 & MLW=84 (calls 76, 80).
        Ok(Method(eng, "SetOption", 62, 20));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(dml, "Execute", "UPDATE ML SET V = V + 10", 128));
        Assert.Equal(300, Int32Value(Ok(Get(dml, "RecordsAffected"))));
        Failure mlwTxn = Fail(Method(dml, "Execute", "UPDATE MLW SET V = V + 10", 128));
        AssertDaoFailureExact(mlwTxn, 3035, "DAO.Database", "System resource exceeded.", null, -1, publishesErrorInfo: false);
        Assert.Equal(0, Int32Value(Ok(Get(dml, "RecordsAffected"))));
        Ok(Method(ws, "Rollback"));

        DispatchObject rm4 = Recover<DispatchObject>(Ok(Method(dml, "OpenRecordset", "SELECT MIN(V), MAX(V), SUM(V) FROM ML", DbOpenSnapshot)));
        object?[,] mlAfterRb = ReadGetRows(Ok(Method(rm4, "GetRows", 2)));
        Assert.Equal(1, mlAfterRb[0, 0]);
        Assert.Equal(1, mlAfterRb[1, 0]);
        Assert.Equal(300.0, Convert.ToDouble(mlAfterRb[2, 0]));
        Ok(Method(rm4, "Close"));

        DispatchObject rm5 = Recover<DispatchObject>(Ok(Method(dml, "OpenRecordset", "SELECT MIN(V), MAX(V), SUM(V) FROM MLW", DbOpenSnapshot)));
        object?[,] mlwAfterRb = ReadGetRows(Ok(Method(rm5, "GetRows", 2)));
        Assert.Equal(0, mlwAfterRb[0, 0]);
        Assert.Equal(2, mlwAfterRb[1, 0]);
        Assert.Equal(84.0, Convert.ToDouble(mlwAfterRb[2, 0]));
        Ok(Method(rm5, "Close"));

        // Calls 83–120: SetOption(62, 5) + BeginTrans + Recordset.Edit loop hits 3052 on 3rd row, leaving EditMode=0 (3020 on put/Update).
        Ok(Method(eng, "SetOption", 62, 5));
        Ok(Method(ws, "BeginTrans"));
        DispatchObject rmlw = Recover<DispatchObject>(Ok(Method(dml, "OpenRecordset", "SELECT Id, V FROM MLW ORDER BY Id", DbOpenDynaset)));
        DispatchObject rmlwf = Recover<DispatchObject>(Ok(Get(rmlw, "Fields")));
        DispatchObject rmlwv = Item(rmlwf, "V");

        for (int iter = 0; iter < 4; iter++)
        {
            Assert.False(BoolValue(Ok(Get(rmlw, "EOF"))));
            if (iter < 2)
            {
                Ok(Method(rmlw, "Edit"));
                Ok(Put(rmlwv, "Value", 77));
                Ok(Method(rmlw, "Update"));
            }
            else
            {
                Failure edit3052 = Fail(Method(rmlw, "Edit"));
                AssertDaoFailureExact(edit3052, 3052, "DAO.Recordset",
                    "File sharing lock count exceeded. Increase MaxLocksPerFile registry entry.",
                    "jeterr40.chm", 5003052, publishesErrorInfo: false);
                Assert.Equal((short)0, Int16Value(Ok(Get(rmlw, "EditMode"))));

                Failure put3020 = Fail(Put(rmlwv, "Value", 77));
                AssertDaoFailureExact(put3020, 3020, "DAO.Field",
                    "Update or CancelUpdate without AddNew or Edit.",
                    "jeterr40.chm", 5003020, publishesErrorInfo: true);

                Failure upd3020 = Fail(Method(rmlw, "Update"));
                AssertDaoFailureExact(upd3020, 3020, "DAO.Recordset",
                    "Update or CancelUpdate without AddNew or Edit.",
                    "jeterr40.chm", 5003020, publishesErrorInfo: false);
            }
            Ok(Method(rmlw, "MoveNext"));
        }
        AssertEngineTopError(eng, 3020, "DAO.Recordset");
        Ok(Method(rmlw, "Close"));
        Ok(Method(ws, "Rollback"));

        // Calls 121–133: Raising SetOption(62, 10000) allows bulk UPDATE MLW to succeed with RecordsAffected = 300,
        // bringing MLW to MIN=1, MAX=3, SUM=384 (84 from depth-0 partial autocommits + 300; 53113f13f1.a1 call 129).
        Ok(Method(eng, "SetOption", 62, 10000));
        Ok(Method(dml, "Execute", "UPDATE ML SET V = V + 1", 128));
        Assert.Equal(300, Int32Value(Ok(Get(dml, "RecordsAffected"))));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(dml, "Execute", "UPDATE MLW SET V = V + 1", 128));
        Assert.Equal(300, Int32Value(Ok(Get(dml, "RecordsAffected"))));
        Ok(Method(ws, "CommitTrans"));

        DispatchObject rm6 = Recover<DispatchObject>(Ok(Method(dml, "OpenRecordset", "SELECT MIN(V), MAX(V), SUM(V) FROM MLW", DbOpenSnapshot)));
        object?[,] mlwFinal = ReadGetRows(Ok(Method(rm6, "GetRows", 2)));
        Assert.Equal(1, mlwFinal[0, 0]);
        Assert.Equal(3, mlwFinal[1, 0]);
        Assert.Equal(384.0, Convert.ToDouble(mlwFinal[2, 0]));
        Ok(Method(rm6, "Close"));

        // Nested Rollback releases inner lock counts cleanly and re-Edit on same row near limit does not double-charge (Finding 7)
        Ok(Method(eng, "SetOption", 62, 5));
        DispatchObject rn = Recover<DispatchObject>(Ok(Method(dml, "OpenRecordset", "MLW", DbOpenTable)));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rn, "Edit"));
        Ok(Method(rn, "Edit")); // re-editing same row does not double-charge
        Ok(Method(rn, "Update"));
        Ok(Method(rn, "MoveNext"));
        Ok(Method(rn, "Edit"));
        Ok(Method(rn, "Update"));
        Ok(Method(ws, "Rollback")); // inner rollback frees inner 4 locks
        Ok(Method(rn, "MoveFirst"));
        Ok(Method(rn, "Edit"));
        Ok(Method(rn, "Update")); // succeeds because inner lock count was released
        Ok(Method(rn, "Close"));
        Ok(Method(ws, "Rollback"));

        Ok(Method(eng, "SetOption", 62, 9500));
        Ok(Method(dml, "Close"));
    }

    // =========================================================================
    // 3A. CopyFromRecordset DAO & ADO shapes (53113f13f1.a1 calls 135–393)
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R_q94_copyfromrecordset_dao_and_ado_shapes_match_53113f13f1(bool isAccdb)
    {
        // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 135–393)
        string path = TempPath(isAccdb ? ".accdb" : ".mdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db0 = CreateDaoDatabase(path, isAccdb ? DbVersion120 : DbVersion40, DbLangGeneral, eng);
        Ok(Method(db0, "Execute", "CREATE TABLE TCopy (Id LONG CONSTRAINT PK_TCopy PRIMARY KEY, N LONG, D DOUBLE, C CURRENCY, Dt DATETIME, B YESNO, T TEXT(40), M LONGTEXT)", 128));
        Ok(Method(db0, "Execute", "CREATE TABLE TEmpty (Id LONG CONSTRAINT PK_TEmpty PRIMARY KEY, T TEXT(20))", 128));
        Ok(Method(db0, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute", "ALTER TABLE TCopy ADD COLUMN DecV DECIMAL(10, 2)", Missing(), 128));
        Ok(Method(cn, "Execute", "INSERT INTO TCopy (Id, N, D, C, Dt, B, T, M, DecV) VALUES (1, 100, 12.5, 99.95, #2026-06-15 14:30:00#, True, 'hello', 'memo one', 123.45)", Missing(), 128));
        Ok(Method(cn, "Execute", "INSERT INTO TCopy (Id, N, D, C, Dt, B, T, M, DecV) VALUES (2, NULL, NULL, NULL, NULL, False, NULL, NULL, NULL)", Missing(), 128));
        Ok(Method(cn, "Execute", "INSERT INTO TCopy (Id, N, D, C, Dt, B, T, M, DecV) VALUES (3, -42, -0.25, -1.50, #1999-12-31#, False, '', '', -0.05)", Missing(), 128));
        if (isAccdb)
        {
            Ok(Method(cn, "Execute", "INSERT INTO TCopy (Id, N, D, C, Dt, B, T, M, DecV) VALUES (4, 999, 0, 0, #2000-01-01#, True, 'end', String(300, 'm'), 0.00)", Missing(), 128));
        }
        Ok(Method(cn, "Close"));

        int expectedRows = isAccdb ? 4 : 3;

        // DAO snapshot: field metadata, Bookmark, chunked GetRows, Bookmark restore, Collect, empty GetRows 3021
        DatabaseObject db1 = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        DispatchObject drs = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT Id, N, D, C, Dt, B, T, M, DecV FROM TCopy ORDER BY Id", DbOpenSnapshot)));
        DispatchObject drsf = Recover<DispatchObject>(Ok(Get(drs, "Fields")));
        Assert.Equal((short)9, Int16Value(Ok(Get(drsf, "Count"))));
        string[] expectedNames = ["Id", "N", "D", "C", "Dt", "B", "T", "M", "DecV"];
        short[] expectedDaoTypes = [4, 4, 7, 5, 8, 1, 10, 12, 20];
        for (int i = 0; i < 9; i++)
        {
            DispatchObject f = Item(drsf, i);
            Assert.Equal(expectedNames[i], TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(expectedDaoTypes[i], Int16Value(Ok(Get(f, "Type"))));
        }
        Assert.False(BoolValue(Ok(Get(drs, "EOF"))));
        // 53113f13f1.a1 records row-0 Bookmark get (01000000) and put for BOTH ACCDB (calls 198, 203) and Jet 4 MDB (calls 352, 357).
        byte[] bm0 = Assert.IsType<byte[]>(VariantScalar(Ok(Get(drs, "Bookmark"))));
        Assert.Equal(new byte[] { 1, 0, 0, 0 }, bm0);

        object?[,] chunk1 = ReadGetRows(Ok(Method(drs, "GetRows", 2)));
        AssertCopyRow1And2(chunk1);
        Assert.False(BoolValue(Ok(Get(drs, "EOF"))));

        object?[,] chunk2 = ReadGetRows(Ok(Method(drs, "GetRows", 10)));
        Assert.Equal(9, chunk2.GetLength(0));
        Assert.Equal(expectedRows - 2, chunk2.GetLength(1));
        AssertCopyRow3(chunk2, 0);
        if (isAccdb)
        {
            AssertCopyRow4(chunk2, 1);
        }
        Assert.True(BoolValue(Ok(Get(drs, "EOF"))));

        // Bookmark restore returns to row 1, MoveNext advances to row 2 (ACCDB & Jet 4 MDB in 53113f13f1.a1)
        Ok(Put(drs, "Bookmark", bm0));
        Assert.False(BoolValue(Ok(Get(drs, "EOF"))));
        Assert.Equal(1, Int32Value(Ok(Get(drs, "Collect", 0))));
        Ok(Method(drs, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(drs, "Collect", 0))));
        Ok(Method(drs, "Close"));

        // Empty DAO recordset GetRows -> 3021 (0x800A0BCD)
        DispatchObject drse = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT Id, T FROM TEmpty", DbOpenSnapshot)));
        Assert.True(BoolValue(Ok(Get(drse, "BOF"))));
        Assert.True(BoolValue(Ok(Get(drse, "EOF"))));
        AssertDaoFailureExact(Fail(Method(drse, "GetRows", 10)), 3021, "DAO.Recordset",
            "No current record.", "jeterr40.chm", 5003021, publishesErrorInfo: false);
        Ok(Method(drse, "Close"));
        Ok(Method(db1, "Close"));

        // ADO server forward-only, empty client, client Clone, and offline ADTG Stream roundtrip
        AdoConnectionObject cn2 = OpenAceConnection(path);
        if (isAccdb)
        {
            AdoRecordsetObject asrv = CreateAdoRecordset();
            Ok(Put(asrv, "CursorLocation", 2)); // adUseServer
            Ok(Method(asrv, "Open", "SELECT Id, N, D, C, Dt, B, T, M, DecV FROM TCopy ORDER BY Id", cn2, 0, 1, 1));
            Assert.False(BoolValue(Ok(Method(asrv, "Supports", 8192))));
            Assert.False(BoolValue(Ok(Method(asrv, "Supports", 512))));
            DispatchObject asrvf = Recover<DispatchObject>(Ok(Get(asrv, "Fields")));
            Assert.Equal(9, Int32Value(Ok(Get(asrvf, "Count"))));
            int[] expectedAdoTypes = [3, 3, 5, 6, 7, 11, 202, 203, 131];
            for (int i = 0; i < 9; i++)
            {
                DispatchObject f = Item(asrvf, i);
                Assert.Equal(expectedNames[i], TextValue(Ok(Get(f, "Name"))));
                Assert.Equal(expectedAdoTypes[i], Int32Value(Ok(Get(f, "Type"))));
            }
            AssertCopyRow1And2(ReadGetRows(Ok(Method(asrv, "GetRows", 2))));
            Assert.False(BoolValue(Ok(Get(asrv, "EOF"))));
            object?[,] srvRest = ReadGetRows(Ok(Method(asrv, "GetRows", -1)));
            AssertCopyRow3(srvRest, 0);
            AssertCopyRow4(srvRest, 1);
            Assert.True(BoolValue(Ok(Get(asrv, "EOF"))));
            Ok(Method(asrv, "Close"));

            AdoRecordsetObject aemp = CreateAdoRecordset();
            Ok(Put(aemp, "CursorLocation", 3));
            Ok(Method(aemp, "Open", "SELECT Id, T FROM TEmpty", cn2, 3, 1, 1));
            Assert.True(BoolValue(Ok(Get(aemp, "BOF"))));
            Assert.True(BoolValue(Ok(Get(aemp, "EOF"))));
            Failure empFail = Fail(Method(aemp, "GetRows", -1));
            Assert.Equal(unchecked((int)0x800A0BCD), empFail.Scode);
            Assert.Equal("ADODB.Recordset", empFail.Source);
            Assert.True(empFail.PublishesErrorInfo);
            Ok(Method(aemp, "Close"));
        }

        // Client cursor Clone + ADTG Stream Save -> close connection -> offline Open + Clone + chunked GetRows
        AdoRecordsetObject acli = CreateAdoRecordset();
        Ok(Put(acli, "CursorLocation", 3)); // adUseClient
        Ok(Method(acli, "Open", "SELECT Id, N, D, C, Dt, B, T, M, DecV FROM TCopy ORDER BY Id", cn2, 3, 4, 1));
        Assert.True(BoolValue(Ok(Method(acli, "Supports", 8192))));
        Assert.True(BoolValue(Ok(Method(acli, "Supports", 512))));

        AdoRecordsetObject aclicl = Recover<AdoRecordsetObject>(Ok(Method(acli, "Clone")));
        object?[,] cliRows = ReadGetRows(Ok(Method(aclicl, "GetRows", -1)));
        Assert.Equal(expectedRows, cliRows.GetLength(1));
        AssertCopyRow1And2(cliRows);
        AssertCopyRow3(cliRows, 2);
        if (isAccdb)
        {
            AssertCopyRow4(cliRows, 3);
        }
        Ok(Method(aclicl, "Close"));

        AdoStreamObject stm = CreateAdoStream();
        Ok(Method(acli, "Save", stm, 0)); // adPersistADTG
        Ok(Method(acli, "Close"));
        Ok(Method(cn2, "Close"));

        Ok(Put(stm, "Position", 0));
        AdoRecordsetObject aoff = CreateAdoRecordset();
        Ok(Method(aoff, "Open", stm));
        Assert.True(BoolValue(Ok(Method(aoff, "Supports", 8192))));
        Assert.True(BoolValue(Ok(Method(aoff, "Supports", 512))));

        AdoRecordsetObject aoffcl = Recover<AdoRecordsetObject>(Ok(Method(aoff, "Clone")));
        object?[,] offCloneRows = ReadGetRows(Ok(Method(aoffcl, "GetRows", -1)));
        Assert.Equal(expectedRows, offCloneRows.GetLength(1));
        AssertCopyRow1And2(offCloneRows);
        AssertCopyRow3(offCloneRows, 2);
        Ok(Method(aoffcl, "Close"));

        AssertCopyRow1And2(ReadGetRows(Ok(Method(aoff, "GetRows", 2))));
        Assert.False(BoolValue(Ok(Get(aoff, "EOF"))));
        object?[,] offRest = ReadGetRows(Ok(Method(aoff, "GetRows", -1)));
        Assert.Equal(expectedRows - 2, offRest.GetLength(1));
        AssertCopyRow3(offRest, 0);
        if (isAccdb)
        {
            AssertCopyRow4(offRest, 1);
        }
        Assert.True(BoolValue(Ok(Get(aoff, "EOF"))));
        Ok(Method(aoff, "Close"));
        Ok(Method(stm, "Close"));
    }

    // =========================================================================
    // 3B. Real-world VBA DAO & ADO idioms (19c4f19c1c.a1 ACCDB & MDB)
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R_q94_realworld_vba_dao_ado_idioms_match_19c4f19c1c(bool isAccdb)
    {
        // evidence/r-q94-ready-gate/realworld-vba-dao-ado-idioms-accdb-mdb (19c4f19c1c.a1 calls 4–357)
        string path = TempPath(isAccdb ? ".accdb" : ".mdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        DatabaseObject db0 = CreateDaoDatabase(path, isAccdb ? DbVersion120 : DbVersion40, DbLangGeneral, eng);
        Ok(Method(db0, "Execute", "CREATE TABLE Items (Id LONG CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(50), Created DATETIME, Price CURRENCY, Active YESNO, Remarks TEXT(50))", 128));
        Ok(Method(db0, "Execute", "INSERT INTO Items (Id, Label, Created, Price, Active, Remarks) VALUES (1, 'Alpha', #2026-01-15#, 10.50, True, 'O''Brien')", 128));
        Ok(Method(db0, "Execute", "INSERT INTO Items (Id, Label, Created, Price, Active, Remarks) VALUES (2, 'Beta', #2026-03-20#, 25.00, False, NULL)", 128));
        Ok(Method(db0, "Execute", "INSERT INTO Items (Id, Label, Created, Price, Active, Remarks) VALUES (3, 'Alpha', #2026-06-10#, 50.25, True, 'O''Brien')", 128));
        Ok(Method(db0, "Execute", "INSERT INTO Items (Id, Label, Created, Price, Active, Remarks) VALUES (4, 'Gamma', #2026-09-01#, 100.00, True, 'plain')", 128));

        _ = Recover<DispatchObject>(Ok(Method(db0, "CreateQueryDef", "qFindItems",
            "PARAMETERS pMinId LONG, pLabel TEXT(50), pSince DATETIME, pMinPrice CURRENCY, pActive YESNO; SELECT Id, Label, Created, Price, Active, Remarks FROM Items WHERE Id >= pMinId AND Label = pLabel AND Created >= pSince AND Price >= pMinPrice AND Active = pActive ORDER BY Id")));
        _ = Recover<DispatchObject>(Ok(Method(db0, "CreateQueryDef", "qUpdatePrice",
            "PARAMETERS pLabel TEXT(50), pDelta CURRENCY, pActive YESNO; UPDATE Items SET Price = Price + pDelta WHERE Label = pLabel AND Active = pActive")));
        Ok(Method(db0, "Close"));

        // Reopen and run parameterized QueryDef SELECT & UPDATE
        DatabaseObject db1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DispatchObject qds = Recover<DispatchObject>(Ok(Get(db1, "QueryDefs")));
        DispatchObject qf = Item(qds, "qFindItems");
        DispatchObject qfps = Recover<DispatchObject>(Ok(Get(qf, "Parameters")));
        DispatchObject p1 = Item(qfps, "pMinId");
        DispatchObject p2 = Item(qfps, "pLabel");
        DispatchObject p3 = Item(qfps, "pSince");
        DispatchObject p4 = Item(qfps, "pMinPrice");
        DispatchObject p5 = Item(qfps, "pActive");
        Ok(Put(p1, "Value", 1));
        Ok(Put(p2, "Value", "Alpha"));
        Ok(PutDate(p3, "Value", new DateTime(2026, 1, 1).ToOADate()));
        Ok(PutCurrency(p4, "Value", 10m));
        Ok(Put(p5, "Value", true));

        DispatchObject qrs1 = Recover<DispatchObject>(Ok(Method(qf, "OpenRecordset", DbOpenSnapshot)));
        object?[,] qrows1 = ReadGetRows(Ok(Method(qrs1, "GetRows", 10)));
        Assert.Equal(2, qrows1.GetLength(1));
        Assert.Equal(1, qrows1[0, 0]);
        Assert.Equal(10.5m, qrows1[3, 0]);
        Assert.Equal("O'Brien", qrows1[5, 0]);
        Assert.Equal(3, qrows1[0, 1]);
        Assert.Equal(50.25m, qrows1[3, 1]);
        Ok(Method(qrs1, "Close"));

        Ok(Put(p1, "Value", 2));
        DispatchObject qrs2 = Recover<DispatchObject>(Ok(Method(qf, "OpenRecordset", DbOpenDynaset)));
        object?[,] qrows2 = ReadGetRows(Ok(Method(qrs2, "GetRows", 10)));
        Assert.Equal(1, qrows2.GetLength(1));
        Assert.Equal(3, qrows2[0, 0]);
        Ok(Method(qrs2, "Close"));

        DispatchObject qu = Item(qds, "qUpdatePrice");
        DispatchObject qups = Recover<DispatchObject>(Ok(Get(qu, "Parameters")));
        Ok(Put(Item(qups, "pLabel"), "Value", "Alpha"));
        Ok(PutCurrency(Item(qups, "pDelta"), "Value", 5m));
        Ok(Put(Item(qups, "pActive"), "Value", true));
        Ok(Method(qu, "Execute", 128));
        Assert.Equal(2, Int32Value(Ok(Get(qu, "RecordsAffected"))));

        // FindFirst/FindNext/FindPrevious/FindLast with escaped quotes, date literal, Is Null, Bookmark & Clone
        DispatchObject rsf = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT Id, Label, Created, Price, Active, Remarks FROM Items ORDER BY Id", DbOpenDynaset)));
        Ok(Method(rsf, "FindFirst", "Remarks = 'O''Brien'"));
        Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(rsf, "Collect", 0))));
        byte[] bm1 = Assert.IsType<byte[]>(VariantScalar(Ok(Get(rsf, "Bookmark"))));

        Ok(Method(rsf, "FindNext", "Remarks = 'O''Brien'"));
        Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(rsf, "Collect", 0))));
        byte[] bm3 = Assert.IsType<byte[]>(VariantScalar(Ok(Get(rsf, "Bookmark"))));

        Ok(Method(rsf, "FindNext", "Remarks = 'O''Brien'"));
        Assert.True(BoolValue(Ok(Get(rsf, "NoMatch"))));

        Ok(Method(rsf, "FindPrevious", "Remarks = 'O''Brien'"));
        Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(rsf, "Collect", 0))));

        Ok(Method(rsf, "FindLast", "Created >= #2026-03-01# And Active = True"));
        Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
        Assert.Equal(4, Int32Value(Ok(Get(rsf, "Collect", 0))));

        Ok(Method(rsf, "FindFirst", "Remarks Is Null"));
        Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(rsf, "Collect", 0))));
        byte[] bm2 = Assert.IsType<byte[]>(VariantScalar(Ok(Get(rsf, "Bookmark"))));
        Assert.NotEqual(bm1, bm2);

        Ok(Method(rsf, "MoveFirst"));
        Ok(Put(rsf, "Bookmark", bm3));
        Assert.Equal(3, Int32Value(Ok(Get(rsf, "Collect", 0))));

        DispatchObject rsfcl = Recover<DispatchObject>(Ok(Method(rsf, "Clone")));
        Assert.Equal(1, Int32Value(Ok(Get(rsfcl, "Collect", 0))));
        Ok(Put(rsfcl, "Bookmark", bm2));
        Assert.Equal(2, Int32Value(Ok(Get(rsfcl, "Collect", 0))));
        Assert.Equal(3, Int32Value(Ok(Get(rsf, "Collect", 0))));
        Ok(Method(rsfcl, "Close"));
        Ok(Method(rsf, "Close"));
        Ok(Method(db1, "Close"));

        // ADO Command parameterized UPDATE & SELECT, plus client Sort & Filter
        AdoConnectionObject cn = OpenAceConnection(path);

        AdoCommandObject cmd1 = CreateAdoCommand();
        Ok(PutRef(cmd1, "ActiveConnection", cn));
        Ok(Put(cmd1, "CommandType", 1));
        Ok(Put(cmd1, "CommandText", "UPDATE Items SET Price = Price + ? WHERE Label = ? AND Created >= ? AND Active = ? AND Id >= ?"));
        DispatchObject cmd1p = Recover<DispatchObject>(Ok(Get(cmd1, "Parameters")));
        Ok(Method(cmd1p, "Append", CreateParamCurrency(cmd1, "pDelta", 2.5m)));
        Ok(Method(cmd1p, "Append", Recover<DispatchObject>(Ok(Method(cmd1, "CreateParameter", "pLabel", 202, 1, 50, "Alpha")))));
        Ok(Method(cmd1p, "Append", CreateParamDate(cmd1, "pSince", new DateTime(2026, 1, 1).ToOADate())));
        Ok(Method(cmd1p, "Append", Recover<DispatchObject>(Ok(Method(cmd1, "CreateParameter", "pActive", 11, 1, 2, true)))));
        Ok(Method(cmd1p, "Append", Recover<DispatchObject>(Ok(Method(cmd1, "CreateParameter", "pMinId", 3, 1, 4, 1)))));
        int affected = 0;
        Ok(ExecuteCommandWithByRefAffected(cmd1, ref affected, 128));
        Assert.Equal(2, affected);

        AdoCommandObject cmd2 = CreateAdoCommand();
        Ok(PutRef(cmd2, "ActiveConnection", cn));
        Ok(Put(cmd2, "CommandType", 1));
        Ok(Put(cmd2, "CommandText", "SELECT Id, Label, Created, Price, Active, Remarks FROM Items WHERE Price >= ? AND Label = ? AND Created >= ? AND Active = ? AND Id >= ? ORDER BY Id"));
        DispatchObject cmd2p = Recover<DispatchObject>(Ok(Get(cmd2, "Parameters")));
        Ok(Method(cmd2p, "Append", CreateParamCurrency(cmd2, "pPrice", 15m)));
        Ok(Method(cmd2p, "Append", Recover<DispatchObject>(Ok(Method(cmd2, "CreateParameter", "pLabel", 202, 1, 50, "Alpha")))));
        Ok(Method(cmd2p, "Append", CreateParamDate(cmd2, "pSince", new DateTime(2026, 1, 1).ToOADate())));
        Ok(Method(cmd2p, "Append", Recover<DispatchObject>(Ok(Method(cmd2, "CreateParameter", "pActive", 11, 1, 2, true)))));
        Ok(Method(cmd2p, "Append", Recover<DispatchObject>(Ok(Method(cmd2, "CreateParameter", "pMinId", 3, 1, 4, 1)))));
        int selAffected = -1;
        AdoRecordsetObject crs = Recover<AdoRecordsetObject>(Ok(ExecuteCommandWithByRefAffected(cmd2, ref selAffected, 1)));
        object?[,] cRows = ReadGetRows(Ok(Method(crs, "GetRows", -1)));
        Assert.Equal(2, cRows.GetLength(1));
        Assert.Equal(1, cRows[0, 0]);
        Assert.Equal(18m, cRows[3, 0]);
        Assert.Equal(3, cRows[0, 1]);
        Assert.Equal(57.75m, cRows[3, 1]);
        Ok(Method(crs, "Close"));

        AdoRecordsetObject sortRs = CreateAdoRecordset();
        Ok(Put(sortRs, "CursorLocation", 3));
        Ok(Method(sortRs, "Open", "SELECT Id, Label, Created, Price, Active, Remarks FROM Items", cn, 3, 1, 1));
        Ok(Put(sortRs, "Sort", "Price DESC, Id ASC"));
        object?[,] sorted1 = ReadGetRows(Ok(Method(sortRs, "GetRows", -1)));
        Assert.Equal(new object[] { 4, 3, 2, 1 }, new[] { sorted1[0, 0], sorted1[0, 1], sorted1[0, 2], sorted1[0, 3] });

        Ok(Put(sortRs, "Filter", "Label = 'Alpha' AND Active = True"));
        Assert.Equal(2, Int32Value(Ok(Get(sortRs, "RecordCount"))));
        object?[,] filtered = ReadGetRows(Ok(Method(sortRs, "GetRows", -1)));
        Assert.Equal(2, filtered.GetLength(1));
        Assert.Equal(3, filtered[0, 0]);
        Assert.Equal(1, filtered[0, 1]);

        Ok(Put(sortRs, "Filter", ""));
        Ok(Put(sortRs, "Sort", "Label ASC, Id DESC"));
        object?[,] sorted2 = ReadGetRows(Ok(Method(sortRs, "GetRows", -1)));
        Assert.Equal(new object[] { 3, 1, 2, 4 }, new[] { sorted2[0, 0], sorted2[0, 1], sorted2[0, 2], sorted2[0, 3] });
        Ok(Method(sortRs, "Close"));
        Ok(Method(cn, "Close"));
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private AdoStreamObject CreateAdoStream()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<AdoStreamObject>(CallResult.OfOwnedObject(ptr));
    }

    private static void AssertLockDenied(WindowsFile probe, ulong offset)
    {
        LockReceipt r = probe.Lock(offset, 1, exclusive: true, failImmediately: true);
        if (r.Outcome == LockOutcome.Granted)
        {
            probe.Unlock(r);
        }
        Assert.Equal(LockOutcome.Denied, r.Outcome);
    }

    private static void AssertLockFree(WindowsFile probe, ulong offset)
    {
        LockReceipt r = probe.Lock(offset, 1, exclusive: true, failImmediately: true);
        Assert.Equal(LockOutcome.Granted, r.Outcome);
        Assert.True(probe.Unlock(r));
    }

    private static void AssertDaoFailureExact(Failure f, int number, string source, string description, string? helpFile, int helpContext, bool publishesErrorInfo)
    {
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(number, f.Number);
        Assert.Equal(source, f.Source);
        Assert.Equal(description, f.Description);
        Assert.Equal(helpFile, f.HelpFile);
        Assert.Equal(helpContext, f.HelpContext);
        Assert.Equal(publishesErrorInfo, f.PublishesErrorInfo);
    }

    private void AssertEngineTopError(DBEngineObject eng, int expectedNumber, string expectedSource)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Item(errs, 0);
        Assert.Equal(expectedNumber, Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal(expectedSource, TextValue(Ok(Get(err0, "Source"))));
    }

    private static void AssertCopyRow1And2(object?[,] rows)
    {
        Assert.Equal(9, rows.GetLength(0));
        Assert.True(rows.GetLength(1) >= 2);
        // Row 1
        Assert.Equal(1, rows[0, 0]);
        Assert.Equal(100, rows[1, 0]);
        Assert.Equal(12.5, rows[2, 0]);
        Assert.Equal(99.95m, rows[3, 0]);
        Assert.Equal(new DateTime(2026, 6, 15, 14, 30, 0), rows[4, 0]);
        Assert.Equal(true, rows[5, 0]);
        Assert.Equal("hello", rows[6, 0]);
        Assert.Equal("memo one", rows[7, 0]);
        Assert.Equal(123.45m, rows[8, 0]);
        // Row 2
        Assert.Equal(2, rows[0, 1]);
        Assert.Equal(DBNull.Value, rows[1, 1]);
        Assert.Equal(DBNull.Value, rows[2, 1]);
        Assert.Equal(DBNull.Value, rows[3, 1]);
        Assert.Equal(DBNull.Value, rows[4, 1]);
        Assert.Equal(false, rows[5, 1]);
        Assert.Equal(DBNull.Value, rows[6, 1]);
        Assert.Equal(DBNull.Value, rows[7, 1]);
        Assert.Equal(DBNull.Value, rows[8, 1]);
    }

    private static void AssertCopyRow3(object?[,] rows, int rowIdx)
    {
        Assert.Equal(3, rows[0, rowIdx]);
        Assert.Equal(-42, rows[1, rowIdx]);
        Assert.Equal(-0.25, rows[2, rowIdx]);
        Assert.Equal(-1.5m, rows[3, rowIdx]);
        Assert.Equal(new DateTime(1999, 12, 31), rows[4, rowIdx]);
        Assert.Equal(false, rows[5, rowIdx]);
        Assert.Equal("", rows[6, rowIdx]);
        Assert.Equal("", rows[7, rowIdx]);
        Assert.Equal(-0.05m, rows[8, rowIdx]);
    }

    private static void AssertCopyRow4(object?[,] rows, int rowIdx)
    {
        Assert.Equal(4, rows[0, rowIdx]);
        Assert.Equal(999, rows[1, rowIdx]);
        Assert.Equal(0.0, rows[2, rowIdx]);
        Assert.Equal(0m, rows[3, rowIdx]);
        Assert.Equal(new DateTime(2000, 1, 1), rows[4, rowIdx]);
        Assert.Equal(true, rows[5, rowIdx]);
        Assert.Equal("end", rows[6, rowIdx]);
        Assert.Equal(new string('m', 300), rows[7, rowIdx]);
        Assert.Equal(0.00m, rows[8, rowIdx]);
    }

    private static object?[,] ReadGetRows(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal((ushort)(VarType.Array | VarType.Variant), v.Vt);
            nint psa = v.Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            int cols = shape[0].Count;
            int rows = shape[1].Count;
            var matrix = new object?[cols, rows];
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    NativeVariant* elem = (NativeVariant*)SafeArrays.ElementPointer(psa, shape[0].Lower + c, shape[1].Lower + r);
                    matrix[c, r] = ReadVariantCell(*elem);
                }
            }
            return matrix;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static object? ReadVariantCell(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Empty => null,
        VarType.Null => DBNull.Value,
        VarType.I2 => unchecked((short)v.Int64),
        VarType.I4 => unchecked((int)v.Int64),
        VarType.R8 => v.Double,
        VarType.Currency => decimal.FromOACurrency(v.Int64),
        VarType.Date => DateTime.FromOADate(v.Double),
        VarType.Decimal => ToClrDecimal(OwnedVariant.ReadDecimal(v)),
        VarType.Bool => unchecked((short)v.Int64) != 0,
        VarType.Bstr => v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer),
        _ => throw new NotSupportedException($"Unexpected GetRows variant Vt={v.Vt}"),
    };

    private CallResult PutDate(DispatchObject target, string member, double oaDate)
    {
        NativeVariant cell = new() { Vt = (ushort)VarType.Date, Double = oaDate };
        return target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [(nint)(&cell)]);
    }

    private CallResult PutCurrency(DispatchObject target, string member, decimal cy)
    {
        NativeVariant cell = new() { Vt = (ushort)VarType.Currency, Int64 = decimal.ToOACurrency(cy) };
        return target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [(nint)(&cell)]);
    }

    private DispatchObject CreateParamCurrency(AdoCommandObject cmd, string name, decimal cy)
    {
        NativeVariant valCell = new() { Vt = (ushort)VarType.Currency, Int64 = decimal.ToOACurrency(cy) };
        nint[] args = [AllocArg(name), AllocArg(6), AllocArg(1), AllocArg(8), (nint)(&valCell)];
        return Recover<DispatchObject>(Ok(cmd.Run(cmd.Declaration.Member("CreateParameter", InvokeKind.Method), args)));
    }

    private DispatchObject CreateParamDate(AdoCommandObject cmd, string name, double oaDate)
    {
        NativeVariant valCell = new() { Vt = (ushort)VarType.Date, Double = oaDate };
        nint[] args = [AllocArg(name), AllocArg(7), AllocArg(1), AllocArg(8), (nint)(&valCell)];
        return Recover<DispatchObject>(Ok(cmd.Run(cmd.Declaration.Member("CreateParameter", InvokeKind.Method), args)));
    }

    private CallResult ExecuteCommandWithByRefAffected(AdoCommandObject cmd, ref int affected, int options)
    {
        NativeVariant inner = new() { Vt = (ushort)VarType.I4, Int64 = affected };
        NativeVariant byRef = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&inner) };
        nint[] args = [(nint)(&byRef), AllocArg(Missing()), AllocArg(options)];
        CallResult res = cmd.Run(cmd.Declaration.Member("Execute", InvokeKind.Method), args);
        if ((VarType)inner.Vt == VarType.I4)
        {
            affected = unchecked((int)inner.Int64);
        }
        return res;
    }

    private (ulong TableDefPage, ulong Row1Page) ProbeTableDefAndFirstRowPage(string path)
    {
        DBEngineObject probeEng = CreateDaoEngine(fresh: true);
        DatabaseObject probeDb = OpenDaoPath(path, exclusive: false, readOnly: true, engine: probeEng);
        var tableDef = probeDb.Sql.Table("T")!;
        ulong tableDefPage = tableDef.FirstPage;
        ulong row1Page;
        using (var cursor = probeDb.Sql.OpenCursor(tableDef, out _)!)
        {
            Assert.Equal(CalcDb.Isam.MoveOutcome.Moved, cursor.MoveFirst());
            row1Page = cursor.CurrentRow!.Value.Page;
        }
        Ok(Method(probeDb, "Close"));
        return (tableDefPage, row1Page);
    }

    private DatabaseObject OpenCrossProcessSessionAndAssertConflicts(string path, string lockPath)
    {
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 10));

        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        Assert.Equal(128L, new FileInfo(lockPath).Length);

        // Pessimistic Edit on ID=1 -> 3260 citing child process's slot ("admin", "CHILD-HOST")
        DispatchObject br1 = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT * FROM T WHERE ID = 1", DbOpenDynaset, 0, 2)));
        AssertDaoFailureExact(Fail(Method(br1, "Edit")), 3260, "DAO.Recordset",
            "Could not update; currently locked by user 'admin' on machine 'CHILD-HOST'.",
            "jeterr40.chm", 5003260, publishesErrorInfo: false);
        Ok(Method(br1, "Close"));

        // UPDATE on ID=1 -> 3260 citing CHILD-HOST
        AssertDaoFailureExact(Fail(Method(dbB, "Execute", "UPDATE T SET V = 55 WHERE ID = 1", 128)), 3260, "DAO.Database",
            "Could not update; currently locked by user 'admin' on machine 'CHILD-HOST'.",
            "jeterr40.chm", 5003260, publishesErrorInfo: false);

        // ALTER TABLE T -> 3262 citing CHILD-HOST
        AssertDaoFailureExact(Fail(Method(dbB, "Execute", "ALTER TABLE T ADD COLUMN ExtraB LONG", 128)), 3262, "DAO.Database",
            "Could not lock table 'T'; currently in use by user 'admin' on machine 'CHILD-HOST'.",
            "jeterr40.chm", 5003262, publishesErrorInfo: false);

        return dbB;
    }

    private void AssertCrossProcessRetriesSucceedAfterRelease(DatabaseObject dbB, string lockPath)
    {
        Ok(Method(dbB, "Execute", "UPDATE T SET V = 55 WHERE ID = 1", 128));
        Assert.Equal(1, Int32Value(Ok(Get(dbB, "RecordsAffected"))));
        Ok(Method(dbB, "Execute", "ALTER TABLE T ADD COLUMN ExtraB LONG", 128));
        Ok(Method(dbB, "Close"));
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void W12_cross_thread_lock_retry_setoption57_63_waits_and_succeeds_after_holder_releases()
    {
        // Cross-thread OS byte-range lock retry via DBEngine.SetOption(dbLockRetry=57, dbLockDelay=63):
        // A separate OS file handle locks slot 1 + ID=1's page for ~60 ms and releases it on a background thread
        // while Session B retries and succeeds cleanly.
        string path = CopyFixture(LockMainAccdbSha, ".accdb");
        string lockPath = LockFile.PathFor(path, isJet4: false);
        (_, ulong row1Page) = ProbeTableDefAndFirstRowPage(path);

        File.WriteAllBytes(lockPath, LockFile.Record("PEER-THREAD", "admin"));
        long slot1Off = (long)(LockFile.SlotLockBase + 1UL);
        long pageOff = (long)LockFile.PageLockOffset(row1Page);

        using var holderFs = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        holderFs.Lock(slot1Off, 1);
        holderFs.Lock(pageOff, 1);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 25)); // up to 25 retries
        Ok(Method(engB, "SetOption", 63, 20)); // 20 ms delay (~500 ms max wait)
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        using var releaseGate = new ManualResetEventSlim(false);
        Exception? releaserError = null;
        var releaser = new Thread(() =>
        {
            try
            {
                releaseGate.Set();
                Thread.Sleep(60);
                holderFs.Unlock(pageOff, 1);
                holderFs.Unlock(slot1Off, 1);
            }
            catch (Exception ex)
            {
                releaserError = ex;
            }
        })
        {
            IsBackground = true,
        };
        releaser.Start();
        releaseGate.Wait();

        Ok(Method(dbB, "Execute", "UPDATE T SET V = 77 WHERE ID = 1", 128));
        Assert.Equal(1, Int32Value(Ok(Get(dbB, "RecordsAffected"))));
        Assert.True(releaser.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(releaserError);

        Ok(Method(dbB, "Close"));
    }

    private static decimal ToClrDecimal(CalcDb.Values.DecimalValue dv) =>
        new((int)(dv.Low64 & 0xFFFF_FFFFUL), (int)(dv.Low64 >> 32), (int)dv.High32, dv.Negative, dv.Scale);
}
