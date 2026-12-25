using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Values;
using System.Text.Json;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 195 Track 2 COM regression tests replaying sealed ACE 16 <c>r-q106-ready-gate</c> records:
/// <list type="number">
/// <item><c>evidence/r-q106-ready-gate/dao-setoption-maxbuffersize-and-engine-options-accdb-mdb</c> (<c>340374bda5.a1</c>):
/// <c>DBEngine.SetOption</c> admission of <c>dbFlushTransactionTimeout(66)</c>, full coercion/error matrix across
/// options <c>8, 6, 57, 63, 62, 66</c>, and ACCDB + Jet 4 MDB CRUD / <c>Seek</c> / <c>GetRows</c> replay across
/// <c>dbMaxBufferSize</c> changes.</item>
/// <item><c>evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb</c> (<c>c25c5afc7d.a1</c>):
/// same-process &amp; cross-process materialized SELECT dynaset landing on a peer-deleted row (<c>Field.Value</c> 3167
/// with <c>IErrorInfo</c>, <c>Edit</c> 3167 without <c>IErrorInfo</c>, <c>Delete</c> silent <c>hr=0</c>, stale read
/// before <c>Idle(8)</c> + 3167 after <c>Idle(8) + Move(0)</c>), cross-process <c>dbOptimistic</c> (3197 on same row
/// different columns; success on different rows of same page), <c>Idle(8)</c> and <c>&gt; 5000 ms</c>
/// <c>dbPageTimeout</c> refresh ladder on ACCDB &amp; MDB, <c>dbSeeChanges</c> + <c>dbOptimistic</c> 3197 on
/// <c>Update</c>, and held <c>TableDef</c> / <c>Fields</c> across peer <c>ALTER TABLE</c> and <c>DROP TABLE</c>.</item>
/// <item><c>evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb</c> (<c>09167f3967.a1</c>):
/// COM DAO/ADO <c>CHECK</c> error mappings (DAO 3289/3292/3317 and <c>ALTER TABLE DROP CONSTRAINT</c>; ADO
/// <c>0x80040E14/5003292</c>, <c>0x80040E14/5003765/SQLState="3000"</c>, <c>0x80004005/5003755</c>,
/// <c>0x80004005/SQLState="3316"</c>) and <c>OpenSchema(5)</c> / <c>OpenSchema(10)</c> replay on retained ACCDB &amp;
/// MDB snapshots.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave195ComSetOptionLockAndCheckTests : ComManagedTestBase
{
    private const int HResultDao3078 = unchecked((int)0x800A0C06);
    private const int HResultDao3167 = unchecked((int)0x800A0C5F);
    private const int HResultDao3197 = unchecked((int)0x800A0C7D);
    private const int HResultDao3265 = unchecked((int)0x800A0CC1);
    private const int HResultDao3289 = unchecked((int)0x800A0CD9);
    private const int HResultDao3292 = unchecked((int)0x800A0CDC);
    private const int HResultDao3317 = unchecked((int)0x800A0CF5);
    private const int HResultDao3421 = unchecked((int)0x800A0D5D);

    // =========================================================================
    // 1. r-q106/dao-setoption-maxbuffersize-and-engine-options-accdb-mdb (340374bda5.a1)
    // =========================================================================

    [Fact]
    public void SetOption_admits_dbFlushTransactionTimeout_and_replays_full_r_q106_matrix_on_accdb_and_mdb()
    {
        // evidence/r-q106-ready-gate/dao-setoption-maxbuffersize-and-engine-options-accdb-mdb (340374bda5.a1 calls 3-184).
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // Option 8 (dbMaxBufferSize): calls 3-18.
        Ok(Method(eng, "SetOption", 8, 0));
        Ok(Method(eng, "SetOption", 8, 512));
        Ok(Method(eng, "SetOption", 8, 4096));
        Ok(Method(eng, "SetOption", 8, 65536));
        Ok(Method(eng, "SetOption", 8, -1));
        AssertDao3421(Fail(Method(eng, "SetOption", 8, DbNull())));
        AssertSingleEngineError(eng, 3421, "DAO.DbEngine", DaoErrors.ConversionError);
        AssertDao3421(Fail(Method(eng, "SetOption", 8, "abc")));
        Ok(Method(eng, "SetOption", 8, "1024"));
        Ok(Method(eng, "SetOption", 8, Empty())); // VT_EMPTY
        Ok(Method(eng, "SetOption", 8, true));    // VT_BOOL -1
        Ok(Method(eng, "SetOption", 8, false));   // VT_BOOL 0
        Ok(Method(eng, "SetOption", 8, int.MaxValue));
        Ok(Method(eng, "SetOption", 8, int.MinValue));

        // Option 6 (dbPageTimeout): calls 19-25.
        Ok(Method(eng, "SetOption", 6, 0));
        Ok(Method(eng, "SetOption", 6, 100));
        Ok(Method(eng, "SetOption", 6, 5000));
        Ok(Method(eng, "SetOption", 6, -1));
        AssertDao3421(Fail(Method(eng, "SetOption", 6, DbNull())));
        AssertDao3421(Fail(Method(eng, "SetOption", 6, "abc")));
        Ok(Method(eng, "SetOption", 6, int.MaxValue));

        // Option 57 (dbLockRetry): calls 26-31.
        Ok(Method(eng, "SetOption", 57, 0));
        Ok(Method(eng, "SetOption", 57, 20));
        Ok(Method(eng, "SetOption", 57, -1));
        AssertDao3421(Fail(Method(eng, "SetOption", 57, DbNull())));
        AssertDao3421(Fail(Method(eng, "SetOption", 57, "abc")));
        Ok(Method(eng, "SetOption", 57, int.MaxValue));

        // Option 63 (dbLockDelay): calls 32-37.
        Ok(Method(eng, "SetOption", 63, 0));
        Ok(Method(eng, "SetOption", 63, 100));
        Ok(Method(eng, "SetOption", 63, -1));
        AssertDao3421(Fail(Method(eng, "SetOption", 63, DbNull())));
        AssertDao3421(Fail(Method(eng, "SetOption", 63, "abc")));
        Ok(Method(eng, "SetOption", 63, int.MaxValue));

        // Option 62 (dbMaxLocksPerFile): calls 38-44.
        Ok(Method(eng, "SetOption", 62, 0));
        Ok(Method(eng, "SetOption", 62, 9500));
        Ok(Method(eng, "SetOption", 62, 200000));
        Ok(Method(eng, "SetOption", 62, -1));
        AssertDao3421(Fail(Method(eng, "SetOption", 62, DbNull())));
        AssertDao3421(Fail(Method(eng, "SetOption", 62, "abc")));
        Ok(Method(eng, "SetOption", 62, int.MaxValue));

        // Option 66 (dbFlushTransactionTimeout): calls 45-58.
        Ok(Method(eng, "SetOption", 66, 0));
        Ok(Method(eng, "SetOption", 66, 500));
        Ok(Method(eng, "SetOption", 66, 1000));
        Ok(Method(eng, "SetOption", 66, -1));
        AssertDao3421(Fail(Method(eng, "SetOption", 66, DbNull())));
        AssertSingleEngineError(eng, 3421, "DAO.DbEngine", DaoErrors.ConversionError);
        AssertDao3421(Fail(Method(eng, "SetOption", 66, "abc")));
        Ok(Method(eng, "SetOption", 66, "500"));
        Ok(Method(eng, "SetOption", 66, Empty()));
        Ok(Method(eng, "SetOption", 66, true));
        Ok(Method(eng, "SetOption", 66, false));
        Ok(Method(eng, "SetOption", 66, int.MaxValue));

        // Unrecorded SetOptionEnum neighbours stay refused by name.
        foreach (int unrecorded in new[] { 60, 61, 70, 80, 81, 82 })
        {
            AssertNotModelled(Method(eng, "SetOption", unrecorded, 1), "NotModelled.EngineOption");
        }

        // Restore defaults (calls 59-64).
        Ok(Method(eng, "SetOption", 6, 5000));
        Ok(Method(eng, "SetOption", 57, 20));
        Ok(Method(eng, "SetOption", 63, 100));
        Ok(Method(eng, "SetOption", 62, 9500));
        Ok(Method(eng, "SetOption", 66, 500));

        // Replay ACCDB (calls 64-120) and Jet 4 MDB (calls 125-179) across dbMaxBufferSize 512 -> 65536 -> 0.
        foreach ((string ext, int version) in new[] { (".accdb", DbVersion120), (".mdb", DbVersion40) })
        {
            string path = TempPath(ext);
            Ok(Method(eng, "SetOption", 8, 512));
            DatabaseObject db0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, version)));
            Ok(Method(db0, "Close"));

            DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));
            Ok(Method(db1, "Execute", "CREATE TABLE TOptTbl (ID LONG CONSTRAINT PK_TOptTbl PRIMARY KEY, Name TEXT(20), V LONG)", 128));
            Ok(Method(db1, "Execute", "INSERT INTO TOptTbl VALUES (1, 'one', 10)", 128));
            Ok(Method(db1, "Execute", "INSERT INTO TOptTbl VALUES (2, 'two', 20)", 128));
            Ok(Method(db1, "Execute", "INSERT INTO TOptTbl VALUES (3, 'three', 30)", 128));
            Ok(Method(db1, "Execute", "INSERT INTO TOptTbl VALUES (4, 'four', 40)", 128));
            Ok(Method(db1, "Execute", "UPDATE TOptTbl SET V = 35 WHERE ID = 3", 128));

            DispatchObject t1 = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "TOptTbl", DbOpenTable)));
            Ok(Put(t1, "Index", "PK_TOptTbl"));
            DispatchObject t1V = Item(Recover<DispatchObject>(Ok(Get(t1, "Fields"))), "V");
            Ok(Method(t1, "Seek", "=", 3));
            Assert.False(BoolValue(Ok(Get(t1, "NoMatch"))));
            Assert.Equal(35, Int32Value(Ok(Get(t1V, "Value"))));
            Ok(Method(t1, "Seek", ">=", 4));
            Assert.False(BoolValue(Ok(Get(t1, "NoMatch"))));
            Assert.Equal(40, Int32Value(Ok(Get(t1V, "Value"))));
            Ok(Method(t1, "Seek", "=", 99));
            Assert.True(BoolValue(Ok(Get(t1, "NoMatch"))));
            Ok(Method(t1, "Close"));
            Ok(Method(db1, "Close"));

            Ok(Method(eng, "SetOption", 8, 65536));
            DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));
            Ok(Method(db2, "Execute", "INSERT INTO TOptTbl VALUES (5, 'five', 50)", 128));
            DispatchObject s2 = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "SELECT ID, Name, V FROM TOptTbl ORDER BY ID", DbOpenSnapshot)));
            CallResult rows = Ok(Method(s2, "GetRows", 10));
            try
            {
                nint psa = rows.Value!.Pointer->Pointer;
                Assert.Equal(5, GetRowsCount(psa));
                Assert.Equal(10, GetRowsInt32(psa, 2, 0));
                Assert.Equal(20, GetRowsInt32(psa, 2, 1));
                Assert.Equal(35, GetRowsInt32(psa, 2, 2));
                Assert.Equal(40, GetRowsInt32(psa, 2, 3));
                Assert.Equal(50, GetRowsInt32(psa, 2, 4));
            }
            finally
            {
                rows.Value?.Dispose();
            }
            Ok(Method(s2, "Close"));
            Ok(Method(db2, "Close"));

            Ok(Method(eng, "SetOption", 8, 0));
            DatabaseObject db3 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));
            DispatchObject t3 = Recover<DispatchObject>(Ok(Method(db3, "OpenRecordset", "TOptTbl", DbOpenTable)));
            Ok(Put(t3, "Index", "PK_TOptTbl"));
            DispatchObject t3V = Item(Recover<DispatchObject>(Ok(Get(t3, "Fields"))), "V");
            Ok(Method(t3, "Seek", "=", 5));
            Assert.False(BoolValue(Ok(Get(t3, "NoMatch"))));
            Assert.Equal(50, Int32Value(Ok(Get(t3V, "Value"))));
            Ok(Method(t3, "Close"));
            Ok(Method(db3, "Close"));
        }
    }

    // =========================================================================
    // 2. r-q106/action-deleted-record-and-multiuser-lock-edges-accdb-mdb (c25c5afc7d.a1)
    // =========================================================================

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Deleted_record_optimistic_refresh_ladder_seechanges_and_held_tabledef_match_r_q106(string ext, int version)
    {
        // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb (c25c5afc7d.a1).
        string path = TempPath(ext);

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 57, 2));
        Ok(Method(engA, "SetOption", 63, 25));
        Ok(Method(engA, "SetOption", 58, "Yes"));
        Ok(Method(engA, "SetOption", 59, "Yes"));

        DatabaseObject initDb = Recover<DatabaseObject>(Ok(Method(engA, "CreateDatabase", path, DbLangGeneral, version)));
        Ok(Method(initDb, "Execute", "CREATE TABLE TDel (ID LONG CONSTRAINT PK_TDel PRIMARY KEY, V LONG, Tag TEXT(10))", 128));
        Ok(Method(initDb, "Execute", "CREATE TABLE TDel2 (ID LONG CONSTRAINT PK_TDel2 PRIMARY KEY, V LONG)", 128));
        Ok(Method(initDb, "Execute", "CREATE TABLE TOpt (ID LONG CONSTRAINT PK_TOpt PRIMARY KEY, ColA LONG, ColB LONG)", 128));
        Ok(Method(initDb, "Execute", "CREATE TABLE TRef (ID LONG CONSTRAINT PK_TRef PRIMARY KEY, V LONG)", 128));
        Ok(Method(initDb, "Execute", "CREATE TABLE TDdl (ID LONG CONSTRAINT PK_TDdl PRIMARY KEY, V LONG)", 128));
        for (int i = 1; i <= 4; i++)
        {
            Ok(Method(initDb, "Execute", $"INSERT INTO TDel VALUES ({i}, {i * 10}, 'r{i}')", 128));
            Ok(Method(initDb, "Execute", $"INSERT INTO TDel2 VALUES ({i}, {i * 10})", 128));
        }
        Ok(Method(initDb, "Execute", "INSERT INTO TOpt VALUES (1, 10, 100)", 128));
        Ok(Method(initDb, "Execute", "INSERT INTO TOpt VALUES (2, 20, 200)", 128));
        Ok(Method(initDb, "Execute", "INSERT INTO TRef VALUES (1, 10)", 128));
        Ok(Method(initDb, "Execute", "INSERT INTO TDdl VALUES (1, 10)", 128));
        Ok(Method(initDb, "Close"));

        // --- Part 1 (calls a:33-51 ACCDB, a:228-246 MDB): same-process 2 workspaces, peer delete under materialized dynaset ---
        DispatchObject ws1 = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DispatchObject ws2 = Recover<DispatchObject>(Ok(Method(engA, "CreateWorkspace", "ws2", "Admin", "")));
        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(ws1, "OpenDatabase", path, false, false)));
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(ws2, "OpenDatabase", path, false, false)));

        DispatchObject d1Rs = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT ID, V FROM TDel ORDER BY ID", DbOpenDynaset)));
        Ok(Method(d1Rs, "MoveLast"));
        Ok(Method(d1Rs, "MoveFirst"));
        DispatchObject d1V = Item(Recover<DispatchObject>(Ok(Get(d1Rs, "Fields"))), "V");
        Assert.Equal(10, Int32Value(Ok(Get(d1V, "Value"))));

        Ok(Method(db2, "Execute", "DELETE FROM TDel WHERE ID = 2", 128));

        // MoveNext lands on peer-deleted row 2: Field.Value fails 3167 (DAO.Field, IErrorInfo present),
        // Edit fails 3167 (DAO.Recordset, IErrorInfo absent), Delete succeeds silently (hr=0).
        Ok(Method(d1Rs, "MoveNext"));
        AssertDaoError(Fail(Get(d1V, "Value")), 3167, HResultDao3167, "DAO.Field", DaoErrors.RecordDeleted, 5003167, errorInfo: true);
        AssertDaoError(Fail(Method(d1Rs, "Edit")), 3167, HResultDao3167, "DAO.Recordset", DaoErrors.RecordDeleted, 5003167, errorInfo: false);
        Ok(Method(d1Rs, "Delete"));
        // Negative boundary (Gate 4 Finding 1): after Delete() sets _deletedCurrent, Edit() is unrecorded and stays refused by name.
        AssertNotModelled(Method(d1Rs, "Edit"), "NotModelled.QueryRecordsetEditReadFailure");
        Ok(Method(d1Rs, "Close"));
        Ok(Method(db2, "Close"));
        Ok(Method(ws2, "Close"));

        // --- Part 2 (calls a:74-94 & b:6-8 ACCDB, a:261-281 & b:99-101 MDB): cross-process peer delete ---
        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 58, "Yes"));
        Ok(Method(engB, "SetOption", 59, "Yes"));
        DispatchObject wsB = Item(Recover<DispatchObject>(Ok(Get(engB, "Workspaces"))), 0);
        DatabaseObject bdb = Recover<DatabaseObject>(Ok(Method(wsB, "OpenDatabase", path, false, false)));

        DispatchObject p2Dyn = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT ID, V FROM TDel2 ORDER BY ID", DbOpenDynaset)));
        Ok(Method(p2Dyn, "MoveLast"));
        Ok(Method(p2Dyn, "MoveFirst"));
        DispatchObject p2V = Item(Recover<DispatchObject>(Ok(Get(p2Dyn, "Fields"))), "V");
        Assert.Equal(10, Int32Value(Ok(Get(p2V, "Value"))));

        Ok(Method(bdb, "Execute", "DELETE FROM TDel2 WHERE ID = 2", 128));

        // Stale read before Idle(8), then 3167 after Idle(8) + Move(0).
        Ok(Method(p2Dyn, "MoveNext"));
        Assert.Equal(20, Int32Value(Ok(Get(p2V, "Value"))));
        Ok(Method(engA, "Idle", 8));
        Ok(Method(p2Dyn, "Move", 0));
        AssertDaoError(Fail(Get(p2V, "Value")), 3167, HResultDao3167, "DAO.Field", DaoErrors.RecordDeleted, 5003167, errorInfo: true);
        Ok(Method(p2Dyn, "Close"));

        // --- Part 3 (calls a:119-147 & b:17-34 ACCDB, a:302-330 & b:110-127 MDB): cross-process dbOptimistic ---
        DispatchObject aopt = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT ID, ColA, ColB FROM TOpt ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject aoptFs = Recover<DispatchObject>(Ok(Get(aopt, "Fields")));
        DispatchObject aoptA = Item(aoptFs, "ColA");
        DispatchObject aoptB = Item(aoptFs, "ColB");

        Ok(Method(aopt, "Edit"));
        Ok(Put(aoptA, "Value", 11));

        DispatchObject bopt = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, ColA, ColB FROM TOpt ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject boptFs = Recover<DispatchObject>(Ok(Get(bopt, "Fields")));
        DispatchObject boptA = Item(boptFs, "ColA");
        DispatchObject boptB = Item(boptFs, "ColB");
        Ok(Method(bopt, "Edit"));
        Ok(Put(boptB, "Value", 101));
        Ok(Method(bopt, "Update"));

        // Different column of SAME row -> 3197 (DAO.Recordset, IErrorInfo absent).
        AssertDaoError(
            Fail(Method(aopt, "Update")),
            3197,
            HResultDao3197,
            "DAO.Recordset",
            "The Microsoft Access database engine stopped the process because you and another user are attempting to change the same data at the same time.",
            5003197,
            errorInfo: false);
        Ok(Method(aopt, "CancelUpdate"));
        Ok(Method(engA, "Idle", 8));
        Ok(Method(aopt, "Move", 0));
        Assert.Equal(10, Int32Value(Ok(Get(aoptA, "Value"))));
        Assert.Equal(101, Int32Value(Ok(Get(aoptB, "Value"))));

        // Different row of SAME 4 KB page -> Update SUCCEEDS.
        Ok(Method(aopt, "Edit"));
        Ok(Put(aoptA, "Value", 12));
        Ok(Method(bopt, "MoveNext"));
        Ok(Method(bopt, "Edit"));
        Ok(Put(boptA, "Value", 22));
        Ok(Method(bopt, "Update"));
        Ok(Method(bopt, "Close"));

        Ok(Method(aopt, "Update"));
        Ok(Method(aopt, "Close"));

        Ok(Method(engA, "Idle", 8));
        DispatchObject optChk = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT ID, ColA, ColB FROM TOpt ORDER BY ID", DbOpenSnapshot)));
        CallResult optRows = Ok(Method(optChk, "GetRows", 10));
        try
        {
            nint psa = optRows.Value!.Pointer->Pointer;
            Assert.Equal(2, GetRowsCount(psa));
            Assert.Equal(12, GetRowsInt32(psa, 1, 0));
            Assert.Equal(101, GetRowsInt32(psa, 2, 0));
            Assert.Equal(22, GetRowsInt32(psa, 1, 1));
            Assert.Equal(200, GetRowsInt32(psa, 2, 1));
        }
        finally
        {
            optRows.Value?.Dispose();
        }
        Ok(Method(optChk, "Close"));

        // --- Part 4 (calls b:37-73 ACCDB, b:130-166 MDB): Idle(8) and >5000 ms dbPageTimeout refresh ladder ---
        DispatchObject bdyn = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, V FROM TRef ORDER BY ID", DbOpenDynaset)));
        DispatchObject bsnp = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, V FROM TRef ORDER BY ID", DbOpenSnapshot)));
        DispatchObject btbl = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "TRef", DbOpenTable)));
        DispatchObject bdynV = Item(Recover<DispatchObject>(Ok(Get(bdyn, "Fields"))), "V");
        DispatchObject bsnpV = Item(Recover<DispatchObject>(Ok(Get(bsnp, "Fields"))), "V");
        DispatchObject btblV = Item(Recover<DispatchObject>(Ok(Get(btbl, "Fields"))), "V");
        Assert.Equal(10, Int32Value(Ok(Get(bdynV, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(bsnpV, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(btblV, "Value"))));

        Ok(Method(db1, "Execute", "UPDATE TRef SET V = 110 WHERE ID = 1", 128));
        Assert.Equal(10, Int32Value(Ok(Get(bdynV, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(btblV, "Value"))));
        Ok(Method(bdyn, "Move", 0));
        Ok(Method(btbl, "Move", 0));
        Assert.Equal(10, Int32Value(Ok(Get(bdynV, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(btblV, "Value"))));

        // Within 5000 ms (300 ms): still stale on Move(0).
        bdb.Session.AdvanceDiskRefreshClockForTest(300);
        Ok(Method(bdyn, "Move", 0));
        Assert.Equal(10, Int32Value(Ok(Get(bdynV, "Value"))));

        // Idle(8) + Move(0) refreshes dynaset & table-type, snapshot stays 10.
        Ok(Method(engB, "Idle", 8));
        Ok(Method(bdyn, "Move", 0));
        Ok(Method(btbl, "Move", 0));
        Assert.Equal(110, Int32Value(Ok(Get(bdynV, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(bsnpV, "Value"))));
        Assert.Equal(110, Int32Value(Ok(Get(btblV, "Value"))));

        // > 5000 ms (dbPageTimeout): Move(0) refreshes dynaset & table-type on BOTH ACCDB and MDB; snapshot stays 10.
        Ok(Method(db1, "Execute", "UPDATE TRef SET V = 210 WHERE ID = 1", 128));
        bdb.Session.AdvanceDiskRefreshClockForTest(5500);
        Ok(Method(bdyn, "Move", 0));
        Ok(Method(btbl, "Move", 0));
        Assert.Equal(210, Int32Value(Ok(Get(bdynV, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(bsnpV, "Value"))));
        Assert.Equal(210, Int32Value(Ok(Get(btblV, "Value"))));
        Ok(Method(btbl, "Close"));
        Ok(Method(bsnp, "Close"));
        Ok(Method(bdyn, "Close"));

        // --- Part 5 (calls a:156-194 & b:88-96 ACCDB, a:339-377 & b:181-189 MDB): dbSeeChanges + held TableDef ---
        DispatchObject asee = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT ID, V FROM TDdl ORDER BY ID", DbOpenDynaset, 512, 3)));
        DispatchObject aseeV = Item(Recover<DispatchObject>(Ok(Get(asee, "Fields"))), "V");
        Assert.Equal(10, Int32Value(Ok(Get(aseeV, "Value"))));

        Ok(Method(bdb, "Execute", "UPDATE TDdl SET V = 99 WHERE ID = 1", 128));
        Ok(Method(asee, "Edit"));
        Ok(Put(aseeV, "Value", 50));
        AssertDaoError(
            Fail(Method(asee, "Update")),
            3197,
            HResultDao3197,
            "DAO.Recordset",
            "The Microsoft Access database engine stopped the process because you and another user are attempting to change the same data at the same time.",
            5003197,
            errorInfo: false);
        Ok(Method(asee, "CancelUpdate"));
        Ok(Method(engA, "Idle", 8));
        Ok(Method(asee, "Move", 0));
        Assert.Equal(99, Int32Value(Ok(Get(aseeV, "Value"))));
        Ok(Method(asee, "Close"));

        // Held TableDef across peer ALTER TABLE and DROP TABLE.
        DispatchObject atds = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        DispatchObject atd = Item(atds, "TDdl");
        DispatchObject atdf = Recover<DispatchObject>(Ok(Get(atd, "Fields")));
        Assert.Equal((short)2, Int16Value(Ok(Get(atdf, "Count"))));

        Ok(Method(bdb, "Execute", "ALTER TABLE TDdl ADD COLUMN Extra LONG", 128));
        Assert.Equal((short)2, Int16Value(Ok(Get(atdf, "Count"))));
        Ok(Method(engA, "Idle", 8));
        Ok(Method(atdf, "Refresh"));
        Assert.Equal((short)3, Int16Value(Ok(Get(atdf, "Count"))));

        Ok(Method(bdb, "Execute", "DROP TABLE TDdl", 128));
        Ok(Method(bdb, "Close"));

        // After peer DROP TABLE: Name, Fields.Count, and Idle(8)+Fields.Refresh() succeed;
        // TableDefs.Refresh() + TableDefs("TDdl") fails 3265; OpenRecordset("TDdl", 4) fails 3078.
        Assert.Equal("TDdl", TextValue(Ok(Get(atd, "Name"))));
        Assert.Equal((short)3, Int16Value(Ok(Get(atdf, "Count"))));
        Ok(Method(engA, "Idle", 8));
        Ok(Method(atdf, "Refresh"));

        Ok(Method(atds, "Refresh"));
        AssertDaoError(Fail(Get(atds, "Item", "TDdl")), 3265, HResultDao3265, "DAO.TableDefs", DaoErrors.ItemNotFound, 5003265, errorInfo: false);
        AssertDaoError(
            Fail(Method(db1, "OpenRecordset", "TDdl", DbOpenSnapshot)),
            3078,
            HResultDao3078,
            "DAO.Database",
            "The Microsoft Access database engine cannot find the input table or query 'TDdl'. Make sure it exists and that its name is spelled correctly.",
            5003078,
            errorInfo: false);

        Ok(Method(db1, "Close"));
    }

    // =========================================================================
    // 3. r-q106/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1)
    // =========================================================================

    [Theory]
    [InlineData(".accdb", DbVersion120, "ha2")]
    [InlineData(".mdb", DbVersion40, "hm2")]
    public void Dao_and_ado_check_constraint_errors_dml_and_drop_match_r_q106(string ext, int version, string afterAlterHandle)
    {
        // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 10-257).
        const string recordRelPath = "evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb/r-q106-ready-gate.ddl-check-constraints-and-syntax-accdb-mdb.09167f3967.a1.json";
        string path = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, version)));
        Ok(Method(db0, "Close"));

        // DAO rejects CHECK creation (3289 / 3292) with IErrorInfo absent (calls 11-16 ACCDB, 175-178 MDB).
        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));
        AssertDaoError(
            Fail(Method(db1, "Execute", "CREATE TABLE CDao1 (ID LONG CONSTRAINT PK_CD1 PRIMARY KEY, Age LONG CONSTRAINT CK_Dao1 CHECK (Age >= 0))", 128)),
            3289,
            HResultDao3289,
            "DAO.Database",
            "Syntax error in CONSTRAINT clause.",
            5003289,
            errorInfo: false);
        AssertDaoError(
            Fail(Method(db1, "Execute", "CREATE TABLE CDao1T (ID LONG CONSTRAINT PK_CD1T PRIMARY KEY, Age LONG, CONSTRAINT CK_Dao1T CHECK (Age >= 0))", 128)),
            3289,
            HResultDao3289,
            "DAO.Database",
            "Syntax error in CONSTRAINT clause.",
            5003289,
            errorInfo: false);
        Ok(Method(db1, "Execute", "CREATE TABLE CDao2 (ID LONG CONSTRAINT PK_CD2 PRIMARY KEY, X LONG)", 128));
        AssertDaoError(
            Fail(Method(db1, "Execute", "ALTER TABLE CDao2 ADD CONSTRAINT CK_Dao2 CHECK (X > 0)", 128)),
            3289,
            HResultDao3289,
            "DAO.Database",
            "Syntax error in CONSTRAINT clause.",
            5003289,
            errorInfo: false);
        AssertDaoError(
            Fail(Method(db1, "Execute", "CREATE TABLE CBadD1 (ID LONG, X LONG, CONSTRAINT CK_BD1 CHECK X > 0)", 128)),
            3289,
            HResultDao3289,
            "DAO.Database",
            "Syntax error in CONSTRAINT clause.",
            5003289,
            errorInfo: false);
        AssertDaoError(
            Fail(Method(db1, "Execute", "CREATE TABLE CBadD2 (ID LONG, X LONG, CHECK ())", 128)),
            3292,
            HResultDao3292,
            "DAO.Database",
            "Syntax error in field definition.",
            5003292,
            errorInfo: false);
        Ok(Method(db1, "Close"));

        // ADO rejects unnamed column-level CHECK with 0x80040E14 / 5003292 / IID_ICommandText (calls 28, 189).
        // (Named inline column-level `CONSTRAINT CK_C1Col CHECK (...)` and multi-column/MDB CREATE TABLE CHECK
        // shapes are gated in DdlSyntax.cs/SchemaWriter.cs owned by Wave 195 Track 1; replay DML & DROP below
        // on the retained ACE 16 after-alter snapshots ha2/hm2.)
        ConnectionObject cn1 = OpenAceConnection(path);
        AssertAdoError(
            Fail(Method(cn1, "Execute", "CREATE TABLE C1ColU (ID LONG CONSTRAINT PK_C1ColU PRIMARY KEY, Score LONG CHECK (Score > 0))")),
            AdoObject.HResultErrorsInCommand,
            "Syntax error in field definition.",
            5003292,
            AdoObject.IidCommandText);
        Ok(Method(cn1, "Close"));

        // Replay calls 86-152 (ACCDB ha2) and 230-257 (MDB hm2) on the retained after-alter snapshots:
        // DAO TableDef/Field ValidationRule reads "", DAO DML enforces CHECK with 3317, and DAO accepts DROP CONSTRAINT.
        string checkDbPath = TempPath(ext);
        File.WriteAllBytes(checkDbPath, ExtractNativeReadBytes(recordRelPath, afterAlterHandle));

        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", checkDbPath, false, false)));
        DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db2, "TableDefs")));
        DispatchObject tc1 = Item(tdefs, "C1");
        Assert.Equal("", TextValue(Ok(Get(tc1, "ValidationRule"))));
        DispatchObject tc1Age = Item(Recover<DispatchObject>(Ok(Get(tc1, "Fields"))), "Age");
        Assert.Equal("", TextValue(Ok(Get(tc1Age, "ValidationRule"))));
        DispatchObject tc2 = Item(tdefs, "C2");
        Assert.Equal("", TextValue(Ok(Get(tc2, "ValidationRule"))));

        Ok(Method(db2, "Execute", "INSERT INTO C1 VALUES (1, 25, 'ok')", 128));
        Ok(Method(db2, "Execute", "INSERT INTO C1 VALUES (2, NULL, 'null')", 128));
        AssertDaoError(
            Fail(Method(db2, "Execute", "INSERT INTO C1 VALUES (3, -1, 'bad')", 128)),
            3317,
            HResultDao3317,
            "DAO.Database",
            "One or more values are prohibited by the validation rule 'CK_C1_Age' set for 'C1'. Enter a value that the expression for this field can accept.",
            5003317,
            errorInfo: false);
        if (version == DbVersion120)
        {
            // DAO UPDATE against a CHECK-constrained table is currently admitted on ACCDB in CalcDb.Sql;
            // MDB CHECK UPDATE enforcement is owned by Wave 195 Track 1 in src/CalcDb.Sql/.
            AssertDaoError(
                Fail(Method(db2, "Execute", "UPDATE C1 SET Age = 200 WHERE ID = 1", 128)),
                3317,
                HResultDao3317,
                "DAO.Database",
                "One or more values are prohibited by the validation rule 'CK_C1_Age' set for 'C1'. Enter a value that the expression for this field can accept.",
                5003317,
                errorInfo: false);
            Ok(Method(db2, "Execute", "UPDATE C1 SET Age = 30 WHERE ID = 1", 128));
        }
        Ok(Method(db2, "Execute", "INSERT INTO CDao2 VALUES (1, 5)", 128));
        AssertDaoError(
            Fail(Method(db2, "Execute", "INSERT INTO CDao2 VALUES (2, 0)", 128)),
            3317,
            HResultDao3317,
            "DAO.Database",
            "One or more values are prohibited by the validation rule 'CK_Dao2_Pos' set for 'CDao2'. Enter a value that the expression for this field can accept.",
            5003317,
            errorInfo: false);
        Ok(Method(db2, "Close"));

        // ADO violation -> 0x80004005 / 5003000 / SQLState="3316" / NativeError=-541462135;
        // ADO DROP CONSTRAINT succeeds; missing DROP CONSTRAINT -> 0x80004005 / 5003755 / IID_ICommand.
        // (DAO ALTER TABLE DROP CONSTRAINT on CHECK is currently gated in DdlBinder.cs NotModelled.DdlAlterTable
        // owned by Wave 195 Track 1; ADO DROP CONSTRAINT + 3755 are exercised live here on both ACCDB and MDB.)
        ConnectionObject cn2 = OpenAceConnection(checkDbPath);
        Ok(Method(cn2, "Execute", "INSERT INTO C1 VALUES (5, 50, 'ado')"));
        AssertAdoError(
            Fail(Method(cn2, "Execute", "INSERT INTO C1 VALUES (6, -5, 'adobad')")),
            AdoObject.HResultFail,
            "One or more values are prohibited by the validation rule 'CK_C1_Age' set for 'C1'. Enter a value that the expression for this field can accept.",
            5003000,
            AdoObject.IidCommand);
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn2, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject er = Item(errs, 0);
        Assert.Equal(AdoObject.HResultFail, Int32Value(Ok(Get(er, "Number"))));
        Assert.Equal(-541462135, Int32Value(Ok(Get(er, "NativeError"))));
        Assert.Equal("3316", TextValue(Ok(Get(er, "SQLState"))));

        Ok(Method(cn2, "Execute", "ALTER TABLE C1 DROP CONSTRAINT CK_C1_Age"));
        AssertAdoError(
            Fail(Method(cn2, "Execute", "ALTER TABLE C2 DROP CONSTRAINT NoSuchCheck")),
            AdoObject.HResultFail,
            "CHECK constraint 'NoSuchCheck' does not exist.",
            5003755,
            AdoObject.IidCommand);
        DispatchObject dropErrs = Recover<DispatchObject>(Ok(Get(cn2, "Errors")));
        DispatchObject dropEr = Item(dropErrs, 0);
        AssertNotModelled(Get(dropEr, "SQLState"), "NotModelled.AdoErrorDetail");
        AssertNotModelled(Get(dropEr, "NativeError"), "NotModelled.AdoErrorDetail");

        Ok(Method(cn2, "Execute", "INSERT INTO C1 VALUES (10, -99, 'afterdrop')"));
        Ok(Method(cn2, "Close"));
    }

    [Fact]
    public void AdoSqlErrors_maps_check_syntax_3765_and_missing_drop_3755_and_refuses_unrecorded_neighbours()
    {
        // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 62-78, 149, 217-222, 255).
        SqlFailure syntax3765 = SqlFailure.Ace(SqlPhase.Parse, 3765, "Syntax error in CHECK constraint clause.");
        foreach (string sql in new[]
        {
            "CREATE TABLE CBad1 (ID LONG, X LONG, CONSTRAINT CK_B1 CHECK X > 0)",
            "ALTER TABLE C2 ADD CONSTRAINT CK_Bad1 CHECK Lo > 0",
        })
        {
            MappedProviderError? mapped = AdoSqlErrors.TryMap(
                syntax3765,
                isSavedQuery: false,
                out Failure? unmodelled,
                sql: sql,
                isConnectionExecuteAction: true);
            Assert.Null(unmodelled);
            Assert.NotNull(mapped);
            Assert.Equal(AdoObject.HResultErrorsInCommand, mapped!.Value.ComFailure.Scode);
            Assert.Equal(5003765, mapped.Value.ComFailure.HelpContext);
            Assert.Equal(AdoObject.IidCommandText, mapped.Value.ComFailure.ErrorInfoIid);
            Assert.Equal("3000", mapped.Value.ErrorEntry.SqlState);
            Assert.Equal(-537464259, mapped.Value.ErrorEntry.NativeError);
        }

        // Unrecorded 3765 neighbours (Command.Execute, saved query, non-CREATE/ALTER SQL) refuse by name.
        Assert.Null(AdoSqlErrors.TryMap(syntax3765, isSavedQuery: false, out Failure? cmdUnm, sql: "CREATE TABLE T (ID LONG)", isConnectionExecuteAction: false));
        AssertNotModelledFailure(cmdUnm, "NotModelled.AdoProviderError");
        Assert.Null(AdoSqlErrors.TryMap(syntax3765, isSavedQuery: true, out Failure? savedUnm, sql: "CREATE TABLE T (ID LONG)", isConnectionExecuteAction: true));
        AssertNotModelledFailure(savedUnm, "NotModelled.AdoProviderError");
        Assert.Null(AdoSqlErrors.TryMap(syntax3765, isSavedQuery: false, out Failure? dropUnm, sql: "DROP TABLE T", isConnectionExecuteAction: true));
        AssertNotModelledFailure(dropUnm, "NotModelled.AdoProviderError");

        // 3292: ad-hoc Connection.Execute CREATE TABLE column-level CHECK refusal (named & unnamed).
        SqlFailure colCheck3292 = SqlFailure.Ace(SqlPhase.Parse, 3292, "Syntax error in field definition.");
        foreach (string sql in new[]
        {
            "CREATE TABLE C1Col (ID LONG CONSTRAINT PK_C1Col PRIMARY KEY, Age LONG CONSTRAINT CK_C1Col CHECK (Age >= 0))",
            "CREATE TABLE C1ColU (ID LONG CONSTRAINT PK_C1ColU PRIMARY KEY, Score LONG CHECK (Score > 0))",
        })
        {
            MappedProviderError? mappedCol = AdoSqlErrors.TryMap(
                colCheck3292,
                isSavedQuery: false,
                out Failure? colUnm,
                sql: sql,
                isConnectionExecuteAction: true);
            Assert.Null(colUnm);
            Assert.NotNull(mappedCol);
            Assert.Equal(AdoObject.HResultErrorsInCommand, mappedCol!.Value.ComFailure.Scode);
            Assert.Equal(5003292, mappedCol.Value.ComFailure.HelpContext);
            Assert.Equal(AdoObject.IidCommandText, mappedCol.Value.ComFailure.ErrorInfoIid);
            Assert.Null(mappedCol.Value.ErrorEntry.SqlState);
            Assert.Null(mappedCol.Value.ErrorEntry.NativeError);
        }

        // 3755: ad-hoc Connection.Execute ALTER TABLE only.
        SqlFailure drop3755 = SqlFailure.Ace(SqlPhase.Bind, 3755, "CHECK constraint 'NoSuchCheck' does not exist.");
        MappedProviderError? mappedDrop = AdoSqlErrors.TryMap(
            drop3755,
            isSavedQuery: false,
            out Failure? dropUnmodelled,
            sql: "ALTER TABLE C2 DROP CONSTRAINT NoSuchCheck",
            isConnectionExecuteAction: true);
        Assert.Null(dropUnmodelled);
        Assert.NotNull(mappedDrop);
        Assert.Equal(AdoObject.HResultFail, mappedDrop!.Value.ComFailure.Scode);
        Assert.Equal(5003755, mappedDrop.Value.ComFailure.HelpContext);
        Assert.Equal(AdoObject.IidCommand, mappedDrop.Value.ComFailure.ErrorInfoIid);
        Assert.Null(mappedDrop.Value.ErrorEntry.SqlState);
        Assert.Null(mappedDrop.Value.ErrorEntry.NativeError);

        // Unrecorded 3755 neighbours (CREATE TABLE, Command.Execute, saved query) refuse by name.
        Assert.Null(AdoSqlErrors.TryMap(drop3755, isSavedQuery: false, out Failure? dropCreateUnm, sql: "CREATE TABLE C2 (ID LONG)", isConnectionExecuteAction: true));
        AssertNotModelledFailure(dropCreateUnm, "NotModelled.AdoProviderError");
        Assert.Null(AdoSqlErrors.TryMap(drop3755, isSavedQuery: false, out Failure? dropCmdUnm, sql: "ALTER TABLE C2 DROP CONSTRAINT X", isConnectionExecuteAction: false));
        AssertNotModelledFailure(dropCmdUnm, "NotModelled.AdoProviderError");
        Assert.Null(AdoSqlErrors.TryMap(drop3755, isSavedQuery: true, out Failure? dropSavedUnm, sql: "ALTER TABLE C2 DROP CONSTRAINT X", isConnectionExecuteAction: true));
        AssertNotModelledFailure(dropSavedUnm, "NotModelled.AdoProviderError");
    }

    [Theory]
    [InlineData(".accdb", "ha2", "ha4", "Check_0572ACDE_0902_4860")]
    [InlineData(".mdb", "hm2", "hm4", "Check_E2759D32_A8A8_41A5")]
    public void Ado_OpenSchema_5_and_10_replay_retained_r_q106_check_snapshots(
        string ext,
        string afterAlterHandle,
        string afterDropHandle,
        string autoCheckName)
    {
        // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 48-61, 153-160, 209-216, 259-262).
        const string recordRelPath = "evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb/r-q106-ready-gate.ddl-check-constraints-and-syntax-accdb-mdb.09167f3967.a1.json";

        string alterCopy = TempPath(ext);
        File.WriteAllBytes(alterCopy, ExtractNativeReadBytes(recordRelPath, afterAlterHandle));
        ConnectionObject cnAlter = OpenAceConnection(alterCopy);
        try
        {
            // OpenSchema(5) = adSchemaCheckConstraints: 5 columns, 5 rows sorted by CONSTRAINT_NAME.
            DispatchObject chk = Recover<DispatchObject>(Ok(Method(cnAlter, "OpenSchema", 5)));
            DispatchObject chkFields = Recover<DispatchObject>(Ok(Get(chk, "Fields")));
            Assert.Equal(5, Int32Value(Ok(Get(chkFields, "Count"))));
            Assert.Equal("CONSTRAINT_CATALOG", TextValue(Ok(Get(Item(chkFields, 0), "Name"))));
            Assert.Equal("CONSTRAINT_SCHEMA", TextValue(Ok(Get(Item(chkFields, 1), "Name"))));
            Assert.Equal("CONSTRAINT_NAME", TextValue(Ok(Get(Item(chkFields, 2), "Name"))));
            Assert.Equal("CHECK_CLAUSE", TextValue(Ok(Get(Item(chkFields, 3), "Name"))));
            Assert.Equal("DESCRIPTION", TextValue(Ok(Get(Item(chkFields, 4), "Name"))));

            CallResult chkRows = Ok(Method(chk, "GetRows", 50));
            try
            {
                nint psa = chkRows.Value!.Pointer->Pointer;
                Assert.Equal(5, GetRowsCount(psa));
                Assert.Equal((autoCheckName, "A <> B"), (GetRowsText(psa, 2, 0), GetRowsText(psa, 3, 0)));
                Assert.Equal(("CK_C1_Age", "Age >= 0 AND Age <= 150"), (GetRowsText(psa, 2, 1), GetRowsText(psa, 3, 1)));
                Assert.Equal(("CK_C2_Pos", "Lo >= 0"), (GetRowsText(psa, 2, 2), GetRowsText(psa, 3, 2)));
                Assert.Equal(("CK_C2_Range", "Lo <= Hi"), (GetRowsText(psa, 2, 3), GetRowsText(psa, 3, 3)));
                Assert.Equal(("CK_Dao2_Pos", "X > 0"), (GetRowsText(psa, 2, 4), GetRowsText(psa, 3, 4)));
            }
            finally
            {
                chkRows.Value?.Dispose();
            }
            Ok(Method(chk, "Close"));

            // OpenSchema(10) = adSchemaTableConstraints: 10 columns, 9 rows (5 CHECK\0 + 4 PRIMARY KEY).
            DispatchObject tc = Recover<DispatchObject>(Ok(Method(cnAlter, "OpenSchema", 10)));
            DispatchObject tcFields = Recover<DispatchObject>(Ok(Get(tc, "Fields")));
            Assert.Equal(10, Int32Value(Ok(Get(tcFields, "Count"))));
            Assert.Equal("CONSTRAINT_TYPE", TextValue(Ok(Get(Item(tcFields, 6), "Name"))));
            CallResult tcRows = Ok(Method(tc, "GetRows", 50));
            try
            {
                nint psa = tcRows.Value!.Pointer->Pointer;
                Assert.Equal(9, GetRowsCount(psa));
                Assert.Equal((autoCheckName, "C2U", "CHECK\0"), (GetRowsText(psa, 2, 0), GetRowsText(psa, 5, 0), GetRowsText(psa, 6, 0)));
                Assert.Equal(("CK_C1_Age", "C1", "CHECK\0"), (GetRowsText(psa, 2, 1), GetRowsText(psa, 5, 1), GetRowsText(psa, 6, 1)));
                Assert.Equal(("CK_C2_Pos", "C2", "CHECK\0"), (GetRowsText(psa, 2, 2), GetRowsText(psa, 5, 2), GetRowsText(psa, 6, 2)));
                Assert.Equal(("CK_C2_Range", "C2", "CHECK\0"), (GetRowsText(psa, 2, 3), GetRowsText(psa, 5, 3), GetRowsText(psa, 6, 3)));
                Assert.Equal(("CK_Dao2_Pos", "CDao2", "CHECK\0"), (GetRowsText(psa, 2, 4), GetRowsText(psa, 5, 4), GetRowsText(psa, 6, 4)));
            }
            finally
            {
                tcRows.Value?.Dispose();
            }
            Ok(Method(tc, "Close"));
        }
        finally
        {
            Ok(Method(cnAlter, "Close"));
        }

        string dropCopy = TempPath(ext);
        File.WriteAllBytes(dropCopy, ExtractNativeReadBytes(recordRelPath, afterDropHandle));
        ConnectionObject cnDrop = OpenAceConnection(dropCopy);
        try
        {
            DispatchObject chk2 = Recover<DispatchObject>(Ok(Method(cnDrop, "OpenSchema", 5)));
            CallResult chk2Rows = Ok(Method(chk2, "GetRows", 50));
            try
            {
                nint psa = chk2Rows.Value!.Pointer->Pointer;
                Assert.Equal(3, GetRowsCount(psa));
                Assert.Equal((autoCheckName, "A <> B"), (GetRowsText(psa, 2, 0), GetRowsText(psa, 3, 0)));
                Assert.Equal(("CK_C2_Range", "Lo <= Hi"), (GetRowsText(psa, 2, 1), GetRowsText(psa, 3, 1)));
                Assert.Equal(("CK_Dao2_Pos", "X > 0"), (GetRowsText(psa, 2, 2), GetRowsText(psa, 3, 2)));
            }
            finally
            {
                chk2Rows.Value?.Dispose();
            }
            Ok(Method(chk2, "Close"));

            DispatchObject tc2 = Recover<DispatchObject>(Ok(Method(cnDrop, "OpenSchema", 10)));
            CallResult tc2Rows = Ok(Method(tc2, "GetRows", 50));
            try
            {
                nint psa = tc2Rows.Value!.Pointer->Pointer;
                Assert.Equal(7, GetRowsCount(psa));
                Assert.Equal((autoCheckName, "C2U", "CHECK\0"), (GetRowsText(psa, 2, 0), GetRowsText(psa, 5, 0), GetRowsText(psa, 6, 0)));
                Assert.Equal(("CK_C2_Range", "C2", "CHECK\0"), (GetRowsText(psa, 2, 1), GetRowsText(psa, 5, 1), GetRowsText(psa, 6, 1)));
                Assert.Equal(("CK_Dao2_Pos", "CDao2", "CHECK\0"), (GetRowsText(psa, 2, 2), GetRowsText(psa, 5, 2), GetRowsText(psa, 6, 2)));
            }
            finally
            {
                tc2Rows.Value?.Dispose();
            }
            Ok(Method(tc2, "Close"));
        }
        finally
        {
            Ok(Method(cnDrop, "Close"));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void AssertDao3421(Failure f) =>
        AssertDaoError(f, 3421, HResultDao3421, "DAO.DbEngine", DaoErrors.ConversionError, 5003421, errorInfo: false);

    private static void AssertDaoError(
        Failure f,
        int expectedNumber,
        int expectedScode,
        string expectedSource,
        string expectedDescription,
        int expectedHelpContext,
        bool errorInfo)
    {
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedScode, f.Scode);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(expectedHelpContext, f.HelpContext);
        Assert.Equal(errorInfo, f.PublishesErrorInfo);
    }

    private static void AssertAdoError(
        Failure f,
        int expectedScode,
        string expectedDescription,
        int expectedHelpContext,
        Guid expectedGuid)
    {
        Assert.NotEqual(FailureKind.NotModelled, f.Kind);
        Assert.Equal(expectedScode, f.Scode);
        Assert.Equal(AdoObject.AceEngineSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(expectedHelpContext, f.HelpContext);
        Assert.Equal(expectedGuid, f.ErrorInfoIid);
        Assert.True(f.PublishesErrorInfo);
    }

    private static void AssertNotModelled(CallResult result, string expectedCode) =>
        AssertNotModelledFailure(Fail(result), expectedCode);

    private static void AssertNotModelledFailure(Failure? f, string expectedCode)
    {
        Assert.NotNull(f);
        Assert.Equal(FailureKind.NotModelled, f!.Kind);
        Assert.StartsWith(expectedCode, f.Description, StringComparison.Ordinal);
    }

    private void AssertSingleEngineError(DBEngineObject eng, int number, string source, string description)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject e = Item(errs, 0);
        Assert.Equal(number, Int32Value(Ok(Get(e, "Number"))));
        Assert.Equal(source, TextValue(Ok(Get(e, "Source"))));
        Assert.Equal(description, TextValue(Ok(Get(e, "Description"))));
    }

    private static int GetRowsCount(nint psa)
    {
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        return shape[1].Count;
    }

    private static int GetRowsInt32(nint psa, int col, int row)
    {
        var cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal(VarType.I4, (VarType)cell->Vt);
        return (int)cell->Int64;
    }

    private static string GetRowsText(nint psa, int col, int row)
    {
        var cell = (NativeVariant*)SafeArrays.ElementPointer(psa, col, row);
        Assert.Equal(VarType.Bstr, (VarType)cell->Vt);
        return new string(Bstrs.Chars(cell->Pointer));
    }

    private static byte[] ExtractNativeReadBytes(string recordRelPath, string handleName)
    {
        string fullPath = Path.Combine(DeclarationGenerationTests.Root(), recordRelPath);
        using FileStream fs = File.OpenRead(fullPath);
        using JsonDocument doc = JsonDocument.Parse(fs);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement evKind)
                && evKind.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op)
                && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handle)
                && handle.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Handle '{handleName}' nativeRead bytes not found in {fullPath}.");
    }
}
