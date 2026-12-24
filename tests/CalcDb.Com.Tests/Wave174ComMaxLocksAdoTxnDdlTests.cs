using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Runtime.InteropServices;

namespace CalcDb.Com.Tests;

/// <summary>
/// End-to-end managed COM tests for Wave 174 Track 2:
/// <list type="bullet">
/// <item><c>DBEngine.SetOption(dbMaxLocksPerFile=62, ...)</c> propagation into <c>TransactionCoordinator.MaxLocksPerFile</c>
/// on open and newly created Workspaces, depth-0 partial autocommit before DAO 3035, and depth-1 statement-only rollback
/// (<c>R-LOCK-1</c>, <c>W-08</c>; <c>evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb</c>
/// <c>53113f13f1.a1</c>, <c>evidence/r-txn-1b/implicit-exhaustion-failonerror</c>,
/// <c>evidence/r-txn-1b/implicit-exhaustion-nofail</c>, and <c>evidence/r-txn-1/exhaust-locks-commit</c>).</item>
/// <item>ADO client static <c>(3, 3, 1)</c> <c>Recordset.Requery()</c> and invalidated <c>Field.Value</c> (<c>0x800A0D5C</c>)
/// preserving prior provider errors in <c>Connection.Errors</c> (<c>R-ADO-1</c>, <c>R-OLEDB-1</c>, <c>W-09</c>;
/// <c>evidence/r-oledb-odbc/update-others-visible</c> <c>dd3de677e8.a1</c> calls 1–167).</item>
/// <item>ADO depth-1 <c>BeginTrans</c> <c>Connection.OpenSchema(20)</c> visibility for transactional <c>CREATE TABLE</c>
/// plus refusal guard for ADO depth-1 <c>ALTER TABLE ADD COLUMN</c> (<c>evidence/r-oledb-odbc/txn-ddl-rollback</c>
/// <c>a6ef84f627.a1</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave174ComMaxLocksAdoTxnDdlTests : ComManagedTestBase
{
    private const string RTxn1bMainSha = "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb";
    private const string RTxn1aAccdbSha = "f7231a9c03dc37d275873d9e37b12b27b272064cb4e81c5bd82f05b3d64faa0b";
    private const string ROledbOdbcAccdbSha = "db670a316a8bb69b6827d8670b76c3881f47a3b61d8399c2a320fddcf3301e40";
    private const string ROledbOdbcV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";

    // =========================================================================
    // 1. DBEngine.SetOption(62, val) -> TransactionCoordinator.MaxLocksPerFile
    // =========================================================================

    [Theory]
    [InlineData(128)]
    [InlineData(0)]
    public void R_txn_1b_implicit_exhaustion_commits_510_rows_via_dao_com(int options)
    {
        // evidence/r-txn-1b/implicit-exhaustion-failonerror (options=128) and
        // evidence/r-txn-1b/implicit-exhaustion-nofail (options=0):
        // SetOption(62, 5) -> UPDATE Big SET V = V + 1 commits 510 rows across 2 data pages (3 + 2 <= 5),
        // then fails DAO 3035 ("System resource exceeded.", HelpFile=null, HelpContext=-1, no IErrorInfo, RecordsAffected=0).
        string path = CopyFixture(RTxn1bMainSha, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        Ok(Method(eng, "SetOption", 62, 5));

        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        Failure fail = Fail(options == 0
            ? Method(db, "Execute", "UPDATE Big SET V = V + 1")
            : Method(db, "Execute", "UPDATE Big SET V = V + 1", options));
        AssertDaoFailureExact(fail, 3035, "DAO.Database", "System resource exceeded.", null, -1, publishesErrorInfo: false);
        Assert.Equal(0, Int32Value(Ok(Get(db, "RecordsAffected"))));
        AssertEngineTopError(eng, 3035, "DAO.Database");

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT COUNT(*) AS Cnt, SUM(V) AS Tot FROM Big", DbOpenSnapshot)));
        object?[,] rows = ReadGetRows(Ok(Method(rs, "GetRows", 2)));
        Assert.Equal(512, rows[0, 0]);
        Assert.Equal(510.0, Convert.ToDouble(rows[1, 0]));
        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));

        // Re-open on a fresh handle to confirm the 510 rows persisted to disk.
        DatabaseObject dbv = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        DispatchObject rsv = Recover<DispatchObject>(Ok(Method(dbv, "OpenRecordset", "SELECT COUNT(*) AS Cnt, SUM(V) AS Tot FROM Big", DbOpenSnapshot)));
        object?[,] vrows = ReadGetRows(Ok(Method(rsv, "GetRows", 2)));
        Assert.Equal(512, vrows[0, 0]);
        Assert.Equal(510.0, Convert.ToDouble(vrows[1, 0]));
        Ok(Method(rsv, "Close"));
        Ok(Method(dbv, "Close"));
    }

    [Fact]
    public void R_txn_1_exhaust_locks_commit_rolls_back_only_failing_update_via_dao_com()
    {
        // evidence/r-txn-1/exhaust-locks-commit (9cb3f53f2b.a1 calls 5–44):
        // SetOption(62, 5) before OpenDatabase propagates to the default Workspace coordinator;
        // inside BeginTrans, 3 UPDATE T statements succeed, UPDATE Big fails 3035 rolling back ONLY Big,
        // and CommitTrans persists T (V = 101, 202, 303) while leaving Big untouched (SUM(V) = 0).
        string path = CopyFixture(RTxn1aAccdbSha, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        Ok(Method(eng, "SetOption", 62, 5));

        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(db, "Execute", "UPDATE T SET V = 101 WHERE ID = 1", 128));
        Ok(Method(db, "Execute", "UPDATE T SET V = 202 WHERE ID = 2", 128));
        Ok(Method(db, "Execute", "UPDATE T SET V = 303 WHERE ID = 3", 128));

        Failure failBig = Fail(Method(db, "Execute", "UPDATE Big SET V = V + 1", 128));
        AssertDaoFailureExact(failBig, 3035, "DAO.Database", "System resource exceeded.", null, -1, publishesErrorInfo: false);
        Assert.Equal(0, Int32Value(Ok(Get(db, "RecordsAffected"))));
        AssertEngineTopError(eng, 3035, "DAO.Database");

        // Before CommitTrans: T keeps its in-transaction edits while Big is unchanged.
        DispatchObject rt1 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT V FROM T WHERE ID <= 3 ORDER BY ID", DbOpenSnapshot)));
        object?[,] tBefore = ReadGetRows(Ok(Method(rt1, "GetRows", 5)));
        Assert.Equal(101, tBefore[0, 0]);
        Assert.Equal(202, tBefore[0, 1]);
        Assert.Equal(303, tBefore[0, 2]);
        Ok(Method(rt1, "Close"));

        DispatchObject rb1 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT COUNT(*), SUM(V) FROM Big", DbOpenSnapshot)));
        object?[,] bBefore = ReadGetRows(Ok(Method(rb1, "GetRows", 2)));
        Assert.Equal(1000, bBefore[0, 0]);
        Assert.Equal(0.0, Convert.ToDouble(bBefore[1, 0]));
        Ok(Method(rb1, "Close"));

        Ok(Method(ws, "CommitTrans"));

        // After CommitTrans: T updates persist; Big remains untouched.
        DispatchObject rt2 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT V FROM T WHERE ID <= 3 ORDER BY ID", DbOpenSnapshot)));
        object?[,] tAfter = ReadGetRows(Ok(Method(rt2, "GetRows", 5)));
        Assert.Equal(101, tAfter[0, 0]);
        Assert.Equal(202, tAfter[0, 1]);
        Assert.Equal(303, tAfter[0, 2]);
        Ok(Method(rt2, "Close"));

        DispatchObject rb2 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT COUNT(*), SUM(V) FROM Big", DbOpenSnapshot)));
        object?[,] bAfter = ReadGetRows(Ok(Method(rb2, "GetRows", 2)));
        Assert.Equal(1000, bAfter[0, 0]);
        Assert.Equal(0.0, Convert.ToDouble(bAfter[1, 0]));
        Ok(Method(rb2, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void SetOption62_propagates_to_newly_created_workspace_and_zero_restores_default()
    {
        // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 24, 132)
        // and evidence/r-q51-codecs-props-compact/setoption-matrix-accdb:
        // SetOption(62, 5) before CreateWorkspace propagates into the new Workspace's TransactionCoordinator;
        // SetOption(62, 0) restores ACE's default 9500 on live Workspaces so full UPDATE Big succeeds.
        string path = CopyFixture(RTxn1bMainSha, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        Ok(Method(eng, "SetOption", 62, 5));

        DispatchObject ws2 = Recover<DispatchObject>(Ok(Method(eng, "CreateWorkspace", "WsMaxLocks", "admin", "")));
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(ws2, "OpenDatabase", path, false, false)));

        Failure fail = Fail(Method(db2, "Execute", "UPDATE Big SET V = V + 1", 128));
        AssertDaoFailureExact(fail, 3035, "DAO.Database", "System resource exceeded.", null, -1, publishesErrorInfo: false);

        Ok(Method(eng, "SetOption", 62, 0));
        Ok(Method(db2, "Execute", "UPDATE Big SET V = V + 1", 128));
        Assert.Equal(512, Int32Value(Ok(Get(db2, "RecordsAffected"))));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "SELECT SUM(V) FROM Big", DbOpenSnapshot)));
        object?[,] rows = ReadGetRows(Ok(Method(rs, "GetRows", 2)));
        Assert.Equal(1022.0, Convert.ToDouble(rows[0, 0])); // 510 partial + 512 full
        Ok(Method(rs, "Close"));
        Ok(Method(db2, "Close"));
        Ok(Method(ws2, "Close"));
    }

    // =========================================================================
    // 2. r-oledb-odbc/update-others-visible (dd3de677e8.a1 calls 1–167)
    // =========================================================================

    [Fact]
    public void R_oledb_odbc_update_others_visible_client_static_requery_preserves_connection_errors_dd3de677e8()
    {
        // evidence/r-oledb-odbc/update-others-visible (dd3de677e8.a1 calls 1–167):
        // k1 (2,1,1), k2 (2,3,1), k3 (2,2,1), k4 (3,3,1) on Items:
        // - k1/k2/k3 UnderlyingValue & Resync(3,2) fail 0x800A0CB3 (ADODB.Field / ADODB.Recordset); Requery invalidates held Field (0x800A0D5C).
        // - k4 (client static 3,3,1) UnderlyingValue (#149) & Resync(3,2) (#153) fail 0x80004005 (Microsoft Cursor Engine,
        //   "Insufficient base table information for updating or refreshing.", NativeError=1006) populating cn.Errors.
        // - k4.Requery() (#156), invalidated k4t.Value() 0x800A0D5C (#158), row walk (#159), and k4.Close() (#162)
        //   all preserve cn.Errors so call #165 observes cn.Errors.Count == 1 with the NativeError 1006 entry intact.
        string path = CopyFixture(ROledbOdbcAccdbSha, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path);

        const string sql = "SELECT ID, Code, Txt FROM Items ORDER BY ID";

        // k1: server keyset read-only (2, 1, 1)
        AdoRecordsetObject k1 = CreateAdoRecordset();
        Ok(Put(k1, "CursorLocation", 2));
        Ok(Method(k1, "Open", sql, cn, 1, 1, 1));
        DispatchObject k1t = Item(Recover<DispatchObject>(Ok(Get(k1, "Fields"))), "Txt");
        Assert.Equal("alpha", TextValue(Ok(Get(k1t, "Value"))));
        Assert.Equal(5, Int32Value(Ok(Get(k1, "RecordCount"))));
        Assert.True(BoolValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(k1, "Properties"))), "Others' Changes Visible"), "Value"))));

        // k2: server static read-only (2, 3, 1)
        AdoRecordsetObject k2 = CreateAdoRecordset();
        Ok(Put(k2, "CursorLocation", 2));
        Ok(Method(k2, "Open", sql, cn, 3, 1, 1));
        DispatchObject k2t = Item(Recover<DispatchObject>(Ok(Get(k2, "Fields"))), "Txt");
        Assert.Equal("alpha", TextValue(Ok(Get(k2t, "Value"))));
        Assert.Equal(5, Int32Value(Ok(Get(k2, "RecordCount"))));
        Assert.False(BoolValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(k2, "Properties"))), "Others' Changes Visible"), "Value"))));

        // k3: server dynamic read-only (2, 2, 1)
        AdoRecordsetObject k3 = CreateAdoRecordset();
        Ok(Put(k3, "CursorLocation", 2));
        Ok(Method(k3, "Open", sql, cn, 2, 1, 1));
        DispatchObject k3t = Item(Recover<DispatchObject>(Ok(Get(k3, "Fields"))), "Txt");
        Assert.Equal("alpha", TextValue(Ok(Get(k3t, "Value"))));
        Assert.Equal(-1, Int32Value(Ok(Get(k3, "RecordCount"))));
        Assert.False(BoolValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(k3, "Properties"))), "Others' Changes Visible"), "Value"))));

        // k4: client static read-only (3, 3, 1)
        AdoRecordsetObject k4 = CreateAdoRecordset();
        Ok(Put(k4, "CursorLocation", 3));
        Ok(Method(k4, "Open", sql, cn, 3, 1, 1));
        DispatchObject k4t = Item(Recover<DispatchObject>(Ok(Get(k4, "Fields"))), "Txt");
        Assert.Equal("alpha", TextValue(Ok(Get(k4t, "Value"))));
        Assert.Equal(5, Int32Value(Ok(Get(k4, "RecordCount"))));
        Assert.False(BoolValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(k4, "Properties"))), "Others' Changes Visible"), "Value"))));

        // Exercise k1, k2, k3 UnderlyingValue -> 0x800A0CB3, Resync(3,2) -> 0x800A0CB3, Requery -> k*t.Value() 0x800A0D5C, Close
        foreach ((AdoRecordsetObject rs, DispatchObject fld, int expectedCount) in new[]
        {
            (k1, k1t, 5),
            (k2, k2t, 5),
            (k3, k3t, -1),
        })
        {
            Failure uv = Fail(Get(fld, "UnderlyingValue"));
            Assert.Equal(unchecked((int)0x800A0CB3), uv.Scode);
            Assert.Equal("ADODB.Field", uv.Source);

            Ok(Method(rs, "MoveNext"));
            Failure resync = Fail(Method(rs, "Resync", 3, 2));
            Assert.Equal(unchecked((int)0x800A0CB3), resync.Scode);
            Assert.Equal("ADODB.Recordset", resync.Source);

            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "Requery"));
            Assert.Equal(expectedCount, Int32Value(Ok(Get(rs, "RecordCount"))));

            Failure stale = Fail(Get(fld, "Value"));
            Assert.Equal(unchecked((int)0x800A0D5C), stale.Scode);
            Assert.Equal("ADODB.Field", stale.Source);

            Ok(Method(rs, "Close"));
        }

        // k4 calls 148–163: UnderlyingValue & Resync(3,2) fail 0x80004005 (Microsoft Cursor Engine, NativeError 1006)
        Assert.Equal("alpha", TextValue(Ok(Get(k4t, "Value"))));
        Failure k4Uv = Fail(Get(k4t, "UnderlyingValue"));
        Assert.Equal(unchecked((int)0x80004005), k4Uv.Scode);
        Assert.Equal("Microsoft Cursor Engine", k4Uv.Source);
        Assert.Equal("Insufficient base table information for updating or refreshing.", k4Uv.Description);

        Assert.Equal(5, Int32Value(Ok(Get(k4, "RecordCount"))));
        Ok(Method(k4, "MoveNext"));
        Failure k4Resync = Fail(Method(k4, "Resync", 3, 2));
        Assert.Equal(unchecked((int)0x80004005), k4Resync.Scode);
        Assert.Equal("Microsoft Cursor Engine", k4Resync.Source);
        Assert.Equal("Insufficient base table information for updating or refreshing.", k4Resync.Description);

        Ok(Method(k4, "MoveFirst"));
        Assert.Equal("alpha", TextValue(Ok(Get(k4t, "Value"))));
        Ok(Method(k4, "Requery"));
        Assert.Equal(5, Int32Value(Ok(Get(k4, "RecordCount"))));

        Failure k4Stale = Fail(Get(k4t, "Value"));
        Assert.Equal(unchecked((int)0x800A0D5C), k4Stale.Scode);
        Assert.Equal("ADODB.Field", k4Stale.Source);

        // Walk all 5 rows of k4 after Requery and close k4
        int walked = 0;
        while (!BoolValue(Ok(Get(k4, "EOF"))))
        {
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(k4, "Fields")));
            Assert.Equal(3, Int32Value(Ok(Get(flds, "Count"))));
            _ = Ok(Get(Item(flds, 0), "Value"));
            Ok(Method(k4, "MoveNext"));
            walked++;
        }
        Assert.Equal(5, walked);
        Ok(Method(k4, "Close"));

        // Calls 164–166: cn.Errors MUST retain the Microsoft Cursor Engine 0x80004005 / NativeError 1006 entry!
        DispatchObject cnErrs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(cnErrs, "Count"))));
        DispatchObject err0 = Item(cnErrs, 0);
        Assert.Equal(unchecked((int)0x80004005), Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal("Insufficient base table information for updating or refreshing.", TextValue(Ok(Get(err0, "Description"))));
        Assert.Equal("Microsoft Cursor Engine", TextValue(Ok(Get(err0, "Source"))));
        Assert.Equal("", TextValue(Ok(Get(err0, "SQLState"))));
        Assert.Equal(1006, Int32Value(Ok(Get(err0, "NativeError"))));
        Assert.Equal("", TextValue(Ok(Get(err0, "HelpFile"))));
        Assert.Equal(0, Int32Value(Ok(Get(err0, "HelpContext"))));

        Ok(Method(cn, "Close"));
    }

    // =========================================================================
    // 3. r-oledb-odbc/txn-ddl-rollback COM OpenSchema(20) overlay + guard
    // =========================================================================

    [Fact]
    public void R_oledb_odbc_txn_ddl_openschema20_overlay_and_alter_refusal_guard()
    {
        // evidence/r-oledb-odbc/txn-ddl-rollback (a6ef84f627.a1 calls 1–50 & 84–107; question binds r-oledb-odbc-v2-accdb.accdb,
        // sealed a6ef84f627.a1 ran on r-oledb-odbc-accdb.accdb; both contain LVAL Memo/LongBinary Items):
        // COM-layer Connection.OpenSchema(20) reads AdoOpenSession.Catalog overlay so CREATE TABLE TxnDdl
        // is visible inside BeginTrans, disappears on RollbackTrans (with SELECT COUNT(*) -> 0x80040E37 / 3078),
        // and persists on CommitTrans. ADO depth-1 ALTER TABLE ADD COLUMN on LVAL table Items stays honestly
        // refused with NotModelled.TransactionalDdlOverlay (gated in CalcDb.Sql/DdlBinder & CalcDb.Catalog/SchemaWriter).
        string path = CopyFixture(ROledbOdbcV2AccdbSha, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path);

        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "CREATE TABLE TxnDdl (ID LONG)", Missing(), 129));
        Ok(Method(cn, "Execute", "INSERT INTO TxnDdl VALUES (1)", Missing(), 129));

        // Wave 175 Track 1 (5675aa4f): ADO depth-1 ALTER TABLE ADD COLUMN nullable TEXT(5) on LVAL Items is admitted
        // (a6ef84f627.a1 calls 13/61); unrecorded non-Text ADO depth-1 ALTER (LONG) stays NotModelled.TransactionalDdlOverlay.
        Ok(Method(cn, "Execute", "ALTER TABLE Items ADD COLUMN Extra1 TEXT(5)", Missing(), 129));
        Failure alterRefusal = Fail(Method(cn, "Execute", "ALTER TABLE Items ADD COLUMN ExtraL LONG", Missing(), 129));
        Assert.Equal(FailureKind.NotModelled, alterRefusal.Kind);
        Assert.Contains("NotModelled.TransactionalDdlOverlay", alterRefusal.Description);

        // Inside BeginTrans: OpenSchema(20) sees TxnDdl as TABLE and SELECT COUNT(*) returns 1.
        List<(string Name, string Type)> tablesInTxn = ReadOpenSchemaTables(cn);
        Assert.Contains(("TxnDdl", "TABLE"), tablesInTxn);

        AdoRecordsetObject cin = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT COUNT(*) AS Cnt FROM TxnDdl", Missing(), 1)));
        Assert.False(BoolValue(Ok(Get(cin, "EOF"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(cin, "Fields"))), 0), "Value"))));
        Ok(Method(cin, "Close"));

        // RollbackTrans removes TxnDdl from OpenSchema(20) and SELECT fails 0x80040E37 (SQLState 3078).
        Ok(Method(cn, "RollbackTrans"));
        List<(string Name, string Type)> tablesAfterRollback = ReadOpenSchemaTables(cn);
        Assert.DoesNotContain(tablesAfterRollback, t => string.Equals(t.Name, "TxnDdl", StringComparison.OrdinalIgnoreCase));

        Failure missingAfterRb = Fail(Method(cn, "Execute", "SELECT COUNT(*) AS Cnt FROM TxnDdl", Missing(), 1));
        Assert.Equal(unchecked((int)0x80040E37), missingAfterRb.Scode);
        DispatchObject rbErrs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(rbErrs, "Count"))));
        Assert.Equal("3078", TextValue(Ok(Get(Item(rbErrs, 0), "SQLState"))));
        Ok(Method(cn, "Close"));

        // CommitTrans on a clean copy persists TxnDdl in OpenSchema(20) and SELECT COUNT(*) returns 1.
        string commitPath = CopyFixture(ROledbOdbcV2AccdbSha, ".accdb");
        AdoConnectionObject cn2 = OpenAceConnection(commitPath);
        Assert.Equal(1, Int32Value(Ok(Method(cn2, "BeginTrans"))));
        Ok(Method(cn2, "Execute", "CREATE TABLE TxnDdl (ID LONG)", Missing(), 129));
        Ok(Method(cn2, "Execute", "INSERT INTO TxnDdl VALUES (1)", Missing(), 129));
        Ok(Method(cn2, "CommitTrans"));

        List<(string Name, string Type)> tablesAfterCommit = ReadOpenSchemaTables(cn2);
        Assert.Contains(("TxnDdl", "TABLE"), tablesAfterCommit);
        AdoRecordsetObject cafter = Recover<AdoRecordsetObject>(Ok(Method(cn2, "Execute", "SELECT COUNT(*) AS Cnt FROM TxnDdl", Missing(), 1)));
        Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(cafter, "Fields"))), 0), "Value"))));
        Ok(Method(cafter, "Close"));
        Ok(Method(cn2, "Close"));
    }

    private List<(string Name, string Type)> ReadOpenSchemaTables(AdoConnectionObject cn)
    {
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 20)));
        var result = new List<(string Name, string Type)>();
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal(9, Int32Value(Ok(Get(flds, "Count"))));
            string name = TextValue(Ok(Get(Item(flds, 2), "Value")));
            string type = TextValue(Ok(Get(Item(flds, 3), "Value")));
            result.Add((name, type));
            Ok(Method(rs, "MoveNext"));
        }
        Ok(Method(rs, "Close"));
        return result;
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
        VarType.Null or VarType.Empty => null,
        VarType.I2 => (short)v.Int64,
        VarType.I4 => (int)v.Int64,
        VarType.R8 => v.Double,
        VarType.Bstr => v.Pointer != 0 ? Marshal.PtrToStringBSTR(v.Pointer) : "",
        _ => throw new InvalidOperationException($"Unexpected GetRows variant type {(VarType)v.Vt}"),
    };
}
