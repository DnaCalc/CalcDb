using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 187 Track 2 multi-user locking and COM parity regression tests replaying sealed ACE 16 records:
/// <list type="bullet">
/// <item><c>evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb</c> (<c>9e1e971ea2.a1</c>),
/// <c>evidence/r-lock-3-4-txn/write-timing-ado-lock-mode-page</c> (<c>4c1b340b96.a1</c>),
/// <c>evidence/r-lock-3-4-txn/write-timing-ado-lock-mode-row</c> (<c>7d99a0f7bf.a1</c>), and
/// <c>evidence/r-lock-3-4-txn/write-deny-options</c> (<c>01b104a62c.a1</c>):
/// ADO <c>Jet OLEDB:Database Locking Mode</c> <c>0</c> (page-level) vs <c>1</c> (row-level) across ACCDB and Jet 4 MDB,
/// DAO <c>dbDenyWrite (1)</c> and <c>dbDenyRead (2)</c> across ACCDB and Jet 4 MDB, <c>SetOption(dbPageTimeout=6, 100)</c>
/// before <c>OpenDatabase</c>, and <c>SetOption(dbLockRetry=57, 2)</c> + <c>SetOption(dbLockDelay=63, 25)</c> fast <c>3260</c>.</item>
/// <item><c>evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb</c> (<c>fdba6a3bc4.a1</c> calls 51, 55, 59, 74, 82, 97):
/// <c>Recordset.Collect</c> expression-evaluation failure reports <c>source = "DAO.Recordset"</c> without <c>IErrorInfo</c>,
/// while <c>Field.Value</c> keeps <c>source = "DAO.Field"</c> with <c>IErrorInfo</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave187R100XprocLockingWave3Tests : ComManagedTestBase
{
    private const int HResultDao3027 = unchecked((int)0x800A0BD3);
    private const int HResultDao3218 = unchecked((int)0x800A0C92);
    private const int HResultDao3251 = unchecked((int)0x800A0CB3);
    private const int HResultDao3260 = unchecked((int)0x800A0CBC);
    private const int HResultDao3261 = unchecked((int)0x800A0CBD);
    private const int HResultDao3262 = unchecked((int)0x800A0CBE);
    private const int HResultFail = unchecked((int)0x80004005);

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void Ado_database_locking_mode_page_vs_row_accdb_and_mdb(int createVersion, string ext)
    {
        // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb (9e1e971ea2.a1
        // calls a:15..73, b:3..64 ACCDB; a:135..193, b:140..201 MDB),
        // evidence/r-lock-3-4-txn/write-timing-ado-lock-mode-page (4c1b340b96.a1),
        // evidence/r-lock-3-4-txn/write-timing-ado-lock-mode-row (7d99a0f7bf.a1).
        string path = TempPath(ext);
        string machine = Environment.MachineName;

        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: createVersion, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE TP (ID LONG CONSTRAINT PK_TP PRIMARY KEY, N LONG, Pad TEXT(200))", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TP (ID, N, Pad) VALUES (1, 10, 'r1')", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TP (ID, N, Pad) VALUES (2, 20, 'r2')", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TP (ID, N, Pad) VALUES (3, 30, 'r3')", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TP (ID, N, Pad) VALUES (4, 40, 'r4')", 128));
        // Add enough rows to push a far row (ID = 80) onto a separate 4 KB data page.
        string pad = new('x', 180);
        for (int id = 5; id <= 80; id++)
        {
            Ok(Method(dbSetup, "Execute", $"INSERT INTO TP (ID, N, Pad) VALUES ({id}, {id * 10}, '{pad}')", 128));
        }
        Ok(Method(dbSetup, "Close"));

        // --- Section A1: Mode = 0 (page-level locking) ---
        ConnectionObject acn0 = OpenAceWithLockingMode(path, lockingMode: 0, out DispatchObject acn0Lm);
        Assert.Equal(0, Int32Value(Ok(Get(acn0Lm, "Value"))));
        CalcDb.Com.Ado.RecordsetObject ars0 = CreateAdoRecordset();
        Ok(Method(ars0, "Open", "SELECT ID, N, Pad FROM TP ORDER BY ID", acn0, 1, 2, 1));
        DispatchObject ars0N = Item(Recover<DispatchObject>(Ok(Get(ars0, "Fields"))), "N");
        Ok(Put(ars0N, "Value", 111));

        ConnectionObject bcn0 = OpenAceWithLockingMode(path, lockingMode: 0, out DispatchObject bcn0Lm);
        Assert.Equal(0, Int32Value(Ok(Get(bcn0Lm, "Value"))));
        CalcDb.Com.Ado.RecordsetObject brs0 = CreateAdoRecordset();
        Ok(Method(brs0, "Open", "SELECT ID, N, Pad FROM TP ORDER BY ID", bcn0, 1, 2, 1));
        DispatchObject brs0N = Item(Recover<DispatchObject>(Ok(Get(brs0, "Fields"))), "N");

        // Same-page row 2 and row 1 edits both fail 0x80004005 / 5003218 / IID_IRowset with holder user & machine.
        Ok(Method(brs0, "MoveNext"));
        Failure fRow2 = Fail(Put(brs0N, "Value", 222));
        AssertAdoLockError(fRow2, $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", AdoObject.IidRowset);

        Ok(Method(brs0, "MoveFirst"));
        Failure fRow1 = Fail(Put(brs0N, "Value", 119));
        AssertAdoLockError(fRow1, $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", AdoObject.IidRowset);

        // Peer ADO Connection.Execute UPDATE on row 2 fails 0x80004005 / 5003218 / IID_ICommand with holder user & machine.
        Failure fCmd = Fail(Method(bcn0, "Execute", "UPDATE TP SET N = 223 WHERE ID = 2"));
        AssertAdoLockError(fCmd, $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", AdoObject.IidCommand);

        // Peer DAO UPDATE on same page fails DAO 3260; far-page row 80 succeeds (write-timing-ado-lock-mode-page).
        DBEngineObject daoEng = CreateDaoEngine(fresh: true);
        Ok(Method(daoEng, "SetOption", 57, 1));
        Ok(Method(daoEng, "SetOption", 63, 5));
        DatabaseObject daoDb = OpenDaoPath(path, exclusive: false, readOnly: false, engine: daoEng);
        Failure fDaoPage = Fail(Method(daoDb, "Execute", "UPDATE TP SET N = 225 WHERE ID = 2", 128));
        AssertDaoError(fDaoPage, 3260, HResultDao3260, "DAO.Database", $"Could not update; currently locked by user 'Admin' on machine '{machine}'.", 5003260);
        Ok(Method(daoDb, "Execute", "UPDATE TP SET N = 801 WHERE ID = 80", 128));

        Ok(Method(brs0, "Close"));
        Ok(Method(bcn0, "Close"));
        Ok(Method(ars0, "CancelUpdate"));
        Ok(Method(ars0, "Close"));
        Ok(Method(acn0, "Close"));

        // --- Section A2: Mode = 1 (row-level locking) ---
        ConnectionObject acn1 = OpenAceWithLockingMode(path, lockingMode: 1, out DispatchObject acn1Lm);
        Assert.Equal(1, Int32Value(Ok(Get(acn1Lm, "Value"))));
        CalcDb.Com.Ado.RecordsetObject ars1 = CreateAdoRecordset();
        Ok(Method(ars1, "Open", "SELECT ID, N, Pad FROM TP ORDER BY ID", acn1, 1, 2, 1));
        DispatchObject ars1N = Item(Recover<DispatchObject>(Ok(Get(ars1, "Fields"))), "N");
        Ok(Put(ars1N, "Value", 112));

        ConnectionObject bcn1 = OpenAceWithLockingMode(path, lockingMode: 1, out DispatchObject bcn1Lm);
        Assert.Equal(1, Int32Value(Ok(Get(bcn1Lm, "Value"))));
        CalcDb.Com.Ado.RecordsetObject brs1 = CreateAdoRecordset();
        Ok(Method(brs1, "Open", "SELECT ID, N, Pad FROM TP ORDER BY ID", bcn1, 1, 2, 1));
        DispatchObject brs1N = Item(Recover<DispatchObject>(Ok(Get(brs1, "Fields"))), "N");

        // Peer row-level edit + Update on row 2 (same 4 KB page) succeeds!
        Ok(Method(brs1, "MoveNext"));
        Ok(Put(brs1N, "Value", 224));
        Ok(Method(brs1, "Update"));

        // Editing the same row 1 fails 0x80004005 / 5003218 / IID_IRowset bare "Could not update; currently locked.".
        Ok(Method(brs1, "MoveFirst"));
        Failure fSameRow = Fail(Put(brs1N, "Value", 118));
        AssertAdoLockError(fSameRow, "Could not update; currently locked.", AdoObject.IidRowset);

        // Peer DAO UPDATE on same page fails DAO 3218 bare "Could not update; currently locked." (write-timing-ado-lock-mode-row);
        // far-page row 80 succeeds.
        Failure fDaoRow = Fail(Method(daoDb, "Execute", "UPDATE TP SET N = 226 WHERE ID = 2", 128));
        AssertDaoError(fDaoRow, 3218, HResultDao3218, "DAO.Database", "Could not update; currently locked.", 5003218);
        Ok(Method(daoDb, "Execute", "UPDATE TP SET N = 802 WHERE ID = 80", 128));

        Ok(Method(brs1, "Close"));
        Ok(Method(bcn1, "Close"));

        // A's Update commits row 1 (112) while preserving B's concurrent row 2 (224) on the same page!
        Ok(Method(ars1, "Update"));
        Ok(Method(ars1, "Close"));
        Ok(Method(acn1, "Close"));
        Ok(Method(daoDb, "Close"));

        // Verify persisted rows on a fresh DAO open.
        DBEngineObject verifyEng = CreateDaoEngine(fresh: true);
        DatabaseObject verifyDb = OpenDaoPath(path, exclusive: false, readOnly: true, engine: verifyEng);
        Assert.Equal(112, ReadSingleInt32(verifyDb, "SELECT N FROM TP WHERE ID = 1"));
        Assert.Equal(224, ReadSingleInt32(verifyDb, "SELECT N FROM TP WHERE ID = 2"));
        Assert.Equal(802, ReadSingleInt32(verifyDb, "SELECT N FROM TP WHERE ID = 80"));
        Ok(Method(verifyDb, "Close"));

        // Negative boundaries: unrecorded Database Locking Mode = 2 and explicit Locking Mode with Mode = Read stay refused by name.
        ConnectionObject badLock = CreateAdoConnection();
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(badLock, "Open", $"Provider={AceProvider};Data Source={path};Jet OLEDB:Database Locking Mode=2")).Scode);

        ConnectionObject badModeCombo = CreateAdoConnection();
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(badModeCombo, "Open", $"Provider={AceProvider};Data Source={path};Mode=Read;Jet OLEDB:Database Locking Mode=0")).Scode);
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void Dao_deny_write_and_deny_read_options_accdb_and_mdb(int createVersion, string ext)
    {
        // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb (9e1e971ea2.a1
        // calls a:73..94, b:65..88 ACCDB; a:193..214, b:202..225 MDB) and
        // evidence/r-lock-3-4-txn/write-deny-options (01b104a62c.a1).
        string path = TempPath(ext);
        string machine = Environment.MachineName;

        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: createVersion, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE TD (ID LONG CONSTRAINT PK_TD PRIMARY KEY, N LONG)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TD (ID, N) VALUES (1, 10)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TD (ID, N) VALUES (2, 20)", 128));
        Ok(Method(dbSetup, "Close"));

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 57, 1));
        Ok(Method(engA, "SetOption", 63, 5));
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        // --- Section B1: dbDenyWrite (1) on table-type TD ---
        DispatchObject adw = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "TD", DbOpenTable, 1)));

        Failure fTable = Fail(Method(dbB, "OpenRecordset", "TD", DbOpenTable));
        AssertDaoError(fTable, 3262, HResultDao3262, "DAO.Database", $"Could not lock table 'TD'; currently in use by user 'admin' on machine '{machine}'.", 5003262);

        DispatchObject b1s = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N FROM TD", DbOpenSnapshot)));
        Assert.Equal(10, Int32Value(Ok(Get(b1s, "Collect", 1))));
        Ok(Method(b1s, "Close"));

        DispatchObject b1ro = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N FROM TD", DbOpenDynaset, 4)));
        Assert.Equal(10, Int32Value(Ok(Get(b1ro, "Collect", 1))));
        Ok(Method(b1ro, "Close"));

        // Writable dynaset opens cleanly against peer dbDenyWrite, but Edit() fails DAO 3027.
        DispatchObject b1rw = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N FROM TD", DbOpenDynaset)));
        Failure fEdit = Fail(Method(b1rw, "Edit"));
        AssertDaoError(fEdit, 3027, HResultDao3027, "DAO.Recordset", "Cannot update. Database or object is read-only.", 5003027);
        Ok(Method(b1rw, "Close"));

        Failure fUpd = Fail(Method(dbB, "Execute", "UPDATE TD SET N = 99 WHERE ID = 1", 128));
        AssertDaoError(fUpd, 3262, HResultDao3262, "DAO.Database", $"Could not lock table 'TD'; currently in use by user 'admin' on machine '{machine}'.", 5003262);

        Failure fSecondDw = Fail(Method(dbB, "OpenRecordset", "TD", DbOpenTable, 1));
        AssertDaoError(fSecondDw, 3262, HResultDao3262, "DAO.Database", $"Could not lock table 'TD'; currently in use by user 'admin' on machine '{machine}'.", 5003262);

        Ok(Method(adw, "Close"));

        // Release verified: peer UPDATE and table-type open now succeed.
        Ok(Method(dbB, "Execute", "UPDATE TD SET N = 11 WHERE ID = 1", 128));
        DispatchObject bAfterDw = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "TD", DbOpenTable)));
        Ok(Method(bAfterDw, "Close"));

        // --- Section B2: dbDenyRead (2) on table-type TD ---
        DispatchObject adr = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "TD", DbOpenTable, 2)));

        Failure fDrTable = Fail(Method(dbB, "OpenRecordset", "TD", DbOpenTable));
        AssertDaoError(fDrTable, 3261, HResultDao3261, "DAO.Database", $"Table 'TD' is exclusively locked by user 'admin' on machine '{machine}'.", 5003261);

        Failure fDrSnap = Fail(Method(dbB, "OpenRecordset", "SELECT ID, N FROM TD", DbOpenSnapshot));
        AssertDaoError(fDrSnap, 3261, HResultDao3261, "DAO.Database", $"Table 'TD' is exclusively locked by user 'admin' on machine '{machine}'.", 5003261);

        Failure fDrRo = Fail(Method(dbB, "OpenRecordset", "SELECT ID, N FROM TD", DbOpenDynaset, 4));
        AssertDaoError(fDrRo, 3261, HResultDao3261, "DAO.Database", $"Table 'TD' is exclusively locked by user 'admin' on machine '{machine}'.", 5003261);

        Failure fDrUpd = Fail(Method(dbB, "Execute", "UPDATE TD SET N = 88 WHERE ID = 1", 128));
        AssertDaoError(fDrUpd, 3261, HResultDao3261, "DAO.Database", $"Table 'TD' is exclusively locked by user 'admin' on machine '{machine}'.", 5003261);

        Ok(Method(adr, "Close"));

        // Dynaset dbDenyWrite (SELECT * FROM TD, type 2, options 1) also blocks peer UPDATE with 3262 until closed.
        DispatchObject adwd = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM TD", DbOpenDynaset, 1)));
        Failure fDynDwUpd = Fail(Method(dbB, "Execute", "UPDATE TD SET N = 77 WHERE ID = 1", 128));
        AssertDaoError(fDynDwUpd, 3262, HResultDao3262, "DAO.Database", $"Could not lock table 'TD'; currently in use by user 'admin' on machine '{machine}'.", 5003262);
        Ok(Method(adwd, "Close"));

        Ok(Method(dbB, "Execute", "UPDATE TD SET N = 12 WHERE ID = 1", 128));
        Ok(Method(dbB, "Close"));
        Ok(Method(dbA, "Close"));
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void Dao_page_timeout_before_open_and_lock_retry_delay_accdb_and_mdb(int createVersion, string ext)
    {
        // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb (9e1e971ea2.a1
        // calls a:97..119, b:91..138 ACCDB; a:217..239, b:228..268 MDB).
        string path = TempPath(ext);
        string machine = Environment.MachineName;

        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = CreateDaoDatabase(path, options: createVersion, engine: engSetup);
        Ok(Method(dbSetup, "Execute", "CREATE TABLE TD (ID LONG CONSTRAINT PK_TD PRIMARY KEY, N LONG)", 128));
        Ok(Method(dbSetup, "Execute", "INSERT INTO TD (ID, N) VALUES (1, 10)", 128));
        Ok(Method(dbSetup, "Close"));

        // --- Section C: SetOption(dbPageTimeout=6, 100) before OpenDatabase stays stale after 300 ms ---
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject dbA = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 6, 100));
        DatabaseObject dbB = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        DispatchObject bdc = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT ID, N FROM TD WHERE ID = 1", DbOpenDynaset)));
        DispatchObject btc = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "TD", DbOpenTable)));
        Ok(Put(btc, "Index", "PK_TD"));
        Ok(Method(btc, "MoveFirst"));
        Assert.Equal(10, Int32Value(Ok(Get(bdc, "Collect", "N"))));
        Assert.Equal(10, Int32Value(Ok(Get(btc, "Collect", "N"))));

        // Peer A commits N = 501.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "UPDATE TD SET N = 501 WHERE ID = 1", 128));
        Ok(Method(wsA, "CommitTrans"));

        // Wait 300 ms (> 100 ms requested dbPageTimeout, < 5000 ms ACE effective timeout): all reads stay stale at 10.
        Thread.Sleep(300);
        Ok(Method(bdc, "Move", 0));
        Ok(Method(btc, "Move", 0));
        Assert.Equal(10, Int32Value(Ok(Get(bdc, "Collect", "N"))));
        Assert.Equal(10, Int32Value(Ok(Get(btc, "Collect", "N"))));
        Ok(Method(bdc, "Requery"));
        Failure fTableRequery = Fail(Method(btc, "Requery"));
        AssertDaoError(fTableRequery, 3251, HResultDao3251, "DAO.Recordset", "Operation is not supported for this type of object.", 5003251);
        Assert.Equal(10, Int32Value(Ok(Get(bdc, "Collect", "N"))));
        Assert.Equal(10, Int32Value(Ok(Get(btc, "Collect", "N"))));
        DispatchObject bcf = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "SELECT N FROM TD WHERE ID = 1", DbOpenSnapshot)));
        Assert.Equal(10, Int32Value(Ok(Get(bcf, "Collect", 0))));
        Ok(Method(bcf, "Close"));
        Ok(Method(btc, "Close"));
        Ok(Method(bdc, "Close"));
        Ok(Method(dbB, "Close"));

        // --- Section D: SetOption(dbLockRetry=57, 2) + SetOption(dbLockDelay=63, 25) fast 3260 ---
        DispatchObject adp = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT ID, N FROM TD WHERE ID = 1", DbOpenDynaset, 0, 2)));
        DispatchObject adpN = Item(Recover<DispatchObject>(Ok(Get(adp, "Fields"))), "N");
        Ok(Method(adp, "Edit"));
        Ok(Put(adpN, "Value", 601));

        Ok(Method(engB, "SetOption", 57, 2));
        Ok(Method(engB, "SetOption", 63, 25));
        DatabaseObject dbBd = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);
        DispatchObject bdp = Recover<DispatchObject>(Ok(Method(dbBd, "OpenRecordset", "SELECT ID, N FROM TD WHERE ID = 1", DbOpenDynaset, 0, 2)));
        Failure fPess = Fail(Method(bdp, "Edit"));
        AssertDaoError(fPess, 3260, HResultDao3260, "DAO.Recordset", $"Could not update; currently locked by user 'admin' on machine '{machine}'.", 5003260);

        // Re-setting retries/delay to 0 and back to (2, 25) and dbPageTimeout to 5000 succeeds cleanly.
        Ok(Method(engB, "SetOption", 57, 0));
        Ok(Method(engB, "SetOption", 63, 0));
        Ok(Method(engB, "SetOption", 57, 2));
        Ok(Method(engB, "SetOption", 63, 25));
        Ok(Method(engB, "SetOption", 6, 5000));

        Ok(Method(bdp, "Close"));
        Ok(Method(dbBd, "Close"));
        Ok(Method(adp, "Update"));
        Ok(Method(adp, "Close"));
        Ok(Method(dbA, "Close"));
    }

    [Fact]
    public void Dao_collect_expression_failure_source_is_recordset_without_error_info()
    {
        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 51, 55, 59, 74, 82, 97):
        // Recordset.Collect(0) on a failing SELECT expression reports source = "DAO.Recordset" without IErrorInfo,
        // while Fields(0).Value keeps source = "DAO.Field" with IErrorInfo.
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, options: DbVersion120, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, S TEXT(20), N LONG, D DATETIME)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, S, N, D) VALUES (1, NULL, NULL, #2024-03-05#)", 128));

        // Call 51: Trim$(S) with Null S -> DAO 3464 Data type mismatch in criteria expression.
        DispatchObject rsTrim = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT Trim$(S) FROM T WHERE ID = 1", DbOpenSnapshot)));
        Failure collectTrim = Fail(Get(rsTrim, "Collect", 0));
        Assert.Equal(3464, collectTrim.Number);
        Assert.Equal("DAO.Recordset", collectTrim.Source);
        Assert.False(collectTrim.PublishesErrorInfo);

        DispatchObject fldTrim = Item(Recover<DispatchObject>(Ok(Get(rsTrim, "Fields"))), 0);
        Failure valueTrim = Fail(Get(fldTrim, "Value"));
        Assert.Equal(3464, valueTrim.Number);
        Assert.Equal("DAO.Field", valueTrim.Source);
        Assert.True(valueTrim.PublishesErrorInfo);
        Ok(Method(rsTrim, "Close"));

        // Call 59: Str$(N) with Null N -> DAO 94 Invalid use of Null.
        DispatchObject rsStr = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT Str$(N) FROM T WHERE ID = 1", DbOpenSnapshot)));
        Failure collectStr = Fail(Get(rsStr, "Collect", 0));
        Assert.Equal(94, collectStr.Number);
        Assert.Equal("DAO.Recordset", collectStr.Source);
        Assert.False(collectStr.PublishesErrorInfo);

        DispatchObject fldStr = Item(Recover<DispatchObject>(Ok(Get(rsStr, "Fields"))), 0);
        Failure valueStr = Fail(Get(fldStr, "Value"));
        Assert.Equal(94, valueStr.Number);
        Assert.Equal("DAO.Field", valueStr.Source);
        Assert.True(valueStr.PublishesErrorInfo);
        Ok(Method(rsStr, "Close"));

        // Call 97: D = '2024-03-05' (DateTime compared to string literal) -> DAO 3464 Data type mismatch in criteria expression.
        DispatchObject rsCmp = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT D = '2024-03-05' FROM T WHERE ID = 1", DbOpenSnapshot)));
        Failure collectCmp = Fail(Get(rsCmp, "Collect", 0));
        Assert.Equal(3464, collectCmp.Number);
        Assert.Equal("DAO.Recordset", collectCmp.Source);
        Assert.False(collectCmp.PublishesErrorInfo);
        Ok(Method(rsCmp, "Close"));

        Ok(Method(db, "Close"));
    }

    private ConnectionObject OpenAceWithLockingMode(string path, int lockingMode, out DispatchObject lmProp)
    {
        ConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Item(props, "Data Source");
        Ok(Put(ds, "Value", path));
        lmProp = Item(props, "Jet OLEDB:Database Locking Mode");
        Ok(Put(lmProp, "Value", lockingMode));
        Ok(Method(cn, "Open"));
        return cn;
    }

    private static void AssertAdoLockError(Failure failure, string expectedDescription, Guid expectedIid)
    {
        Assert.Equal(HResultFail, failure.Scode);
        Assert.Equal(AceErrorSource, failure.Source);
        Assert.Equal(expectedDescription, failure.Description);
        Assert.Equal(5003218, failure.HelpContext);
        Assert.True(failure.PublishesErrorInfo);
        Assert.Equal(expectedIid, failure.ErrorInfoIid);
    }

    private static void AssertDaoError(Failure failure, int number, int scode, string source, string description, int helpContext)
    {
        Assert.Equal(FailureKind.Dao, failure.Kind);
        Assert.Equal(number, failure.Number);
        Assert.Equal(scode, failure.Scode);
        Assert.Equal(source, failure.Source);
        Assert.Equal(description, failure.Description);
        Assert.Equal(helpContext, failure.HelpContext);
        Assert.False(failure.PublishesErrorInfo);
    }

    private int ReadSingleInt32(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        try
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject field = Item(fields, 0);
            return Int32Value(Ok(Get(field, "Value")));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }
}
