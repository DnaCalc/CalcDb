using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Com.Declarations;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// End-to-end managed COM tests for Wave 177 Track 2:
/// <list type="bullet">
/// <item><c>evidence/r-oledb-odbc/act-services-variants</c> (<c>2aaae78a8b.a1</c>): open
/// <c>ADODB.Connection.Properties("OLE DB Services")</c> presence, value, and <c>Attributes=1537</c> for
/// <c>-1, -2, -4</c> vs <c>0x800A0CC1</c> omission for <c>-5, 0</c> and default <c>-6</c> (preserving
/// <c>Properties.Count == 101</c>), plus named negative neighbour refusals.</item>
/// <item><c>evidence/r-fix-cat-txn/txn-view-readers-late</c> (<c>e1bba430ef.a1</c>):
/// <c>Recordset2.Transactions</c> across Snapshot (<c>False</c>), Dynaset (<c>True</c>), ForwardOnly (<c>False</c>),
/// and Table (<c>True</c>) cursors, plus depth-0 ACCDB single-table <c>ORDER BY</c> ForwardOnly <c>Requery()</c>
/// and named negative neighbour refusals.</item>
/// <item><c>evidence/r-def-cat-txn/cx-drop-complex-column-then-compact</c> (<c>4becf71f99.a1</c>):
/// unrefreshed DAO-appended complex <c>TableDef.Fields("Tags").Type == 18</c> across released wrappers and unrefreshed
/// <c>ALTER TABLE DROP COLUMN</c>, transitioning to <c>109</c> after <c>Fields.Refresh()</c>, <c>TableDefs.Refresh()</c>,
/// or reopen.</item>
/// <item><c>evidence/r-oledb-odbc/txn-ddl-rollback</c> (<c>b6e0df0330.a1</c>): single-connection verbatim replay of
/// rollback + second <c>BeginTrans</c> + <c>ALTER TABLE Items ADD COLUMN Extra2 TEXT(5)</c> + <c>CommitTrans</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave177ComAdoServicesAndDaoEdgesTests : ComManagedTestBase
{
    private const string ROledbOdbcV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";
    private const string RLock34TxnMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";
    private const string RTxn1bMainMdbSha = "eee913ea990a36212602b75bdfa22b91ca84ed57104f48ca748c310ad79f1e75";
    private const int DbOpenForwardOnly = 8;

    // =========================================================================
    // 1. r-oledb-odbc/act-services-variants (2aaae78a8b.a1)
    // =========================================================================

    [Fact]
    public void R_oledb_odbc_act_services_variants_replay_and_negative_neighbours()
    {
        // evidence/r-oledb-odbc/act-services-variants (2aaae78a8b.a1 calls 1-230):
        // Five ACCDB Mode=Read connections with OLE DB Services = -1, -2, -4, -5, 0.
        string accdbPath = CopyFixture(ROledbOdbcV2AccdbSha, ".accdb");
        (int Services, bool PresentWhenOpen)[] variants =
        [
            (-1, true),
            (-2, true),
            (-4, true),
            (-5, false),
            (0, false),
        ];

        foreach ((int services, bool presentWhenOpen) in variants)
        {
            AdoConnectionObject cn = CreateAdoConnection();
            string connStr = $"Provider={AceProvider};OLE DB Services={services};Mode=Read";
            Ok(Put(cn, "ConnectionString", connStr));
            Assert.Equal(connStr, TextValue(Ok(Get(cn, "ConnectionString"))));

            DispatchObject closedProps = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
            DispatchObject dsProp = Item(closedProps, "Data Source");
            Ok(Put(dsProp, "Value", accdbPath));

            Ok(Method(cn, "Open", Missing()));
            Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));

            DispatchObject openProps = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
            CallResult svcItem = Get(openProps, "Item", "OLE DB Services");
            if (presentWhenOpen)
            {
                DispatchObject svcProp = Recover<DispatchObject>(Ok(svcItem));
                Assert.Equal(services, Int32Value(Ok(Get(svcProp, "Value"))));
                Assert.Equal(1537, Int32Value(Ok(Get(svcProp, "Attributes"))));
            }
            else
            {
                Failure miss = Fail(svcItem);
                Assert.Equal(unchecked((int)0x800A0CC1), miss.Scode);
                Assert.Equal("ADODB.Properties", miss.Source);
            }

            DispatchObject provProp = Item(openProps, "Provider Name");
            Assert.Equal("MSJETOLEDB40.DLL", TextValue(Ok(Get(provProp, "Value"))));
            Assert.Equal(513, Int32Value(Ok(Get(provProp, "Attributes"))));

            DispatchObject sessProp = Item(openProps, "Active Sessions");
            Assert.Equal(128, Int32Value(Ok(Get(sessProp, "Value"))));
            Assert.Equal(513, Int32Value(Ok(Get(sessProp, "Attributes"))));

            // Client static cursor (CursorLocation=3, Open(sql, cn, 3, 1, 1)) -> State=1, RecordCount=5.
            AdoRecordsetObject clientRs = CreateAdoRecordset();
            Ok(Put(clientRs, "CursorLocation", 3));
            Ok(Method(clientRs, "Open", "SELECT ID, Code FROM Items ORDER BY ID", cn, 3, 1, 1));
            Assert.Equal(1, Int32Value(Ok(Get(clientRs, "State"))));
            Assert.Equal(5, Int32Value(Ok(Get(clientRs, "RecordCount"))));
            Ok(Method(clientRs, "Close"));

            // Server keyset cursor (CursorLocation=2, Open(sql, cn, 1, 1, 1)) -> State=1, RecordCount=5.
            AdoRecordsetObject serverRs = CreateAdoRecordset();
            Ok(Put(serverRs, "CursorLocation", 2));
            Ok(Method(serverRs, "Open", "SELECT ID, Code FROM Items ORDER BY ID", cn, 1, 1, 1));
            Assert.Equal(1, Int32Value(Ok(Get(serverRs, "State"))));
            Assert.Equal(5, Int32Value(Ok(Get(serverRs, "RecordCount"))));
            Ok(Method(serverRs, "Close"));

            DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
            Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));

            // Gate 4 Findings 2 & 3: open Properties.Count, ordinal Item(0), and open ConnectionString
            // with non-default OLE DB Services stay refused by name, while Close() restores closed Properties.Count == 31.
            Failure openCountRefusal = Fail(Get(openProps, "Count"));
            Assert.Equal(FailureKind.NotModelled, openCountRefusal.Kind);
            Assert.StartsWith("NotModelled.AdoOpenPropertiesOleDbServicesInventory:", openCountRefusal.Description, StringComparison.Ordinal);

            Failure openOrdinalRefusal = Fail(Get(openProps, "Item", 0));
            Assert.Equal(FailureKind.NotModelled, openOrdinalRefusal.Kind);
            Assert.StartsWith("NotModelled.AdoOpenPropertiesOleDbServicesInventory:", openOrdinalRefusal.Description, StringComparison.Ordinal);

            Failure openConnStrRefusal = Fail(Get(cn, "ConnectionString"));
            Assert.Equal(FailureKind.NotModelled, openConnStrRefusal.Kind);
            Assert.StartsWith("NotModelled.AdoOpenConnectionStringOleDbServices:", openConnStrRefusal.Description, StringComparison.Ordinal);

            Ok(Method(cn, "Close"));
            Assert.Equal(31, Int32Value(Ok(Get(openProps, "Count"))));
        }

        // Default OLE DB Services (-6) omits "OLE DB Services" while open and preserves Count == 101
        // (evidence/r-oledb-odbc/act-provider-identity 25acbba9f2.a1 call 159, evidence/r-q-ado-misc/props-conn-inventory).
        AdoConnectionObject cnDefault = OpenAceConnection(accdbPath, mode: 1);
        DispatchObject defaultOpenProps = Recover<DispatchObject>(Ok(Get(cnDefault, "Properties")));
        Assert.Equal(101, Int32Value(Ok(Get(defaultOpenProps, "Count"))));
        Failure defaultMiss = Fail(Get(defaultOpenProps, "Item", "OLE DB Services"));
        Assert.Equal(unchecked((int)0x800A0CC1), defaultMiss.Scode);
        Ok(Method(cnDefault, "Close"));

        // Named negative neighbour refusals: unrecorded OLE DB Services values (-3, 4), Mode != Read (Finding 5),
        // and MDB explicit OLE DB Services (-1).
        foreach (int badValue in new[] { -3, 4 })
        {
            AdoConnectionObject cnBad = CreateAdoConnection();
            Ok(Put(cnBad, "ConnectionString", $"Provider={AceProvider};OLE DB Services={badValue};Mode=Read;Data Source={accdbPath}"));
            Failure f = Fail(Method(cnBad, "Open", Missing()));
            Assert.Equal(FailureKind.NotModelled, f.Kind);
            Assert.StartsWith("NotModelled.AdoOpenOleDbServices:", f.Description, StringComparison.Ordinal);
        }

        AdoConnectionObject cnBadMode = CreateAdoConnection();
        Ok(Put(cnBadMode, "ConnectionString", $"Provider={AceProvider};OLE DB Services=-1;Data Source={accdbPath}"));
        Failure fMode = Fail(Method(cnBadMode, "Open", Missing()));
        Assert.Equal(FailureKind.NotModelled, fMode.Kind);
        Assert.StartsWith("NotModelled.AdoOpenOleDbServicesMode:", fMode.Description, StringComparison.Ordinal);

        string mdbPath = CopyFixture(RTxn1bMainMdbSha, ".mdb");
        AdoConnectionObject cnMdb = CreateAdoConnection();
        Ok(Put(cnMdb, "ConnectionString", $"Provider={AceProvider};OLE DB Services=-1;Mode=Read;Data Source={mdbPath}"));
        Failure fMdb = Fail(Method(cnMdb, "Open", Missing()));
        Assert.Equal(FailureKind.NotModelled, fMdb.Kind);
        Assert.StartsWith("NotModelled.AdoOpenOleDbServicesMdb:", fMdb.Description, StringComparison.Ordinal);
    }

    // =========================================================================
    // 2. r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1)
    // =========================================================================

    [Fact]
    public void R_fix_cat_txn_txn_view_readers_late_transactions_requery_and_negative_neighbours()
    {
        // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:5..b:46, b:101..b:116, b:225..b:240):
        // Writable ACCDB Recordset2.Transactions across Snapshot(4)=False, Dynaset(2)=True, ForwardOnly(8)=False,
        // Table(1)=True; Requery succeeds on hs/hd/hf and fails DAO 3251 on ht.
        string accdbPath = CopyFixture(RLock34TxnMainAccdbSha, ".accdb");
        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DatabaseObject dbA = OpenDaoPath(accdbPath, exclusive: false, readOnly: false, engine: engA);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(accdbPath, exclusive: false, readOnly: false, engine: eng);
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);

        const string sql = "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID";
        DispatchObject hs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        DispatchObject hd = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenDynaset)));
        DispatchObject hf = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenForwardOnly)));
        DispatchObject ht = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenTable)));
        Ok(Put(ht, "Index", "PK_T"));
        Ok(Method(ht, "MoveFirst"));

        Assert.True(BoolValue(Ok(Get(db, "Transactions"))));
        Ok(Method(hs, "Move", 0));
        Assert.False(BoolValue(Ok(Get(hs, "Transactions"))));
        Ok(Method(hd, "Move", 0));
        Assert.True(BoolValue(Ok(Get(hd, "Transactions"))));
        Ok(Method(hf, "Move", 0));
        Assert.False(BoolValue(Ok(Get(hf, "Transactions"))));
        Ok(Method(ht, "Move", 0));
        Assert.True(BoolValue(Ok(Get(ht, "Transactions"))));

        // Participant A commits an update on row ID=1, then Participant B refreshes cache (representing the
        // 7000 ms > PageTimeout pause in e1bba430ef.a1 calls b:80-100):
        // BEFORE Requery, Move(0)+Fields reads pre-commit N=10 on hs/hf and live N=1010 on hd/ht; Transactions stays False/True/False/True.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        Ok(Method(wsA, "CommitTrans"));
        Ok(Method(eng, "Idle", 8));

        Ok(Method(hs, "Move", 0));
        Assert.Equal(10, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(hs, "Fields"))), 1), "Value"))));
        Assert.False(BoolValue(Ok(Get(hs, "Transactions"))));
        Ok(Method(hd, "Move", 0));
        Assert.Equal(1010, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(hd, "Fields"))), 1), "Value"))));
        Assert.True(BoolValue(Ok(Get(hd, "Transactions"))));
        Ok(Method(hf, "Move", 0));
        Assert.Equal(10, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(hf, "Fields"))), 1), "Value"))));
        Assert.False(BoolValue(Ok(Get(hf, "Transactions"))));
        Failure hfMove1PostPublish = Fail(Method(hf, "Move", 1));
        Assert.Equal(FailureKind.NotModelled, hfMove1PostPublish.Kind);
        Assert.StartsWith("NotModelled.Edit.ForwardOnlySelectOverlay:", hfMove1PostPublish.Description, StringComparison.Ordinal);
        Ok(Method(ht, "Move", 0));
        Assert.Equal(1010, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ht, "Fields"))), 1), "Value"))));
        Assert.True(BoolValue(Ok(Get(ht, "Transactions"))));

        // Calls b:101-116: Requery hs, hd, hf -> all observe N=1010; ht.Requery -> DAO 3251.
        Ok(Method(hs, "Requery"));
        Assert.Equal(1010, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(hs, "Fields"))), 1), "Value"))));
        Ok(Method(hd, "Requery"));
        Assert.Equal(1010, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(hd, "Fields"))), 1), "Value"))));
        Ok(Method(hf, "Requery"));
        Assert.Equal(1010, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(hf, "Fields"))), 1), "Value"))));

        Failure htRequery = Fail(Method(ht, "Requery"));
        Assert.Equal(FailureKind.Dao, htRequery.Kind);
        Assert.Equal(3251, htRequery.Number);
        Assert.Equal("DAO.Recordset", htRequery.Source);
        Assert.False(htRequery.PublishesErrorInfo);

        // Participant A rolls back a second update on row ID=1, then Participant B requeries hf -> stays 1010.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        Ok(Method(wsA, "Rollback"));
        Ok(Method(dbA, "Close"));
        Ok(Method(hf, "Requery"));
        Assert.Equal(1010, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(hf, "Fields"))), 1), "Value"))));

        // Named negative neighbour refusals (Gate 4 Finding 4):
        // (a) ForwardOnly Requery and Snapshot Transactions inside an active transaction (depth > 0) stay refused.
        Ok(Method(ws, "BeginTrans"));
        Failure fwdInTxn = Fail(Method(hf, "Requery"));
        Assert.Equal(FailureKind.NotModelled, fwdInTxn.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetRequery:", fwdInTxn.Description, StringComparison.Ordinal);
        Failure snapTxnInTxn = Fail(Get(hs, "Transactions"));
        Assert.Equal(FailureKind.NotModelled, snapTxnInTxn.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetTransactions:", snapTxnInTxn.Description, StringComparison.Ordinal);
        Ok(Method(ws, "Rollback"));

        // (b) DISTINCTROW Snapshot Transactions and dbReadOnly Snapshot Transactions stay refused.
        DispatchObject distinctRowSnap = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT DISTINCTROW ID, N FROM T ORDER BY ID", DbOpenSnapshot)));
        Failure drTxn = Fail(Get(distinctRowSnap, "Transactions"));
        Assert.Equal(FailureKind.NotModelled, drTxn.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetTransactions:", drTxn.Description, StringComparison.Ordinal);
        Ok(Method(distinctRowSnap, "Close"));

        DispatchObject roOptSnap = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot, 4)));
        Failure roOptTxn = Fail(Get(roOptSnap, "Transactions"));
        Assert.Equal(FailureKind.NotModelled, roOptTxn.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetTransactions:", roOptTxn.Description, StringComparison.Ordinal);
        Ok(Method(roOptSnap, "Close"));

        // (b) ForwardOnly Requery without ORDER BY stays refused.
        DispatchObject hfNoOrder = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, N, V FROM T WHERE ID = 1", DbOpenForwardOnly)));
        Failure fwdNoOrder = Fail(Method(hfNoOrder, "Requery"));
        Assert.Equal(FailureKind.NotModelled, fwdNoOrder.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetRequery:", fwdNoOrder.Description, StringComparison.Ordinal);
        Ok(Method(hfNoOrder, "Close"));

        Ok(Method(hs, "Close"));
        Ok(Method(hd, "Close"));
        Ok(Method(hf, "Close"));
        Ok(Method(ht, "Close"));
        Ok(Method(db, "Close"));

        // (c) Read-only ACCDB single-table Snapshot/ForwardOnly Transactions & ForwardOnly Requery stay refused.
        DatabaseObject dbRo = OpenDaoPath(accdbPath, exclusive: false, readOnly: true, engine: eng);
        DispatchObject roSnap = Recover<DispatchObject>(Ok(Method(dbRo, "OpenRecordset", sql, DbOpenSnapshot)));
        DispatchObject roFwd = Recover<DispatchObject>(Ok(Method(dbRo, "OpenRecordset", sql, DbOpenForwardOnly)));
        Failure roSnapTxn = Fail(Get(roSnap, "Transactions"));
        Assert.Equal(FailureKind.NotModelled, roSnapTxn.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetTransactions:", roSnapTxn.Description, StringComparison.Ordinal);
        Failure roFwdTxn = Fail(Get(roFwd, "Transactions"));
        Assert.Equal(FailureKind.NotModelled, roFwdTxn.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetTransactions:", roFwdTxn.Description, StringComparison.Ordinal);
        Failure roFwdReq = Fail(Method(roFwd, "Requery"));
        Assert.Equal(FailureKind.NotModelled, roFwdReq.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetRequery:", roFwdReq.Description, StringComparison.Ordinal);
        Ok(Method(roSnap, "Close"));
        Ok(Method(roFwd, "Close"));
        Ok(Method(dbRo, "Close"));

        // (d) MDB Snapshot/ForwardOnly Transactions & ForwardOnly Requery stay refused.
        string mdbPath = CopyFixture(RTxn1bMainMdbSha, ".mdb");
        DatabaseObject dbMdb = OpenDaoPath(mdbPath, exclusive: false, readOnly: false, engine: eng);
        DispatchObject mdbSnap = Recover<DispatchObject>(Ok(Method(dbMdb, "OpenRecordset", "SELECT ID, V FROM R ORDER BY ID", DbOpenSnapshot)));
        DispatchObject mdbFwd = Recover<DispatchObject>(Ok(Method(dbMdb, "OpenRecordset", "SELECT ID, V FROM R ORDER BY ID", DbOpenForwardOnly)));
        Failure mdbSnapTxn = Fail(Get(mdbSnap, "Transactions"));
        Assert.Equal(FailureKind.NotModelled, mdbSnapTxn.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetTransactions:", mdbSnapTxn.Description, StringComparison.Ordinal);
        Failure mdbFwdTxn = Fail(Get(mdbFwd, "Transactions"));
        Assert.Equal(FailureKind.NotModelled, mdbFwdTxn.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetTransactions:", mdbFwdTxn.Description, StringComparison.Ordinal);
        Failure mdbFwdReq = Fail(Method(mdbFwd, "Requery"));
        Assert.Equal(FailureKind.NotModelled, mdbFwdReq.Kind);
        Assert.StartsWith("NotModelled.QueryRecordsetRequery:", mdbFwdReq.Description, StringComparison.Ordinal);
        Ok(Method(mdbSnap, "Close"));
        Ok(Method(mdbFwd, "Close"));
        Ok(Method(dbMdb, "Close"));
    }

    // =========================================================================
    // 3. r-def-cat-txn/cx-drop-complex-column-then-compact (4becf71f99.a1)
    // =========================================================================

    [Fact]
    public void R_def_cat_txn_cx_drop_complex_column_then_compact_reports_type_18_until_refresh()
    {
        // evidence/r-def-cat-txn/cx-drop-complex-column-then-compact (4becf71f99.a1 calls 3-117):
        // Append complex Tags(109), release fna/tfa/tda/tsa without Refresh, populate rows, inspect
        // TableDefs("T").Fields() (call 69[2].1 -> Type 18, Attr 1), ALTER TABLE T DROP COLUMN Tags (call 73),
        // re-inspect unrefreshed TableDefs("T").Fields() (call 89[2].1 -> still Count 3, Tags Type 18, Attr 1),
        // close, CompactDatabase, reopen read-only -> TableDefs.Count 6, T.Fields.Count 2 (ID, Name).
        string path = TempPath(".accdb");
        string compactedPath = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120, DbLangGeneral, eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))"));

        // Perform calls 5-13 releasing every COM wrapper immediately so no held NewFieldObject lingers.
        AppendComplexFieldAndReleaseAll(db, "T", "Tags", 109);

        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('p1')"));
        Ok(Method(db, "Execute", "INSERT INTO T (Name) VALUES ('p2')"));
        PopulateMultivalueTags(db, "p1", "alpha", "beta");
        PopulateMultivalueTags(db, "p2", "alpha");

        // Recordset.Fields on the same handle BEFORE Refresh still resolves Tags.Type == 109
        // (evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb call 107[1].1).
        DispatchObject rsCheck = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", DbOpenDynaset)));
        DispatchObject rsTags = Item(Recover<DispatchObject>(Ok(Get(rsCheck, "Fields"))), "Tags");
        Assert.Equal((short)109, Int16Value(Ok(Get(rsTags, "Type"))));
        Ok(Method(rsCheck, "Close"));

        // Calls 66-69: unrefreshed TableDef.Fields reports Tags with Type == 18 and Attributes == 1.
        DispatchObject ft1 = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject fd1 = Item(ft1, "T");
        DispatchObject ff1 = Recover<DispatchObject>(Ok(Get(fd1, "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(ff1, "Count"))));
        AssertFieldMeta(ff1, 0, "ID", 4, 17);
        AssertFieldMeta(ff1, 1, "Name", 10, 2);
        AssertFieldMeta(ff1, 2, "Tags", 18, 1);

        // Call 73 on exclusive CreateDatabase session now succeeds per
        // evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb (316ee3e8e7.a1):
        // unrefreshed TableDef.Fields keeps Count == 3 and Tags.Type == 18, then CompactDatabase compacts cleanly to 2 fields.
        Ok(Method(db, "Execute", "ALTER TABLE T DROP COLUMN Tags"));
        Assert.Equal((short)0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Errors"))), "Count"))));

        DispatchObject ftExclAfter = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject ffExclAfter = Recover<DispatchObject>(Ok(Get(Item(ftExclAfter, "T"), "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(ffExclAfter, "Count"))));
        AssertFieldMeta(ffExclAfter, 0, "ID", 4, 17);
        AssertFieldMeta(ffExclAfter, 1, "Name", 10, 2);
        AssertFieldMeta(ffExclAfter, 2, "Tags", 18, 1);
        Ok(Method(db, "Close"));

        string exclCompactedPath = TempPath(".accdb");
        Ok(Method(eng, "CompactDatabase", path, exclCompactedPath, DbLangGeneral, DbVersion120));
        Assert.Equal((short)0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Errors"))), "Count"))));
        DatabaseObject dbExclCompact = OpenDaoPath(exclCompactedPath, exclusive: false, readOnly: true, engine: eng);
        DispatchObject ctExclCompact = Recover<DispatchObject>(Ok(Get(dbExclCompact, "TableDefs")));
        Assert.Equal((short)6, Int16Value(Ok(Get(ctExclCompact, "Count"))));
        DispatchObject ffExclCompact = Recover<DispatchObject>(Ok(Get(Item(ctExclCompact, "T"), "Fields")));
        Assert.Equal((short)2, Int16Value(Ok(Get(ffExclCompact, "Count"))));
        AssertFieldMeta(ffExclCompact, 0, "ID", 4, 17);
        AssertFieldMeta(ffExclCompact, 1, "Name", 10, 2);
        Ok(Method(dbExclCompact, "Close"));

        // Shared-session end-to-end replay: DAO-appended complex column reports Type == 18 BEFORE DROP,
        // keeps Count == 3 and Type == 18 AFTER unrefreshed SQL DROP COLUMN, and compacts cleanly to 2 fields.
        string sharedPath = TempPath(".accdb");
        DatabaseObject dbSeed = CreateDaoDatabase(sharedPath, DbVersion120, DbLangGeneral, eng);
        Ok(Method(dbSeed, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))"));
        Ok(Method(dbSeed, "Close"));

        DatabaseObject dbShared = OpenDaoPath(sharedPath, exclusive: false, readOnly: false, engine: eng);
        AppendComplexFieldAndReleaseAll(dbShared, "T", "Tags", 109);
        Ok(Method(dbShared, "Execute", "INSERT INTO T (Name) VALUES ('p1')"));
        Ok(Method(dbShared, "Execute", "INSERT INTO T (Name) VALUES ('p2')"));
        PopulateMultivalueTags(dbShared, "p1", "alpha", "beta");
        PopulateMultivalueTags(dbShared, "p2", "alpha");

        DispatchObject sft1 = Recover<DispatchObject>(Ok(Get(dbShared, "TableDefs")));
        DispatchObject sff1 = Recover<DispatchObject>(Ok(Get(Item(sft1, "T"), "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(sff1, "Count"))));
        AssertFieldMeta(sff1, 0, "ID", 4, 17);
        AssertFieldMeta(sff1, 1, "Name", 10, 2);
        AssertFieldMeta(sff1, 2, "Tags", 18, 1);

        Ok(Method(dbShared, "Execute", "ALTER TABLE T DROP COLUMN Tags"));
        Assert.Equal((short)0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Errors"))), "Count"))));

        DispatchObject sft2 = Recover<DispatchObject>(Ok(Get(dbShared, "TableDefs")));
        DispatchObject sff2 = Recover<DispatchObject>(Ok(Get(Item(sft2, "T"), "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(sff2, "Count"))));
        AssertFieldMeta(sff2, 0, "ID", 4, 17);
        AssertFieldMeta(sff2, 1, "Name", 10, 2);
        AssertFieldMeta(sff2, 2, "Tags", 18, 1);
        Ok(Method(dbShared, "Close"));

        // CompactDatabase + reopen read-only -> TableDefs.Count 6, T.Fields.Count 2 (ID, Name).
        Ok(Method(eng, "CompactDatabase", sharedPath, compactedPath, DbLangGeneral, DbVersion120));
        Assert.Equal((short)0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Errors"))), "Count"))));
        DatabaseObject dbCompact = OpenDaoPath(compactedPath, exclusive: false, readOnly: true, engine: eng);
        DispatchObject ct3 = Recover<DispatchObject>(Ok(Get(dbCompact, "TableDefs")));
        Assert.Equal((short)6, Int16Value(Ok(Get(ct3, "Count"))));
        DispatchObject ff3 = Recover<DispatchObject>(Ok(Get(Item(ct3, "T"), "Fields")));
        Assert.Equal((short)2, Int16Value(Ok(Get(ff3, "Count"))));
        AssertFieldMeta(ff3, 0, "ID", 4, 17);
        AssertFieldMeta(ff3, 1, "Name", 10, 2);
        Ok(Method(dbCompact, "Close"));

        // Companion check (evidence/r-fix-cat-txn/cx-drop-complex-column-refreshed fbd01cceae.a1 calls 67-71):
        // after Fields.Refresh() on the same handle before DROP, Tags.Type transitions from 18 -> 109.
        string pathRef = TempPath(".accdb");
        DatabaseObject dbRef = CreateDaoDatabase(pathRef, DbVersion120, DbLangGeneral, eng);
        Ok(Method(dbRef, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))"));
        AppendComplexFieldAndReleaseAll(dbRef, "T", "Tags", 109);
        DispatchObject refTds = Recover<DispatchObject>(Ok(Get(dbRef, "TableDefs")));
        DispatchObject refTd = Item(refTds, "T");
        DispatchObject refFlds = Recover<DispatchObject>(Ok(Get(refTd, "Fields")));
        AssertFieldMeta(refFlds, 2, "Tags", 18, 1);
        Ok(Method(refFlds, "Refresh"));
        AssertFieldMeta(refFlds, 2, "Tags", 109, 1);
        Ok(Method(dbRef, "Close"));
    }

    // =========================================================================
    // 4. Bonus: r-oledb-odbc/txn-ddl-rollback (b6e0df0330.a1) single-connection replay
    // =========================================================================

    [Fact]
    public void R_oledb_odbc_txn_ddl_rollback_single_connection_verbatim_replay()
    {
        // evidence/r-oledb-odbc/txn-ddl-rollback (b6e0df0330.a1 calls 1-107):
        // Full rollback + second BeginTrans + ALTER TABLE Items ADD COLUMN Extra2 TEXT(5) + CommitTrans
        // on a single ADODB.Connection against r-oledb-odbc-v2-accdb.accdb.
        string path = CopyFixture(ROledbOdbcV2AccdbSha, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path);
        Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));

        // Txn 1 (Rollback): CREATE TABLE TxnDdl + INSERT + ALTER TABLE Items ADD COLUMN Extra1 TEXT(5).
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "CREATE TABLE TxnDdl (ID LONG)", Missing(), 129));
        Ok(Method(cn, "Execute", "INSERT INTO TxnDdl VALUES (1)", Missing(), 129));
        Ok(Method(cn, "Execute", "ALTER TABLE Items ADD COLUMN Extra1 TEXT(5)", Missing(), 129));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));

        List<(string Name, string Type)> inTxn1 = ReadOpenSchemaTables(cn);
        Assert.Equal(13, inTxn1.Count);
        Assert.Contains(("TxnDdl", "TABLE"), inTxn1);
        Assert.Equal(17, ReadSelectFieldCount(cn, "SELECT * FROM Items WHERE 1 = 0"));
        Assert.Equal(1, ReadSingleInt32(cn, "SELECT COUNT(*) AS Cnt FROM TxnDdl"));

        // RollbackTrans: TxnDdl disappears, Items returns to 16 columns, SELECT TxnDdl fails 0x80040E37 / 3078.
        Ok(Method(cn, "RollbackTrans"));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
        List<(string Name, string Type)> afterRb = ReadOpenSchemaTables(cn);
        Assert.Equal(12, afterRb.Count);
        Assert.DoesNotContain(afterRb, t => string.Equals(t.Name, "TxnDdl", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(16, ReadSelectFieldCount(cn, "SELECT * FROM Items WHERE 1 = 0"));

        Failure missTxnDdl = Fail(Method(cn, "Execute", "SELECT COUNT(*) AS Cnt FROM TxnDdl", Missing(), 1));
        Assert.Equal(unchecked((int)0x80040E37), missTxnDdl.Scode);
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Item(errs, 0);
        Assert.Equal(unchecked((int)0x80040E37), Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal("3078", TextValue(Ok(Get(err0, "SQLState"))));
        Assert.Equal(-524420377, Int32Value(Ok(Get(err0, "NativeError"))));
        Assert.Equal(5003011, Int32Value(Ok(Get(err0, "HelpContext"))));
        Ok(Method(errs, "Clear"));
        Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));

        // Txn 2 (Commit) on the SAME Connection: CREATE TABLE TxnDdl + INSERT + ALTER TABLE Items ADD COLUMN Extra2 TEXT(5).
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "CREATE TABLE TxnDdl (ID LONG)", Missing(), 129));
        Ok(Method(cn, "Execute", "INSERT INTO TxnDdl VALUES (1)", Missing(), 129));
        Ok(Method(cn, "Execute", "ALTER TABLE Items ADD COLUMN Extra2 TEXT(5)", Missing(), 129));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));

        List<(string Name, string Type)> inTxn2 = ReadOpenSchemaTables(cn);
        Assert.Equal(13, inTxn2.Count);
        Assert.Contains(("TxnDdl", "TABLE"), inTxn2);
        Assert.Equal(17, ReadSelectFieldCount(cn, "SELECT * FROM Items WHERE 1 = 0"));
        Assert.Equal(1, ReadSingleInt32(cn, "SELECT COUNT(*) AS Cnt FROM TxnDdl"));

        // CommitTrans: TxnDdl and Extra2 persist, Errors.Count == 0.
        Ok(Method(cn, "CommitTrans"));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
        List<(string Name, string Type)> afterCommit = ReadOpenSchemaTables(cn);
        Assert.Equal(13, afterCommit.Count);
        Assert.Contains(("TxnDdl", "TABLE"), afterCommit);
        Assert.Equal(17, ReadSelectFieldCount(cn, "SELECT * FROM Items WHERE 1 = 0"));
        Assert.Equal(1, ReadSingleInt32(cn, "SELECT COUNT(*) AS Cnt FROM TxnDdl"));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
        Ok(Method(cn, "Close"));
    }

    private void AppendComplexFieldAndReleaseAll(DatabaseObject db, string tableName, string fieldName, int daoType)
    {
        nint tsaPtr = Ok(Get(db, "TableDefs")).Scalar.Pointer;
        DispatchObject tsa = ComObject.Recover<DispatchObject>(tsaPtr);
        nint tdaPtr = Ok(Get(tsa, "Item", tableName)).Scalar.Pointer;
        DispatchObject tda = ComObject.Recover<DispatchObject>(tdaPtr);
        nint fnaPtr = Ok(Method(tda, "CreateField", fieldName, daoType)).Scalar.Pointer;
        nint tfaPtr = Ok(Get(tda, "Fields")).Scalar.Pointer;
        DispatchObject tfa = ComObject.Recover<DispatchObject>(tfaPtr);

        NativeVariant arg = default;
        arg.Vt = (ushort)VarType.Dispatch;
        arg.Pointer = fnaPtr;
        Ok(tfa.Run(tfa.Declaration.Member("Append", InvokeKind.Method), [(nint)(&arg)]));

        Marshal.Release(fnaPtr);
        Marshal.Release(tfaPtr);
        Marshal.Release(tdaPtr);
        Marshal.Release(tsaPtr);
    }

    private void PopulateMultivalueTags(DatabaseObject db, string parentName, params string[] tags)
    {
        DispatchObject fp = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", $"SELECT * FROM T WHERE Name = '{parentName}'", DbOpenDynaset)));
        Ok(Method(fp, "Edit"));
        DispatchObject fc = Item(Recover<DispatchObject>(Ok(Get(fp, "Fields"))), "Tags");
        DispatchObject fh = Recover<DispatchObject>(Ok(Get(fc, "Value")));
        DispatchObject fv = Item(Recover<DispatchObject>(Ok(Get(fh, "Fields"))), "Value");
        foreach (string tag in tags)
        {
            Ok(Method(fh, "AddNew"));
            Ok(Put(fv, "Value", tag));
            Ok(Method(fh, "Update"));
        }
        Ok(Method(fh, "Close"));
        Ok(Method(fp, "Update"));
        Ok(Method(fp, "Close"));
    }

    private void AssertFieldMeta(DispatchObject fields, int ordinal, string expectedName, short expectedType, int expectedAttributes)
    {
        DispatchObject f = Item(fields, ordinal);
        Assert.Equal(expectedName, TextValue(Ok(Get(f, "Name"))));
        Assert.Equal(expectedType, Int16Value(Ok(Get(f, "Type"))));
        Assert.Equal(expectedAttributes, Int32Value(Ok(Get(f, "Attributes"))));
    }

    private List<(string Name, string Type)> ReadOpenSchemaTables(AdoConnectionObject cn)
    {
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 20)));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
        var result = new List<(string Name, string Type)>();
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal(9, Int32Value(Ok(Get(flds, "Count"))));
            result.Add((TextValue(Ok(Get(Item(flds, 2), "Value"))), TextValue(Ok(Get(Item(flds, 3), "Value")))));
            Ok(Method(rs, "MoveNext"));
        }
        Ok(Method(rs, "Close"));
        return result;
    }

    private int ReadSelectFieldCount(AdoConnectionObject cn, string sql)
    {
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", sql, Missing(), 1)));
        int count = Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Count")));
        Ok(Method(rs, "Close"));
        return count;
    }

    private int ReadSingleInt32(AdoConnectionObject cn, string sql)
    {
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", sql, Missing(), 1)));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        int value = Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), 0), "Value")));
        Ok(Method(rs, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
        Ok(Method(rs, "Close"));
        return value;
    }
}
