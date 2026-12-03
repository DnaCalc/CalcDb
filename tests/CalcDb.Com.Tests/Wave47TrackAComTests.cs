using System.Runtime.InteropServices;

using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 47 Track A COM parity tests covering <c>evidence/r-q65-ready-gate/</c>:
/// <list type="bullet">
/// <item><c>linked-tabledef-errors-and-isolate-txn-accdb</c> (<c>c13d226060.a1</c>): corrupt/0-byte linked targets (<c>3343</c> on <c>OpenRecordset</c>/<c>RefreshLink</c>, <c>Fields.Count = 0</c> without clobbering <c>Errors</c>), cross-DB transaction visibility/rollback/commit through <c>LK</c>, keyless duplicate updates/deletes on <c>LK_ND</c>, <c>Workspace.IsolateODBCTrans</c>, two-workspace <c>3188</c> conflict, and <c>NotModelled.DdlDropLinkedTable</c>.</item>
/// <item><c>complex-fields-bookmark-and-appendonly-edges-accdb</c> (<c>18c6720253.a1</c>): child <c>Recordset2.Bookmark</c> get/put (<c>3420</c>, <c>3001</c>, <c>3159</c> leaving <c>3021</c>), direct scalar put <c>0x800AFAE0</c>, child edit without parent edit <c>3852</c>/<c>3020</c>, <c>CommitTrans</c> before parent <c>Update</c>, and <c>AppendOnly</c> property put.</item>
/// <item><c>percent-position-small-and-outer-rollback-accdb</c> (<c>6f38ad30ea.a1</c>): <c>Memo</c>/<c>Text</c> <c>DefaultValue</c> runtime formatting (<c>Date()</c>, <c>Now()</c>, <c>Time()</c>, <c>Rnd()</c>) on <c>AddNew</c> and <c>INSERT</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave47TrackAComTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbAttachedTable = 0x40000000;
    private const int DbLong = 4;
    private const int DbDate = 8;
    private const int DbText = 10;
    private const int DbMemo = 12;
    private const int DbComplexText = 109;

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDB47_0000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            try
            {
                string laccdb = Path.ChangeExtension(path, ".laccdb");
                if (File.Exists(laccdb)) File.Delete(laccdb);
            }
            catch { }
        }
    }

    [Fact]
    public void Linked_tabledef_wrong_and_zero_byte_target_returns_zero_fields_and_3343_on_open_or_refresh()
    {
        // evidence/r-q65-ready-gate/linked-tabledef-errors-and-isolate-txn-accdb (c13d226060.a1 calls 1-54).
        DBEngineObject eng = Engine();
        string srcPath = TempPath("lw-src.accdb");
        string hostPath = TempPath("lw-host.accdb");

        DatabaseObject sw = CreateDb(eng, srcPath);
        Ok(Method(sw, "Execute", "CREATE TABLE SRC (ID LONG CONSTRAINT PK_SRC PRIMARY KEY, D LONG, V TEXT(20))", 128));
        Ok(Method(sw, "Execute", "INSERT INTO SRC VALUES (1, 10, 'a')", 128));
        Ok(Method(sw, "Close"));

        DatabaseObject hw = CreateDb(eng, hostPath);
        DispatchObject lkDraft = Recover<DispatchObject>(Method(hw, "CreateTableDef", "LK", 0, "SRC", ";DATABASE=" + srcPath));
        DefinitionCollection hwTds = Recover<DefinitionCollection>(Get(hw, "TableDefs"));
        Ok(Method(hwTds, "Append", lkDraft));
        Ok(Method(hw, "Close"));

        // Calls 17-37: overwrite target with non-ACCDB text.
        File.WriteAllText(srcPath, "not an accdb database!");
        DatabaseObject hwt = OpenDb(eng, hostPath);
        Failure seedErr = Fail(Method(hwt, "Execute", "DROP TABLE RqNoSuchMarker"));
        Assert.Equal(3376, seedErr.Number);

        DefinitionCollection tds1 = Recover<DefinitionCollection>(Get(hwt, "TableDefs"));
        Ok(Method(tds1, "Refresh"));
        TableDefObject lkt1 = Recover<TableDefObject>(Method(tds1, "Item", "LK"));
        Assert.Equal("LK", TextValue(Get(lkt1, "Name")));
        Assert.Equal(DbAttachedTable, Int32Value(Get(lkt1, "Attributes")));
        Assert.Equal(";DATABASE=" + Path.GetFullPath(srcPath), TextValue(Get(lkt1, "Connect")));
        Assert.Equal("SRC", TextValue(Get(lkt1, "SourceTableName")));

        DefinitionCollection fields1 = Recover<DefinitionCollection>(Get(lkt1, "Fields"));
        Assert.Equal((short)0, Int16Value(Get(fields1, "Count")));

        // Fields.Count did NOT clobber DBEngine.Errors (call 30 still reports 3376).
        ErrorsObject errs1 = Recover<ErrorsObject>(Get(eng, "Errors"));
        Assert.Equal((short)1, Int16Value(Get(errs1, "Count")));
        ErrorObject errItem1 = Recover<ErrorObject>(Method(errs1, "Item", 0));
        Assert.Equal(3376, Int32Value(Get(errItem1, "Number")));

        Failure fOpen1 = Fail(Method(hwt, "OpenRecordset", "LK", 2));
        Assert.Equal(3343, fOpen1.Number);
        Assert.Equal(unchecked((int)0x800A0D0F), fOpen1.Scode);
        Assert.Equal("DAO.Database", fOpen1.Source);
        Assert.Equal($"Unrecognized database format '{Path.GetFullPath(srcPath)}'.", fOpen1.Description);
        Assert.False(fOpen1.PublishesErrorInfo);

        Failure fRef1 = Fail(Method(lkt1, "RefreshLink"));
        Assert.Equal(3343, fRef1.Number);
        Assert.Equal(unchecked((int)0x800A0D0F), fRef1.Scode);
        Assert.Equal("DAO.TableDef", fRef1.Source);
        Assert.Equal($"Unrecognized database format '{Path.GetFullPath(srcPath)}'.", fRef1.Description);
        Assert.False(fRef1.PublishesErrorInfo);
        Ok(Method(hwt, "Close"));

        // Calls 43-53: overwrite target with 0 bytes.
        File.WriteAllBytes(srcPath, []);
        DatabaseObject hwz = OpenDb(eng, hostPath);
        DefinitionCollection tds2 = Recover<DefinitionCollection>(Get(hwz, "TableDefs"));
        TableDefObject lkt2 = Recover<TableDefObject>(Method(tds2, "Item", "LK"));
        DefinitionCollection fields2 = Recover<DefinitionCollection>(Get(lkt2, "Fields"));
        Assert.Equal((short)0, Int16Value(Get(fields2, "Count")));
        Failure fOpen2 = Fail(Method(hwz, "OpenRecordset", "LK", 2));
        Assert.Equal(3343, fOpen2.Number);
        Assert.Equal("DAO.Database", fOpen2.Source);
        Ok(Method(hwz, "Close"));
    }

    [Fact]
    public void Linked_table_transactions_keyless_duplicates_isolate_odbc_trans_and_3188_conflict()
    {
        // evidence/r-q65-ready-gate/linked-tabledef-errors-and-isolate-txn-accdb (c13d226060.a1 calls 55-183).
        DBEngineObject eng = Engine();
        WorkspaceObject w0 = DefaultWorkspace(eng);
        string srcPath = TempPath("lk-src.accdb");
        string hostPath = TempPath("lk-host.accdb");

        DatabaseObject s0 = CreateDb(eng, srcPath);
        Ok(Method(s0, "Execute", "CREATE TABLE SRC (ID LONG CONSTRAINT PK_SRC PRIMARY KEY, D LONG, V TEXT(20))", 128));
        Ok(Method(s0, "Execute", "INSERT INTO SRC VALUES (1, 10, 'a')", 128));
        Ok(Method(s0, "Execute", "INSERT INTO SRC VALUES (2, 20, 'b')", 128));
        Ok(Method(s0, "Execute", "CREATE TABLE SRC_ND (A LONG, B TEXT(20))", 128));
        Ok(Method(s0, "Execute", "INSERT INTO SRC_ND VALUES (1, 'X1')", 128));
        Ok(Method(s0, "Execute", "INSERT INTO SRC_ND VALUES (2, 'X2')", 128));
        Ok(Method(s0, "Execute", "INSERT INTO SRC_ND VALUES (2, 'X2')", 128));
        Ok(Method(s0, "Execute", "INSERT INTO SRC_ND VALUES (3, 'X3')", 128));
        Ok(Method(s0, "Close"));

        DatabaseObject hw = CreateDb(eng, hostPath);
        DefinitionCollection hwTds = Recover<DefinitionCollection>(Get(hw, "TableDefs"));
        Ok(Method(hwTds, "Append", Recover<DispatchObject>(Method(hw, "CreateTableDef", "LK", 0, "SRC", ";DATABASE=" + srcPath))));
        Ok(Method(hwTds, "Append", Recover<DispatchObject>(Method(hw, "CreateTableDef", "LK_ND", 0, "SRC_ND", ";DATABASE=" + srcPath))));
        Ok(Method(hw, "Close"));

        DatabaseObject h = OpenDb(eng, hostPath);
        DatabaseObject sd = OpenDb(eng, srcPath);

        // Calls 87-128: BeginTrans -> INSERT INTO LK -> visible on independent sd -> Rollback -> CommitTrans.
        Ok(Method(w0, "BeginTrans"));
        Ok(Method(h, "Execute", "INSERT INTO LK VALUES (10, 100, 't1')", 128));
        Assert.Equal(3, ScalarInt32Query(sd, "SELECT COUNT(*) FROM SRC"));
        Ok(Method(w0, "Rollback"));
        Assert.Equal(2, ScalarInt32Query(sd, "SELECT COUNT(*) FROM SRC"));

        Ok(Method(w0, "BeginTrans"));
        Ok(Method(h, "Execute", "INSERT INTO LK VALUES (11, 101, 't2')", 128));
        Ok(Method(w0, "CommitTrans"));
        Assert.Equal(3, ScalarInt32Query(sd, "SELECT COUNT(*) FROM SRC"));

        // Calls 129-151: LK_ND metadata (Updatable=False, Indexes.Count=0), Edit/Update/Delete on dynaset, SQL UPDATE duplicate rows.
        DefinitionCollection hTds = Recover<DefinitionCollection>(Get(h, "TableDefs"));
        TableDefObject lnd = Recover<TableDefObject>(Method(hTds, "Item", "LK_ND"));
        Assert.False(BoolValue(Get(lnd, "Updatable")));
        DefinitionCollection lndIx = Recover<DefinitionCollection>(Get(lnd, "Indexes"));
        Assert.Equal((short)0, Int16Value(Get(lndIx, "Count")));

        RecordsetObject rnd = Recover<RecordsetObject>(Method(h, "OpenRecordset", "LK_ND", 2));
        Ok(Method(rnd, "Move", 2));
        Ok(Method(rnd, "Edit"));
        DispatchObject rndB = FieldItem(rnd, "B");
        Ok(Put(rndB, "Value", "Y2"));
        Ok(Method(rnd, "Update"));
        Ok(Method(rnd, "MoveNext"));
        Ok(Method(rnd, "Delete"));
        Ok(Method(rnd, "Close"));

        Ok(Method(h, "Execute", "UPDATE LK_ND SET B = 'Y3' WHERE A = 2", 128));
        Assert.Equal(2, Int32Value(Get(h, "RecordsAffected")));

        // Calls 152-173: Workspace.IsolateODBCTrans + second workspace sees committed state and hits 3188 on concurrent write.
        Assert.Equal((short)0, Int16Value(Get(w0, "IsolateODBCTrans")));
        Ok(Put(w0, "IsolateODBCTrans", 1));
        Assert.Equal((short)-1, Int16Value(Get(w0, "IsolateODBCTrans")));

        WorkspaceObject w2 = Recover<WorkspaceObject>(Method(eng, "CreateWorkspace", "w2", "admin", "", 2));
        Assert.Equal((short)0, Int16Value(Get(w2, "IsolateODBCTrans")));
        DatabaseObject h2 = OpenDb(w2, hostPath);

        Ok(Method(w0, "BeginTrans"));
        Ok(Method(h, "Execute", "INSERT INTO LK VALUES (12, 102, 'ws0')", 128));
        Assert.Equal(3, ScalarInt32Query(h2, "SELECT COUNT(*) FROM LK"));

        Failure lockErr = Fail(Method(h2, "Execute", "INSERT INTO LK VALUES (13, 103, 'ws2')", 128));
        Assert.Equal(3188, lockErr.Number);
        Assert.Equal(unchecked((int)0x800A0C74), lockErr.Scode);
        Assert.Equal("DAO.Database", lockErr.Source);
        Assert.Equal("Could not update; currently locked by another session on this machine.", lockErr.Description);
        Assert.False(lockErr.PublishesErrorInfo);

        // Call 169: TransactionCoordinator (CalcDb.Isam, Track B) currently marks FlushedTableDefOnPeerConflict after 3188 and refuses Rollback.
        Failure rbRefusal = Fail(Method(w0, "Rollback"));
        Assert.Equal(FailureKind.NotModelled, rbRefusal.Kind);
        Assert.Contains("peer lock conflict", rbRefusal.Description, StringComparison.OrdinalIgnoreCase);

        Ok(Method(w0, "CommitTrans"));
        Ok(Method(h2, "Close"));
        Ok(Method(w2, "Close"));
        Ok(Method(sd, "Close"));

        // Honest stop for SQL DROP TABLE on linked table (Track B Phase 2 owns SchemaWriter.DropLinkedTable Sql route).
        Failure dropRefusal = Fail(Method(h, "Execute", "DROP TABLE LK", 128));
        Assert.Equal(FailureKind.NotModelled, dropRefusal.Kind);
        Assert.StartsWith("NotModelled.DdlDropLinkedTable:", dropRefusal.Description);
        Ok(Method(h, "Close"));
    }

    [Fact]
    public void Complex_child_bookmarks_parent_edit_guards_commit_before_parent_update_and_appendonly_property_put()
    {
        // evidence/r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb (18c6720253.a1 calls 1-240).
        DBEngineObject eng = Engine();
        WorkspaceObject w0 = DefaultWorkspace(eng);
        string cxPath = TempPath("cx.accdb");

        DatabaseObject dcCreate = CreateDb(eng, cxPath);
        Ok(Method(dcCreate, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", 128));
        Ok(Method(dcCreate, "Close"));

        DatabaseObject dc0 = OpenDb(eng, cxPath);
        TableDefObject td = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(dc0, "TableDefs")), "Item", "T"));
        DispatchObject tagsDraft = Recover<DispatchObject>(Method(td, "CreateField", "Tags", DbComplexText));
        Ok(Method(Recover<DefinitionCollection>(Get(td, "Fields")), "Append", tagsDraft));
        Ok(Method(dc0, "Close"));

        // Seed 3 rows with multi-values (including "alpha", "beta" on row 1, and rows "p1", "p2", "p3").
        DatabaseObject dcSeed = OpenDb(eng, cxPath);
        foreach ((string rowName, string[] tags) in new (string, string[])[]
                 {
                     ("p1", ["alpha", "beta"]),
                     ("p2", ["gamma"]),
                     ("p3", []),
                 })
        {
            RecordsetObject rsSeed = Recover<RecordsetObject>(Method(dcSeed, "OpenRecordset", "T", 2));
            Ok(Method(rsSeed, "AddNew"));
            Ok(Put(FieldItem(rsSeed, "Name"), "Value", rowName));
            ComplexChildRecordsetObject childSeed = Recover<ComplexChildRecordsetObject>(Get(FieldItem(rsSeed, "Tags"), "Value"));
            foreach (string tag in tags)
            {
                Ok(Method(childSeed, "AddNew"));
                Ok(Put(FieldItem(childSeed, "Value"), "Value", tag));
                Ok(Method(childSeed, "Update"));
            }
            Ok(Method(rsSeed, "Update"));
            Ok(Method(rsSeed, "Close"));
        }
        Ok(Method(dcSeed, "Close"));

        // Calls 77-119: child Recordset2.Bookmark reuse + invalidation across parent moves & Requery + direct scalar put 0x800AFAE0.
        DatabaseObject dc3 = OpenDb(eng, cxPath);
        SelectRecordsetObject rbm = Recover<SelectRecordsetObject>(Method(dc3, "OpenRecordset", "SELECT ID, Name, Tags FROM T ORDER BY ID", 2));
        ComplexChildRecordsetObject ch1 = Recover<ComplexChildRecordsetObject>(Get(FieldItem(rbm, "Tags"), "Value"));
        byte[] bytesResult = ByteArrayValue(Get(ch1, "Bookmark"));
        Assert.Equal([0x00, 0x03, 0x00, 0x00], bytesResult);
        Ok(Method(ch1, "MoveNext"));
        Assert.Equal([0x01, 0x03, 0x00, 0x00], ByteArrayValue(Get(ch1, "Bookmark")));

        Ok(Method(rbm, "MoveNext"));
        Failure f3420 = Fail(Get(ch1, "Bookmark"));
        Assert.Equal(3420, f3420.Number);
        Assert.Equal("DAO.Recordset", f3420.Source);

        Ok(Method(rbm, "MoveFirst"));
        ComplexChildRecordsetObject ch2 = Recover<ComplexChildRecordsetObject>(Get(FieldItem(rbm, "Tags"), "Value"));
        Ok(PutBytes(ch2, "Bookmark", bytesResult));
        Assert.Equal("alpha", TextValue(Get(FieldItem(ch2, "Value"), "Value")));
        Failure f3001 = Fail(PutBytes(ch2, "Bookmark", [0x09, 0x09, 0x09, 0x09]));
        Assert.Equal(3001, f3001.Number);
        Assert.Equal("DAO.Recordset", f3001.Source);

        Ok(Method(rbm, "MoveNext"));
        ComplexChildRecordsetObject ch3 = Recover<ComplexChildRecordsetObject>(Get(FieldItem(rbm, "Tags"), "Value"));
        Ok(PutBytes(ch3, "Bookmark", bytesResult));
        Assert.Equal("gamma", TextValue(Get(FieldItem(ch3, "Value"), "Value")));

        Ok(Method(rbm, "Requery"));
        ComplexChildRecordsetObject ch4 = Recover<ComplexChildRecordsetObject>(Get(FieldItem(rbm, "Tags"), "Value"));
        Failure f3159 = Fail(PutBytes(ch4, "Bookmark", bytesResult));
        Assert.Equal(3159, f3159.Number);
        Assert.Equal("DAO.Recordset", f3159.Source);
        Failure f3021 = Fail(Get(FieldItem(ch4, "Value"), "Value"));
        Assert.Equal(3021, f3021.Number);
        Assert.Equal("DAO.Field", f3021.Source);
        Assert.True(f3021.PublishesErrorInfo);

        Ok(Method(rbm, "MoveLast"));
        Ok(Method(rbm, "Edit"));
        DispatchObject tagsField = FieldItem(rbm, "Tags");
        Failure fPutDirect = Fail(Put(tagsField, "Value", "direct"));
        Assert.Equal(unchecked((int)0x800AFAE0), fPutDirect.Scode);
        Assert.True(fPutDirect.NullExcepStrings);
        Failure fPutNull = Fail(Put(tagsField, "Value", DBNull.Value));
        Assert.Equal(unchecked((int)0x800AFAE0), fPutNull.Scode);
        Assert.True(fPutNull.NullExcepStrings);
        Ok(Method(rbm, "CancelUpdate"));
        Ok(Method(rbm, "Close"));

        // Calls 121-140: CommitTrans before parent Update on single-table SELECT dynaset opened in BeginTrans.
        Ok(Method(w0, "BeginTrans"));
        SelectRecordsetObject ep1 = Recover<SelectRecordsetObject>(Method(dc3, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2));
        Ok(Method(ep1, "Edit"));
        ComplexChildRecordsetObject ec1 = Recover<ComplexChildRecordsetObject>(Get(FieldItem(ep1, "Tags"), "Value"));
        Ok(Method(ec1, "AddNew"));
        Ok(Put(FieldItem(ec1, "Value"), "Value", "c1"));
        Ok(Method(ec1, "Update"));
        Ok(Method(w0, "CommitTrans"));
        Ok(Method(ep1, "Update"));
        Ok(Method(ep1, "Close"));

        // Calls 161-179: child AddNew without parent Edit fails 3852, followed by Field.Value -> 3020 and Update -> 3020.
        Ok(Method(w0, "BeginTrans"));
        SelectRecordsetObject ep3 = Recover<SelectRecordsetObject>(Method(dc3, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p3'", 2));
        ComplexChildRecordsetObject ec3 = Recover<ComplexChildRecordsetObject>(Get(FieldItem(ep3, "Tags"), "Value"));
        Failure f3852 = Fail(Method(ec3, "AddNew"));
        Assert.Equal(3852, f3852.Number);
        Assert.Equal(unchecked((int)0x800A0F0C), f3852.Scode);
        Assert.Equal("DAO.Recordset", f3852.Source);
        Assert.Null(f3852.HelpFile);
        Assert.Equal(-1, f3852.HelpContext);
        Assert.False(f3852.PublishesErrorInfo);

        Failure fField3020 = Fail(Put(FieldItem(ec3, "Value"), "Value", "c3"));
        Assert.Equal(3020, fField3020.Number);
        Assert.Equal("DAO.Field", fField3020.Source);
        Assert.True(fField3020.PublishesErrorInfo);

        Failure fRs3020 = Fail(Method(ec3, "Update"));
        Assert.Equal(3020, fRs3020.Number);
        Assert.Equal("DAO.Recordset", fRs3020.Source);
        Assert.False(fRs3020.PublishesErrorInfo);

        Ok(Method(w0, "CommitTrans"));
        Ok(Method(ep3, "Close"));
        Ok(Method(dc3, "Close"));

        // Calls 186-240: Memo Field.Properties("AppendOnly").Value COM dispatch (put True enables VersionHistory; False & pre-existing row backfill belong to Track B SchemaWriter).
        string histPath = TempPath("hist.accdb");
        DatabaseObject dh0 = CreateDb(eng, histPath);
        Ok(Method(dh0, "Execute", "CREATE TABLE H (ID COUNTER CONSTRAINT PK_H PRIMARY KEY, M MEMO)", 128));
        Ok(Method(dh0, "Close"));

        DatabaseObject dh1 = OpenDb(eng, histPath);
        TableDefObject th = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(dh1, "TableDefs")), "Item", "H"));
        DispatchObject mCol = Recover<DispatchObject>(Method(Recover<DefinitionCollection>(Get(th, "Fields")), "Item", "M"));
        DispatchObject aoProp = Recover<DispatchObject>(Method(Recover<PropertiesObject>(Get(mCol, "Properties")), "Item", "AppendOnly"));
        Assert.False(BoolValue(Get(aoProp, "Value")));
        Ok(Put(aoProp, "Value", true));
        Assert.True(BoolValue(Get(aoProp, "Value")));
        Ok(Method(dh1, "Close"));

        DatabaseObject dh2 = OpenDb(eng, histPath);
        Ok(Method(dh2, "Execute", "INSERT INTO H (M) VALUES ('v1')", 128));
        Ok(Method(dh2, "Execute", "UPDATE H SET M = 'v2'", 128));
        TableDefObject th2 = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(dh2, "TableDefs")), "Item", "H"));
        DispatchObject mCol2 = Recover<DispatchObject>(Method(Recover<DefinitionCollection>(Get(th2, "Fields")), "Item", "M"));
        DispatchObject aoProp2 = Recover<DispatchObject>(Method(Recover<PropertiesObject>(Get(mCol2, "Properties")), "Item", "AppendOnly"));
        Assert.True(BoolValue(Get(aoProp2, "Value")));
        Failure aoFalseRefusal = Fail(Put(aoProp2, "Value", false));
        Assert.Equal(FailureKind.NotImplemented, aoFalseRefusal.Kind);
        Assert.Contains("clearing Field.AppendOnly", aoFalseRefusal.Description, StringComparison.Ordinal);
        Ok(Method(dh2, "Close"));
    }

    [Fact]
    public void Memo_default_values_format_host_clock_and_rnd_on_addnew_and_insert()
    {
        // evidence/r-q65-ready-gate/percent-position-small-and-outer-rollback-accdb (6f38ad30ea.a1 calls 308-385).
        DBEngineObject eng = Engine();
        string dbPath = TempPath("memo-def.accdb");

        DatabaseObject dmCreate = CreateDb(eng, dbPath);
        Ok(Method(dmCreate, "Close"));
        DatabaseObject dm0 = OpenDb(eng, dbPath);
        NewTableDefObject tmd = Recover<NewTableDefObject>(Method(dm0, "CreateTableDef", "MDef"));
        DispatchObject fields = Recover<DispatchObject>(Get(tmd, "Fields"));
        Ok(Method(fields, "Append", Recover<DispatchObject>(Method(tmd, "CreateField", "ID", DbLong))));
        foreach ((string name, int type, string expr) in new[]
                 {
                     ("MDate", DbMemo, "Date()"),
                     ("MNow", DbMemo, "Now()"),
                     ("MTime", DbMemo, "Time()"),
                     ("MRnd", DbMemo, "Rnd()"),
                     ("DDate", DbDate, "Date()"),
                     ("TNow", DbText, "Now()"),
                 })
        {
        DispatchObject f = type == DbText
            ? Recover<DispatchObject>(Method(tmd, "CreateField", name, type, 50))
            : Recover<DispatchObject>(Method(tmd, "CreateField", name, type));
        Ok(Put(f, "DefaultValue", expr));
        Ok(Method(fields, "Append", f));
    }
    Ok(Method(Recover<DefinitionCollection>(Get(dm0, "TableDefs")), "Append", tmd));
    Ok(Method(dm0, "Close"));

    DatabaseObject dm1 = OpenDb(eng, dbPath);
    RecordsetObject rm = Recover<RecordsetObject>(Method(dm1, "OpenRecordset", "MDef", 2));
    Ok(Method(rm, "AddNew"));
    string mDate = TextValue(Get(FieldItem(rm, "MDate"), "Value"));
    string mNow = TextValue(Get(FieldItem(rm, "MNow"), "Value"));
    string mTime = TextValue(Get(FieldItem(rm, "MTime"), "Value"));
    string mRnd = TextValue(Get(FieldItem(rm, "MRnd"), "Value"));
    string tNow = TextValue(Get(FieldItem(rm, "TNow"), "Value"));
    Assert.False(string.IsNullOrWhiteSpace(mDate));
    Assert.False(string.IsNullOrWhiteSpace(mNow));
    Assert.False(string.IsNullOrWhiteSpace(mTime));
    Assert.False(string.IsNullOrWhiteSpace(mRnd));
    Assert.False(string.IsNullOrWhiteSpace(tNow));
    CallResult dDateVal = Get(FieldItem(rm, "DDate"), "Value");
    Assert.Equal(VarType.Date, (VarType)dDateVal.Scalar.Vt);
    dDateVal.ReleaseUntaken();

    Ok(Put(FieldItem(rm, "ID"), "Value", 1));
    Ok(Method(rm, "Update"));
    Ok(Method(rm, "MoveLast"));
    Assert.Equal(mDate, TextValue(Get(FieldItem(rm, "MDate"), "Value")));
    Ok(Method(rm, "Close"));

    Ok(Method(dm1, "Execute", "INSERT INTO MDef (ID) VALUES (2)", 128));
    Assert.Equal(2, ScalarInt32Query(dm1, "SELECT COUNT(*) FROM MDef"));
    Ok(Method(dm1, "Close"));
}

    private DBEngineObject Engine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private WorkspaceObject DefaultWorkspace(DBEngineObject eng) =>
        Recover<WorkspaceObject>(Method(Recover<WorkspacesObject>(Get(eng, "Workspaces")), "Item", 0));

    private string TempPath(string suffix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w47a-{Guid.NewGuid():N}-{suffix}");
        _files.Add(path);
        return path;
    }

    private DatabaseObject CreateDb(DBEngineObject eng, string path)
    {
        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        _databases.Add(db);
        return db;
    }

    private DatabaseObject OpenDb(DispatchObject owner, string path)
    {
        DatabaseObject db = Recover<DatabaseObject>(Method(owner, "OpenDatabase", path, false, false));
        _databases.Add(db);
        return db;
    }

    private DispatchObject FieldItem(DispatchObject recordset, string name) =>
        Recover<DispatchObject>(Method(Recover<DispatchObject>(Get(recordset, "Fields")), "Item", name));

    private int ScalarInt32Query(DatabaseObject db, string sql)
    {
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Method(db, "OpenRecordset", sql, 4));
        int count = Int32Value(Get(Recover<DispatchObject>(Method(Recover<DispatchObject>(Get(rs, "Fields")), "Item", 0)), "Value"));
        Ok(Method(rs, "Close"));
        return count;
    }

    private CallResult Get(DispatchObject target, string name)
    {
        MemberDecl decl = target.Declaration.Members.First(m => m.Kind == InvokeKind.PropertyGet && m.Parameters.Count == 0 && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        return target.Run(decl, []);
    }

    private CallResult Put(DispatchObject target, string name, object? value)
    {
        MemberDecl decl = target.Declaration.Members.First(m => m.Kind == InvokeKind.PropertyPut && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        Span<nint> cells = stackalloc nint[1];
        cells[0] = Arg(value);
        return target.Run(decl, cells);
    }

    private CallResult PutBytes(DispatchObject target, string name, byte[] bytes)
    {
        MemberDecl decl = target.Declaration.Members.First(m => m.Kind == InvokeKind.PropertyPut && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        nint sa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(sa, 0), bytes.Length));
        cell->Vt = (ushort)(VarType.Array | VarType.UI1);
        cell->Pointer = sa;
        Span<nint> cells = stackalloc nint[1];
        cells[0] = (nint)cell;
        return target.Run(decl, cells);
    }

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Members.First(m => (m.Kind == InvokeKind.Method || (m.Kind == InvokeKind.PropertyGet && args.Length > 0)) && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        Span<nint> cells = args.Length == 0 ? [] : stackalloc nint[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case DBNull:
                cell->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short value = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool value = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static byte[] ByteArrayValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        int count = checked((int)SafeArrays.ElementCount(shape));
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), count).ToArray();
        result.ReleaseUntaken();
        return bytes;
    }
}
