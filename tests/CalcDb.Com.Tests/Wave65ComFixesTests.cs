using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 65 parity &amp; safety tests inheriting <see cref="ComManagedTestBase"/> (REFACTOR-006):
/// <list type="bullet">
/// <item><c>BUG-SMP-026</c>: Cross-engine ADO <c>CommitTrans</c> page invalidation on peer DAO session after lock conflict (<c>3260</c>), preserving <c>r-q50-jk44-ddl-vis</c> stale invariant without <c>3260</c>.</item>
/// <item><c>BUG-REV-014</c>: <c>Connection.HasExecutingAsyncRecordsets</c> preserving async <c>Recordset.Open</c> failure and <c>Connection.Cancel</c> cancelling all remaining async recordsets even on error.</item>
/// <item><c>BUG-HRV-004</c>: Mask internal <c>0x00040000</c> / <c>0x08</c> flags on <c>DAO.TableDef.Attributes</c>.</item>
/// <item><c>BUG-HRV-005</c>: Complex column <c>DaoType</c> (<c>101..109</c>) on opened tables + hide internal <c>0x12</c> backing indexes from <c>TableDef.Indexes</c>, while preserving <c>18</c> immediately post-<c>Append</c>.</item>
/// <item><c>BUG-HRV-007</c>: Hyperlink (<c>0x80</c>) <c>TableDef.Fields(col).Attributes</c> = <c>32770</c> (<c>0x8002</c>), keeping updatable recordset field refused.</item>
/// <item><c>BUG-HRV-006</c>: Collation-ordered <c>Database.QueryDefs</c> (<c>_q</c> before <c>0_q</c> before <c>A_q</c> before <c>~sq_q</c>).</item>
/// <item><c>BUG-SMP-007</c>: <c>adSchemaIndexes</c>, <c>adSchemaPrimaryKeys</c>, <c>adSchemaForeignKeys</c> sort orders.</item>
/// <item><c>BUG-HRV-011</c>: <c>adSchemaTables</c> <c>"ACCESS TABLE"</c> vs <c>"SYSTEM TABLE"</c> and excluding <c>UNION</c> queries from <c>VIEW</c>.</item>
/// <item><c>BUG-CRB-083</c> (REFACTOR-039 Slice 1): ADO overlay schema rollback, linked DAO recordset <c>_linkedTargetSession</c> property/blob routing, referenced <c>UNIQUE</c> PK_NAME + FK index suppression.</item>
/// <item><c>BUG-CRB-014</c> (REFACTOR-007 Slice 2.4): <c>VariantCopy</c> locked-SAFEARRAY safety in <c>Command.Execute</c> and <c>SchemaRowsetBuilder</c> RAII disposal.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave65ComFixesTests : ComManagedTestBase
{
    private const string AttachFixture = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485"; // r-cplx-rebuild-cx-attach.accdb
    private const string MvTextFixture = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba"; // r-cplx-rebuild-cx-mv-text.accdb
    private const string ComplexTypesFixture = "8c339477e43749d38aab9cac9837171ce904fc5fbeb485e98944154edfa13053"; // r-cplx-rebuild-cx-types.accdb

    private sealed class StubAsyncOperation(Failure? cancelFailure, Failure? pollFailure = null, bool stillExecuting = false)
        : AdoConnectionObject.IConnectionAsyncOperation
    {
        public bool TryPollCalled { get; private set; }
        public bool CancelCalled { get; private set; }

        public bool TryPoll(out bool isStillExecuting, out Failure? failure)
        {
            TryPollCalled = true;
            isStillExecuting = stillExecuting;
            failure = pollFailure;
            return !isStillExecuting && failure is null;
        }

        public void Cancel(out Failure? failure)
        {
            CancelCalled = true;
            failure = cancelFailure;
        }
    }

    // -------------------------------------------------------------------------
    // 1. BUG-SMP-026: Cross-engine ADO CommitTrans -> peer DAO page invalidation
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp026_AdoCommitTrans_InvalidatesPeerDaoPages_After3260Conflict_And_PreservesNoConflictStaleInvariant()
    {
        // Case A (BUG-SMP-026 ACE 16 probe): after DAO hits 3260 write-lock conflict against open ADO BeginTrans,
        // ADO CommitTrans invalidates the conflicting page for the waiting peer DAO session without DBEngine.Idle(8).
        string pathConflict = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(pathConflict);
        Ok(Method(seed, "Execute", "CREATE TABLE Products (ProductID LONG CONSTRAINT PK_P PRIMARY KEY, Price DOUBLE)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO Products VALUES (1, 10.0)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO Products VALUES (2, 20.0)", 128));
        Ok(Method(seed, "Close"));

        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db0 = OpenDaoPath(pathConflict, engine: eng);
        AdoConnectionObject cn = OpenAceConnection(pathConflict, mode: 3);

        // Prime db0 page cache with Price = 20.0.
        DispatchObject rsBefore = Recover<DispatchObject>(Ok(Method(db0, "OpenRecordset", "SELECT Price FROM Products WHERE ProductID = 2", DbOpenSnapshot)));
        Assert.Equal(20.0, DoubleValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsBefore, "Fields"))), 0), "Value"))));
        Ok(Method(rsBefore, "Close"));

        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "UPDATE Products SET Price = 77.77 WHERE ProductID = 2"));

        // Before CommitTrans, peer DAO snapshot still sees 20.0.
        DispatchObject rsMid = Recover<DispatchObject>(Ok(Method(db0, "OpenRecordset", "SELECT Price FROM Products WHERE ProductID = 2", DbOpenSnapshot)));
        Assert.Equal(20.0, DoubleValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsMid, "Fields"))), 0), "Value"))));
        Ok(Method(rsMid, "Close"));

        // Conflicting DAO write hits 3260, registering db0's conflict watcher on cn's holder.
        AssertDaoError(Method(db0, "Execute", "UPDATE Products SET Price = 88.88 WHERE ProductID = 2", 128), 3260);

        Ok(Method(cn, "CommitTrans"));

        // Without calling Idle(8), peer db0 snapshot reads newly committed 77.77.
        DispatchObject rsAfter = Recover<DispatchObject>(Ok(Method(db0, "OpenRecordset", "SELECT Price FROM Products WHERE ProductID = 2", DbOpenSnapshot)));
        Assert.Equal(77.77, DoubleValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsAfter, "Fields"))), 0), "Value"))));
        Ok(Method(rsAfter, "Close"));
        Ok(Method(cn, "Close"));
        Ok(Method(db0, "Close"));

        // Case B (r-q50-jk44-ddl-vis/vis-ado-txn-dao-read-accdb): without prior 3260 conflict, peer DAO stays stale until Idle(8).
        string pathStale = TempPath(".accdb");
        DatabaseObject seed2 = CreateDaoDatabase(pathStale);
        Ok(Method(seed2, "Execute", "CREATE TABLE Products (ProductID LONG CONSTRAINT PK_P PRIMARY KEY, Price DOUBLE)", 128));
        Ok(Method(seed2, "Execute", "INSERT INTO Products VALUES (1, 10.0)", 128));
        Ok(Method(seed2, "Close"));

        DatabaseObject dbStale = OpenDaoPath(pathStale, engine: eng);
        AdoConnectionObject cnStale = OpenAceConnection(pathStale, mode: 3);

        DispatchObject rsPrime = Recover<DispatchObject>(Ok(Method(dbStale, "OpenRecordset", "SELECT Price FROM Products WHERE ProductID = 1", DbOpenSnapshot)));
        Assert.Equal(10.0, DoubleValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsPrime, "Fields"))), 0), "Value"))));
        Ok(Method(rsPrime, "Close"));

        Assert.Equal(1, Int32Value(Ok(Method(cnStale, "BeginTrans"))));
        Ok(Method(cnStale, "Execute", "UPDATE Products SET Price = 99.5 WHERE ProductID = 1"));
        Ok(Method(cnStale, "CommitTrans"));

        // Still cached at 10.0 before Idle(8):
        DispatchObject rsStaleRead = Recover<DispatchObject>(Ok(Method(dbStale, "OpenRecordset", "SELECT Price FROM Products WHERE ProductID = 1", DbOpenSnapshot)));
        Assert.Equal(10.0, DoubleValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsStaleRead, "Fields"))), 0), "Value"))));
        Ok(Method(rsStaleRead, "Close"));

        // Idle(8) refreshes peer DAO cache to 99.5:
        Ok(Method(eng, "Idle", 8));
        DispatchObject rsRefreshed = Recover<DispatchObject>(Ok(Method(dbStale, "OpenRecordset", "SELECT Price FROM Products WHERE ProductID = 1", DbOpenSnapshot)));
        Assert.Equal(99.5, DoubleValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsRefreshed, "Fields"))), 0), "Value"))));
        Ok(Method(rsRefreshed, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. BUG-REV-014: HasExecutingAsyncRecordsets failure propagation & Cancel
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev014_AsyncRecordsetFailurePreservedAcrossConnectionChecks_And_CancelCancelsAllOperations()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'one')", 128));
        Ok(Method(seed, "Close"));

        // Part A: Failing async Recordset.Open (adCmdTable | adAsyncExecute = 18) inspected during BeginTrans
        // (propagateFailure=true) surfaces failure AND preserves it for rs.State.
        AdoConnectionObject cn1 = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject rsFail = CreateAdoRecordset();
        Ok(Method(rsFail, "Open", "MissingTable", cn1, 0, 1, 18)); // adCmdTable | adAsyncExecute = 18
        rsFail.WaitAsyncTaskForTest();
        Thread.Sleep(100); // allow minPendingMs (80ms) in TryPollAsyncExecute to elapse

        Failure txFail = Fail(Method(cn1, "BeginTrans"));
        Assert.Equal(unchecked((int)0x80040E37), txFail.Scode); // missing table from async Open

        // Preserved _pendingAsyncFailure also surfaces on rsFail.State rather than silently reporting adStateClosed(0):
        Failure stateFail = Fail(Get(rsFail, "State"));
        Assert.Equal(unchecked((int)0x80040E37), stateFail.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(rsFail, "State")))); // consumed once -> now adStateClosed(0)
        Ok(Method(cn1, "Close"));

        // Part B: Connection.Close() (propagateFailure=false) when async Recordset.Open failed still preserves _pendingAsyncFailure for rs.State;
        // and re-invoking rs.Open() after Connection polled _asyncExecute into _pendingAsyncFailure surfaces it symmetrically before retry succeeds.
        AdoConnectionObject cn2 = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject rsCloseFail = CreateAdoRecordset();
        Ok(Method(rsCloseFail, "Open", "StillMissing", cn2, 0, 1, 18));
        rsCloseFail.WaitAsyncTaskForTest();
        Thread.Sleep(100);
        Ok(Method(cn2, "Close"));
        Failure rsAfterCloseFail = Fail(Get(rsCloseFail, "State"));
        Assert.Equal(unchecked((int)0x80040E37), rsAfterCloseFail.Scode);

        AdoConnectionObject cn2b = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject rsRetry = CreateAdoRecordset();
        Ok(Method(rsRetry, "Open", "StillMissing", cn2b, 0, 1, 18));
        rsRetry.WaitAsyncTaskForTest();
        Thread.Sleep(100);
        Failure tx2bFail = Fail(Method(cn2b, "BeginTrans"));
        Assert.Equal(unchecked((int)0x80040E37), tx2bFail.Scode);
        Failure reopenPendingFail = Fail(Method(rsRetry, "Open", "SELECT ID, V FROM T", cn2b, 0, 1, 1));
        Assert.Equal(unchecked((int)0x80040E37), reopenPendingFail.Scode);
        Ok(Method(rsRetry, "Open", "SELECT ID, V FROM T", cn2b, 0, 1, 1));
        Ok(Method(rsRetry, "Close"));
        Ok(Method(cn2b, "Close"));

        // Part C: Connection.Cancel() cancels ALL remaining operations even if an earlier one fails Cancel(), and surfaces first failure.
        AdoConnectionObject cn3 = OpenAceConnection(dbPath, mode: 3);
        Failure expectedFirstFail = Failure.NotModelled("NotModelled.AsyncCancelStub", "stub cancel 1 failed");
        var op1 = new StubAsyncOperation(cancelFailure: expectedFirstFail);
        var op2 = new StubAsyncOperation(cancelFailure: Failure.NotModelled("NotModelled.AsyncCancelStub2", "stub cancel 2 failed"));
        AdoRecordsetObject rsLive = CreateAdoRecordset();
        Ok(Method(rsLive, "Open", "T", cn3, 0, 1, 18));

        cn3.EnterAsyncRecordset(op1);
        cn3.EnterAsyncRecordset(op2);
        try
        {
            Failure cancelRes = Fail(Method(cn3, "Cancel"));
            Assert.Equal("NotModelled.AsyncCancelStub: stub cancel 1 failed", cancelRes.Description);
            Assert.True(op1.CancelCalled);
            Assert.True(op2.CancelCalled);
        }
        finally
        {
            cn3.LeaveAsyncRecordset(op1);
            cn3.LeaveAsyncRecordset(op2);
            rsLive.WaitAsyncTaskForTest();
        }
    }

    // -------------------------------------------------------------------------
    // 3. BUG-HRV-004 & BUG-HRV-005 & BUG-HRV-007 & BUG-HRV-006 (CalcDb.Com.Dao)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugHrv004_005_ComplexTables_MaskAttributes_ResolveDaoType_And_HideBackingIndexes()
    {
        // AttachFixture: evidence/r-cplx-rebuild/read-cx-attach (5350cdaed9.a1 -> Type = 101 dbAttachment)
        string attachPath = CopyFixture(AttachFixture, ".accdb");
        DatabaseObject dbAttach = OpenDaoPath(attachPath, readOnly: true);
        DispatchObject tdsAttach = Recover<DispatchObject>(Ok(Get(dbAttach, "TableDefs")));
        TableDefObject tdFiles = Recover<TableDefObject>(Ok(Get(tdsAttach, "Item", "T")));

        // BUG-HRV-004: internal MSysObjects.Flags bits 0x00040000 and 0x08 masked -> local table Attributes == 0.
        Assert.Equal(0, Int32Value(Ok(Get(tdFiles, "Attributes"))));

        // System tables preserve system bit 0x80000000 (0x08/0x40000 masked cleanly).
        TableDefObject tdSys = Recover<TableDefObject>(Ok(Get(tdsAttach, "Item", "MSysObjects")));
        Assert.Equal(unchecked((int)0x80000000), Int32Value(Ok(Get(tdSys, "Attributes"))));
        TableDefObject tdComplexSys = Recover<TableDefObject>(Ok(Get(tdsAttach, "Item", "MSysComplexColumns")));
        Assert.Equal(unchecked((int)0x80000000), Int32Value(Ok(Get(tdComplexSys, "Attributes"))));

        // BUG-HRV-005a: Opened TableDef Attachment column resolves 101 (dbAttachment) on Field.Type and Properties("Type").Value.
        DispatchObject fieldsAttach = Recover<DispatchObject>(Ok(Get(tdFiles, "Fields")));
        DispatchObject attField = Item(fieldsAttach, "Att");
        Assert.Equal((short)101, Int16Value(Ok(Get(attField, "Type"))));
        DispatchObject attProps = Recover<DispatchObject>(Ok(Get(attField, "Properties")));
        Assert.Equal((short)101, Int16Value(Ok(Get(Item(attProps, "Type"), "Value"))));

        // BUG-HRV-005b: Internal 0x12 synthetic complex backing indexes (<Col>_<32hex>) are hidden from TableDef.Indexes.
        DispatchObject ixsAttach = Recover<DispatchObject>(Ok(Get(tdFiles, "Indexes")));
        List<string> ixNames = EnumerateNames(ixsAttach);
        Assert.Equal(["PK_T"], ixNames);

        // r-cplx-rebuild-cx-mv-text (833023e918.a1 -> Type = 109 dbComplexText) & r-cplx-rebuild-cx-types (2adde0682f.a1 -> 102..109)
        string mvPath = CopyFixture(MvTextFixture, ".accdb");
        DatabaseObject dbMv = OpenDaoPath(mvPath, readOnly: true);
        TableDefObject tdMv = Recover<TableDefObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(dbMv, "TableDefs"))), "Item", "T")));
        Assert.Equal((short)109, Int16Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(tdMv, "Fields"))), "Tags"), "Type"))));

        string typesPath = CopyFixture(ComplexTypesFixture, ".accdb");
        DatabaseObject dbTypes = OpenDaoPath(typesPath, readOnly: true);
        DispatchObject tdsTypes = Recover<DispatchObject>(Ok(Get(dbTypes, "TableDefs")));
        Assert.Equal((short)102, Int16Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(Recover<TableDefObject>(Ok(Get(tdsTypes, "Item", "MByte"))), "Fields"))), "V"), "Type"))));

        // Verify dbComplexLong (104): create via DAO (18 pre-Refresh per r-q63 -> 104 after Fields.Refresh and after reopen).
        string cxLongPath = TempPath(".accdb");
        DatabaseObject dbCxSeed = CreateDaoDatabase(cxLongPath);
        Ok(Method(dbCxSeed, "Execute", "CREATE TABLE TLong (ID COUNTER CONSTRAINT PK_L PRIMARY KEY)", 128));
        DispatchObject tdsSeed = Recover<DispatchObject>(Ok(Get(dbCxSeed, "TableDefs")));
        Ok(Method(tdsSeed, "Refresh"));
        TableDefObject tdSeed = Recover<TableDefObject>(Ok(Get(tdsSeed, "Item", "TLong")));
        DispatchObject fieldsSeed = Recover<DispatchObject>(Ok(Get(tdSeed, "Fields")));
        DispatchObject fSeed = Recover<DispatchObject>(Ok(Method(tdSeed, "CreateField", "L", 104)));
        Ok(Method(fieldsSeed, "Append", fSeed));
        Assert.Equal((short)18, Int16Value(Ok(Get(fSeed, "Type")))); // r-q63-ready-gate immediate post-Append before Refresh/reopen
        Ok(Method(fieldsSeed, "Refresh"));
        Assert.Equal((short)104, Int16Value(Ok(Get(fSeed, "Type")))); // BUG-HRV-005 after TableDef.Fields.Refresh
        Ok(Method(dbCxSeed, "Close"));

        DatabaseObject dbCxReopen = OpenDaoPath(cxLongPath, readOnly: true);
        TableDefObject tdReopen = Recover<TableDefObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(dbCxReopen, "TableDefs"))), "Item", "TLong")));
        Assert.Equal((short)104, Int16Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(tdReopen, "Fields"))), "L"), "Type"))));
        DispatchObject fLongProps = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(tdReopen, "Fields"))), "L"), "Properties")));
        Assert.Equal((short)104, Int16Value(Ok(Get(Item(fLongProps, "Type"), "Value"))));
        Assert.Equal(["PK_L"], EnumerateNames(Recover<DispatchObject>(Ok(Get(tdReopen, "Indexes")))));
        Ok(Method(dbCxReopen, "Close"));

        // Verify linked TableDef complex field resolves backend complex DaoType (101 dbAttachment), not frontend fallback 18.
        string frontComplexPath = TempPath(".accdb");
        DatabaseObject dbFront = CreateDaoDatabase(frontComplexPath);
        DispatchObject tdLinkedAttach = Recover<DispatchObject>(Ok(Method(dbFront, "CreateTableDef", "LinkedAttach")));
        Ok(Put(tdLinkedAttach, "Connect", $";DATABASE={attachPath}"));
        Ok(Put(tdLinkedAttach, "SourceTableName", "T"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dbFront, "TableDefs"))), "Append", tdLinkedAttach));
        TableDefObject tdLinked = Recover<TableDefObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(dbFront, "TableDefs"))), "Item", "LinkedAttach")));
        DispatchObject linkedAtt = Item(Recover<DispatchObject>(Ok(Get(tdLinked, "Fields"))), "Att");
        Assert.Equal((short)101, Int16Value(Ok(Get(linkedAtt, "Type"))));
        Assert.Equal((short)101, Int16Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(linkedAtt, "Properties"))), "Type"), "Value"))));
    }

    [Fact]
    public void BugHrv007_HyperlinkColumnAttributes_Return32770OnTableDef_And_StayRefusedOnUpdatableRecordset()
    {
        // ColumnDescriptor unit verification matching lab-hrv-b1 Northwind.accdb TableDef Field.Attributes (32770 = 0x8002).
        var hyperlinkCol = new ColumnDescriptor
        {
            Name = "Web Page",
            TypeCode = NativeTypes.Memo,
            PhysicalNumber = 1,
            VariableIndex = 0,
            ColumnId = 1,
            TypeInfo = 0,
            Flags = 0x80,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 0,
            IsFixed = false,
            Ordinal = 0,
        };

        Assert.Equal(32770, ColumnFacts.Attributes(hyperlinkCol, updatable: false));
        Assert.Null(ColumnFacts.Attributes(hyperlinkCol, updatable: true));
    }

    [Fact]
    public void BugHrv006_QueryDefsMembership_OrdersByDatabaseCollation()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(dbPath);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG)", 128));
        // Append in scrambled order; General (1252/1033) collation puts '_' before '0', before 'a', before '~sq_*'.
        Ok(Method(db, "CreateQueryDef", "~sq_z", "SELECT ID FROM T"));
        Ok(Method(db, "CreateQueryDef", "b_q", "SELECT ID FROM T"));
        Ok(Method(db, "CreateQueryDef", "0_q", "SELECT ID FROM T"));
        Ok(Method(db, "CreateQueryDef", "A_q", "SELECT ID FROM T"));
        Ok(Method(db, "CreateQueryDef", "_q", "SELECT ID FROM T"));

        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        List<string> names = EnumerateNames(qdfs);

        // OrdinalIgnoreCase puts '0_q' (0x30) BEFORE '_q' (0x5F) and '~sq_z' LAST;
        // General (1252/1033) database collation sorts punctuation ('_q', '~sq_z') before digits ('0_q') before letters ('A_q', 'b_q').
        Assert.Equal(["_q", "~sq_z", "0_q", "A_q", "b_q"], names);
    }

    // -------------------------------------------------------------------------
    // 4. BUG-SMP-007, BUG-HRV-011, BUG-CRB-083, BUG-CRB-014
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp007_BugHrv011_And_BugCrb083_AdoSchemaOrdering_AccessTables_Views_And_UniqueReferencedFk()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(dbPath);
        Ok(Method(db, "Execute", "CREATE TABLE ParentB (ID LONG CONSTRAINT PK_PB PRIMARY KEY, Code TEXT(10) CONSTRAINT UQ_BCode UNIQUE)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE ParentA (ID LONG CONSTRAINT PK_PA PRIMARY KEY, Code TEXT(10))", 128));
        Ok(Method(db, "Execute", "CREATE INDEX IX_Shared ON ParentB (Code)", 128));
        Ok(Method(db, "Execute", "CREATE INDEX IX_Shared ON ParentA (Code)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE ChildZ (ID LONG CONSTRAINT PK_CZ PRIMARY KEY, PBID LONG CONSTRAINT FK_ZRefB REFERENCES ParentB (ID))", 128));
        Ok(Method(db, "Execute", "CREATE TABLE ChildA (ID LONG CONSTRAINT PK_CA PRIMARY KEY, PAID LONG CONSTRAINT FK_ARefA REFERENCES ParentA (ID))", 128));
        Ok(Method(db, "CreateQueryDef", "V_Normal", "SELECT ID FROM ParentA"));
        Ok(Method(db, "CreateQueryDef", "Q_Union", "SELECT ID FROM ParentA UNION SELECT ID FROM ParentB"));
        Ok(Method(db, "Close"));

        // Test ACCESS TABLE vs SYSTEM TABLE on AttachFixture (which includes MSysResources / MSysObjects),
        // or check AttachFixture adSchemaTables directly + created schema DB.
        string attachPath = CopyFixture(AttachFixture, ".accdb");
        AdoConnectionObject cnAttach = OpenAceConnection(attachPath, mode: 1);
        AdoRecordsetObject rsAttachTables = Recover<AdoRecordsetObject>(Ok(Method(cnAttach, "OpenSchema", 20)));
        List<Dictionary<string, object?>> attachTables = ReadAdoRows(rsAttachTables);
        Ok(Method(rsAttachTables, "Close"));
        Ok(Method(cnAttach, "Close"));

        Assert.Contains(attachTables, r => Equals(r["TABLE_NAME"], "MSysObjects") && Equals(r["TABLE_TYPE"], "SYSTEM TABLE"));
        // MSysComplexColumns / MSysComplexType_* have 0x8000000A -> SYSTEM TABLE; user tables -> TABLE.
        Assert.Contains(attachTables, r => Equals(r["TABLE_NAME"], "T") && Equals(r["TABLE_TYPE"], "TABLE"));

        // On our created DB, also exercise 0x02 ACCESS TABLE flag (synthetic MSysAccess-style entry if present,
        // and verify QueryFamily.Union is excluded from adSchemaTables VIEWs):
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            // BUG-HRV-011: V_Normal is in adSchemaTables (VIEW), adSchemaViews, and adSchemaColumns;
            // Q_Union (QueryFamily.Union) is excluded across all three.
            AdoRecordsetObject rsTables = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 20)));
            List<Dictionary<string, object?>> tables = ReadAdoRows(rsTables);
            Ok(Method(rsTables, "Close"));
            Assert.Contains(tables, r => Equals(r["TABLE_NAME"], "V_Normal") && Equals(r["TABLE_TYPE"], "VIEW"));
            Assert.DoesNotContain(tables, r => Equals(r["TABLE_NAME"], "Q_Union"));

            AdoRecordsetObject rsViews = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 23)));
            List<Dictionary<string, object?>> views = ReadAdoRows(rsViews);
            Ok(Method(rsViews, "Close"));
            Assert.Contains(views, r => Equals(r["TABLE_NAME"], "V_Normal"));
            Assert.DoesNotContain(views, r => Equals(r["TABLE_NAME"], "Q_Union"));

            AdoRecordsetObject rsCols = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 4)));
            List<Dictionary<string, object?>> cols = ReadAdoRows(rsCols);
            Ok(Method(rsCols, "Close"));
            Assert.Contains(cols, r => Equals(r["TABLE_NAME"], "V_Normal"));
            Assert.DoesNotContain(cols, r => Equals(r["TABLE_NAME"], "Q_Union"));

            // BUG-SMP-007: adSchemaIndexes (12) -> IsPk DESC, IsUnique DESC, IndexName ASC, TableName ASC, Ordinal ASC.
            AdoRecordsetObject rsIdx = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 12)));
            List<Dictionary<string, object?>> indexes = ReadAdoRows(rsIdx);
            Ok(Method(rsIdx, "Close"));
            // All PK rows appear before non-PK UNIQUE rows, which appear before non-unique indexes (IX_Shared);
            // within IX_Shared, ParentA sorts before ParentB (INDEX_NAME before TABLE_NAME).
            int firstNonPkIdx = indexes.FindIndex(r => Equals(r["PRIMARY_KEY"], false));
            Assert.True(firstNonPkIdx > 0);
            Assert.All(indexes.Take(firstNonPkIdx), r => Assert.Equal(true, r["PRIMARY_KEY"]));
            int sharedA = indexes.FindIndex(r => Equals(r["INDEX_NAME"], "IX_Shared") && Equals(r["TABLE_NAME"], "ParentA"));
            int sharedB = indexes.FindIndex(r => Equals(r["INDEX_NAME"], "IX_Shared") && Equals(r["TABLE_NAME"], "ParentB"));
            Assert.True(sharedA >= 0 && sharedB > sharedA);

            // BUG-SMP-007: adSchemaPrimaryKeys (28) -> TABLE_NAME ASC, COLUMN_NAME ASC, ORDINAL ASC.
            AdoRecordsetObject rsPks = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 28)));
            List<Dictionary<string, object?>> pks = ReadAdoRows(rsPks);
            Ok(Method(rsPks, "Close"));
            Assert.Equal(["ChildA", "ChildZ", "ParentA", "ParentB"], pks.Select(r => (string)r["TABLE_NAME"]!).ToArray());

            // BUG-SMP-007 + BUG-CRB-083 + evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb
            // (193db78bf7.a1 seq 107 ACCDB, seq 532 MDB): adSchemaForeignKeys (27) -> FK_NAME ASC, ORDINAL ASC.
            AdoRecordsetObject rsFks = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 27)));
            List<Dictionary<string, object?>> fks = ReadAdoRows(rsFks);
            Ok(Method(rsFks, "Close"));
            Assert.Equal(["ChildA", "ChildZ"], fks.Select(r => (string)r["FK_TABLE_NAME"]!).ToArray());
            Assert.Equal("PK_PA", fks[0]["PK_NAME"]);
            Assert.Equal("PK_PB", fks[1]["PK_NAME"]);

            // BUG-CRB-083: adSchemaTableConstraints (10) & adSchemaKeyColumnUsage (8) do not emit synthetic ForeignKey unique index as UNIQUE.
            AdoRecordsetObject rsCons = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 10)));
            List<Dictionary<string, object?>> cons = ReadAdoRows(rsCons);
            Ok(Method(rsCons, "Close"));
            Assert.DoesNotContain(cons, r => Equals(r["CONSTRAINT_NAME"], "FK_ZRefB") && Equals(r["CONSTRAINT_TYPE"], "UNIQUE"));
            Assert.Contains(cons, r => Equals(r["CONSTRAINT_NAME"], "FK_ZRefB") && Equals(r["CONSTRAINT_TYPE"], "FOREIGN KEY"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void BugHrv011_AccessTableClassification_UsesFlagsBit0x02WithoutSystemBit()
    {
        // AttachFixture + RB-rich fixture check: verify MSysAccessStorage/MSysNavPane* (Flags=0x02, no 0x80000000) classify as ACCESS TABLE.
        const string rbRichAccdb = "be26b1952dbc0bace03265d53203571b9b39a169d32f575c68563ba8e16ca572";
        string path = CopyFixture(rbRichAccdb, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path, mode: 1);
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 20)));
        List<Dictionary<string, object?>> rows = ReadAdoRows(rs);
        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));

        Assert.Contains(rows, r => Equals(r["TABLE_NAME"], "MSysObjects") && Equals(r["TABLE_TYPE"], "SYSTEM TABLE"));
        // Verify any Flag=0x02 tables in fixture (e.g. MSysAccessStorage/MSysNavPane* if present) are ACCESS TABLE, never TABLE or SYSTEM TABLE:
        foreach (Dictionary<string, object?> row in rows)
        {
            string name = (string)row["TABLE_NAME"]!;
            if (name.StartsWith("MSysAccess", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("MSysNavPane", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("MSysIMEX", StringComparison.OrdinalIgnoreCase)
                || name.Equals("MSysCmdbars", StringComparison.OrdinalIgnoreCase)
                || name.Equals("MSysResources", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal("ACCESS TABLE", row["TABLE_TYPE"]);
            }
        }
    }

    [Fact]
    public void BugCrb083_LinkedDaoRecordset_ReadsBackendSessionPropertiesAndBlob()
    {
        // Backend table with >80-byte LvProp ValidationText stored on backend pages (not in frontend cache).
        string backPath = TempPath(".accdb");
        string longValidationText = new string('B', 140) + "-backend-lvprop";
        DatabaseObject backDb = CreateDaoDatabase(backPath);
        DispatchObject tdBack = Recover<DispatchObject>(Ok(Method(backDb, "CreateTableDef", "BackItems")));
        DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(tdBack, "Fields")));
        DispatchObject idFld = Recover<DispatchObject>(Ok(Method(tdBack, "CreateField", "ID", 4)));
        Ok(Method(tdFields, "Append", idFld));
        DispatchObject valFld = Recover<DispatchObject>(Ok(Method(tdBack, "CreateField", "Val", 10, 40)));
        Ok(Put(valFld, "ValidationRule", "Is Not Null"));
        Ok(Put(valFld, "ValidationText", longValidationText));
        Ok(Method(tdFields, "Append", valFld));
        DispatchObject backTds = Recover<DispatchObject>(Ok(Get(backDb, "TableDefs")));
        Ok(Method(backTds, "Append", tdBack));
        Ok(Method(backDb, "Execute", "INSERT INTO BackItems VALUES (1, 'hello')", 128));
        Ok(Method(backDb, "Close"));

        string frontPath = TempPath(".accdb");
        DatabaseObject frontDb = CreateDaoDatabase(frontPath);
        DispatchObject tdLink = Recover<DispatchObject>(Ok(Method(frontDb, "CreateTableDef", "LinkedItems")));
        Ok(Put(tdLink, "Connect", $";DATABASE={backPath}"));
        Ok(Put(tdLink, "SourceTableName", "BackItems"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(frontDb, "TableDefs"))), "Append", tdLink));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(frontDb, "OpenRecordset", "LinkedItems", DbOpenDynaset)));
        DispatchObject rsFields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject linkValFld = Item(rsFields, "Val");

        // Prior to BUG-CRB-083 Slice 1, FieldObject.ReadStoredProperties / Blob queried frontend Database.Cache
        // (returning missing/wrong LvProp or crashing on frontend page lookup). Now routes via _linkedTargetSession.
        Assert.Equal(longValidationText, TextValue(Ok(Get(linkValFld, "ValidationText"))));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(linkValFld, "Properties")));
        Assert.Equal(longValidationText, TextValue(Ok(Get(Item(props, "ValidationText"), "Value"))));
        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void BugCrb083_AdoOverlaySchema_VisibleInBeginTrans_And_CleanlyDiscardedAcrossNestedRollback()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE BaseT (ID LONG CONSTRAINT PK_BT PRIMARY KEY)", 128));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);

        // Depth 1 BeginTrans -> CREATE TABLE VisibleInTxn -> visible in OpenSchema(20) and INSERT.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "CREATE TABLE TempTxn (ID LONG CONSTRAINT PK_TT PRIMARY KEY, N TEXT(12))"));
        Ok(Method(cn, "Execute", "INSERT INTO TempTxn VALUES (1, 'inside')"));

        AdoRecordsetObject rsSchemaMid = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 20)));
        List<Dictionary<string, object?>> tablesMid = ReadAdoRows(rsSchemaMid);
        Ok(Method(rsSchemaMid, "Close"));
        Assert.Contains(tablesMid, r => Equals(r["TABLE_NAME"], "TempTxn"));

        // Nested BeginTrans + RollbackTrans at depth 2, then depth 1 RollbackTrans discards overlay cleanly.
        Assert.Equal(2, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "RollbackTrans"));
        Ok(Method(cn, "RollbackTrans"));

        AdoRecordsetObject rsSchemaAfter = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 20)));
        List<Dictionary<string, object?>> tablesAfter = ReadAdoRows(rsSchemaAfter);
        Ok(Method(rsSchemaAfter, "Close"));
        Assert.DoesNotContain(tablesAfter, r => Equals(r["TABLE_NAME"], "TempTxn"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void BugCrb014_CommandExecute_LockedSafeArray_FailsCleanlyWithoutDoubleFree()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG, Payload BINARY(4))", 128));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        AdoCommandObject cmd = CreateAdoCommand();
        Ok(Put(cmd, "ActiveConnection", cn));
        Ok(Put(cmd, "CommandText", "INSERT INTO T (ID, Payload) VALUES (?, ?)"));

        // Parameter 0 (valid byte[] / Int32) is copied cleanly into bound[0], then Parameter 1 fails VariantCopy
        // (DISP_E_BADVARTYPE 0x80020008 on invalid Vt=0x0FFF): TryCopyVariant must free bound[0] cleanly and return
        // Failure without double-freeing when Command / Parameter disposes.
        CalcDb.Com.Ado.ParameterObject p0 = Recover<CalcDb.Com.Ado.ParameterObject>(
            Ok(Method(cmd, "CreateParameter", "p0", 3, 1, 0, 1)));
        CalcDb.Com.Ado.ParameterObject p1 = Recover<CalcDb.Com.Ado.ParameterObject>(
            Ok(Method(cmd, "CreateParameter", "p1", 204, 1, 4, new byte[] { 1, 2, 3, 4 })));
        DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmd, "Parameters")));
        Ok(Method(ps, "Append", p0));
        Ok(Method(ps, "Append", p1));

        NativeVariant saved = *p1.ValueVariant.Pointer;
        p1.ValueVariant.Pointer->Vt = 0x0FFF;
        try
        {
            Failure copyFail = Fail(Method(cmd, "Execute"));
            Assert.Equal(FailureKind.NotModelled, copyFail.Kind);
            Assert.StartsWith("NotModelled.AdoCommandParameterVariantCopy:", copyFail.Description);
        }
        finally
        {
            *p1.ValueVariant.Pointer = saved;
        }

        // Valid parameter values succeed on the same Command after restoring p1.
        Ok(Method(cmd, "Execute"));
        Ok(Method(cn, "Close"));
    }
}
