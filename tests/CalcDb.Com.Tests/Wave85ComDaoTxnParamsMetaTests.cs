using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 85 Track 2 (W-08/R-DAO-1/R-TXN-1/R-SQL-1): ACE 16 parity across three pure-DAO clusters:
/// <list type="number">
/// <item>Temporary <c>CreateQueryDef("", sql)</c> <c>PARAMETERS</c> validation (<c>r-wire/create-param #480</c>,
/// <c>r-wire/param-select-money-date-bool-decimal #217</c>, <c>r-sql-13b/params-declaration-syntax #5..#138</c>).</item>
/// <item>DAO TXN-Cursor lifecycle (<c>r-txn-1/pending-edit-across-rollback</c>,
/// <c>r-txn-1b/rs-pending-edit-across-commit</c>, <c>r-txn-1b/rs-addnew-pending-across-rollback</c>,
/// <c>r-txn-1b/rs-lastmodified-across-rollback</c>, <c>r-txn-1b/rs-types-after-rollback</c>,
/// <c>r-txn-1b/nest-depth-recordset-writes</c> &amp; <c>-mdb</c>,
/// <c>r-txn-1b/temp-querydef-recordset-rollback</c>, <c>r-txn-1b/ddl-drop-table-with-open-recordset</c>).</item>
/// <item><c>SelectRecordset</c> metadata (<c>r-sql-1/union-binding</c>, <c>union-types</c>, <c>union-types-mdb</c>,
/// <c>eq-numeric-domains</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave85ComDaoTxnParamsMetaTests : IDisposable
{
    private const string Sql13bMain = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a"; // r-sql-13b-main.accdb
    private const string WireParam = "91890f7a6d18182e1f6588bfc005030f2dfce36c1364c9342b17840a56dfbf56"; // r-wire-param.accdb
    private const string Txn1aAccdb = "f7231a9c03dc37d275873d9e37b12b27b272064cb4e81c5bd82f05b3d64faa0b"; // r-txn-1-a-accdb.accdb
    private const string Txn1bAccdb = "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb"; // r-txn-1b-main-accdb.accdb
    private const string Txn1bMdb = "eee913ea990a36212602b75bdfa22b91ca84ed57104f48ca748c310ad79f1e75"; // r-txn-1b-main-mdb.mdb
    private const string Sql1Accdb = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65"; // r-sql-1-accdb-main.accdb
    private const string Sql1Mdb = "64d22d8d6148f353a24a7bb060e7e9f632ea9b902a9512284656fc76e144a20b"; // r-sql-1-mdb-main.mdb

    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];
    private readonly EngineState _engine = new(new HostBinding(0xDA0_8585, Standalone: true, 0, 0, 0, 0, 0));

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
            Marshal.Release(_held[i].Ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        foreach (string file in _files)
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Cluster 1 — Temporary CreateQueryDef("", sql) PARAMETERS validation
    // -------------------------------------------------------------------------

    [Fact]
    public void Cluster1_TempCreateQueryDef_ParamsDeclarationSyntax_MatchesOracle()
    {
        // evidence/r-sql-13b/params-declaration-syntax (d11177e387.a1 calls #5..#138).
        DatabaseObject db = Open(Sql13bMain, readOnly: true);

        // #5, #13, #21, #29, #37, #53, #93: syntax errors fail immediately at CreateQueryDef("", sql)
        // from DAO.Database without IErrorInfo.
        AssertDaoError(
            Method(db, "CreateQueryDef", "", "PARAMETERS p Long SELECT x FROM CX WHERE x = p"),
            3139, "DAO.Database", "Syntax error in PARAMETER clause.", publishesErrorInfo: false);
        AssertDaoError(
            Method(db, "CreateQueryDef", "", "PARAMETERS p Long; PARAMETERS q Long; SELECT x FROM CX WHERE x = p AND x = q"),
            3129, "DAO.Database", "Invalid SQL statement; expected 'DELETE', 'INSERT', 'PROCEDURE', 'SELECT', or 'UPDATE'.", publishesErrorInfo: false);
        AssertDaoError(
            Method(db, "CreateQueryDef", "", "PARAMETERS p Long, ; SELECT x FROM CX WHERE x = p"),
            3139, "DAO.Database", "Syntax error in PARAMETER clause.", publishesErrorInfo: false);
        AssertDaoError(
            Method(db, "CreateQueryDef", "", "PARAMETERS p; SELECT x FROM CX WHERE x = p"),
            3139, "DAO.Database", "Syntax error in PARAMETER clause.", publishesErrorInfo: false);
        AssertDaoError(
            Method(db, "CreateQueryDef", "", "PARAMETERS ; SELECT x FROM CX"),
            3139, "DAO.Database", "Syntax error in PARAMETER clause.", publishesErrorInfo: false);

        // #45-#50: [p 1] succeeds and keeps previous error 3139 in DBEngine.Errors; Name is "[p 1]".
        QueryDefObject pd5 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS [p 1] Long; SELECT x FROM CX WHERE x = [p 1]")));
        AssertLastEngineError(3139, "DAO.Database");
        AssertSingleParameter(pd5, "[p 1]", expectedType: 4);

        // #53: malformed escaped bracket fails 3139.
        AssertDaoError(
            Method(db, "CreateQueryDef", "", "PARAMETERS [p]] 2] Long; SELECT x FROM CX WHERE x = [p]] 2]"),
            3139, "DAO.Database", "Syntax error in PARAMETER clause.", publishesErrorInfo: false);

        // #61, #69, #77, #85: keyword, column-shadowing, dotted, and UNION parameter declarations succeed.
        QueryDefObject pd7 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS [Date] Long; SELECT x FROM CX WHERE x = [Date]")));
        AssertSingleParameter(pd7, "[Date]", expectedType: 4);
        QueryDefObject pd8 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS x Long; SELECT x FROM CX WHERE x = x")));
        AssertSingleParameter(pd8, "x", expectedType: 4);
        QueryDefObject pd9 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS CX.x Long; SELECT x FROM CX WHERE x = 1")));
        AssertSingleParameter(pd9, "CX.x", expectedType: 4);
        QueryDefObject pd10 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS p Long; SELECT x FROM CX UNION SELECT p FROM ONE")));
        AssertSingleParameter(pd10, "p", expectedType: 4);

        // #93: trailing PARAMETERS after FROM fails 3131 from DAO.Database without IErrorInfo.
        AssertDaoError(
            Method(db, "CreateQueryDef", "", "SELECT x FROM CX PARAMETERS p Long"),
            3131, "DAO.Database", "Syntax error in FROM clause.", publishesErrorInfo: false);

        // #101, #109, #117, #125, #133: case-dedup, case-insensitive reference, lowercase type, 64/65-char names.
        QueryDefObject pd12 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS P Long, p Long; SELECT x FROM CX WHERE x = p")));
        AssertLastEngineError(3131, "DAO.Database");
        AssertSingleParameter(pd12, "P", expectedType: 4);
        QueryDefObject pd13 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS p Long; SELECT x FROM CX WHERE x = P")));
        AssertSingleParameter(pd13, "p", expectedType: 4);
        QueryDefObject pd14 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS p long; SELECT x FROM CX WHERE x = p")));
        AssertSingleParameter(pd14, "p", expectedType: 4);
        string n64 = new('n', 64);
        QueryDefObject pd15 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", $"PARAMETERS {n64} Long; SELECT x FROM CX WHERE x = {n64}")));
        AssertSingleParameter(pd15, n64, expectedType: 4);
        string n65 = new('n', 65);
        QueryDefObject pd16 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", $"PARAMETERS {n65} Long; SELECT x FROM CX WHERE x = {n65}")));
        AssertSingleParameter(pd16, n65, expectedType: 4);
    }

    [Fact]
    public void Cluster1_TempCreateQueryDef_DecimalParam_ActionAndSelect_Fails3139()
    {
        // evidence/r-wire/create-param (deb6f0bf2e.a1 #480): action query with Decimal parameter fails 3139.
        // evidence/r-wire/param-select-money-date-bool-decimal (d8946002a3.a1 #217): SELECT with Decimal parameter fails 3139.
        DatabaseObject db = Open(WireParam, readOnly: false);

        AssertDaoError(
            Method(db, "CreateQueryDef", "", "PARAMETERS pI Long, pV Decimal; INSERT INTO W (ID, FDec) VALUES (pI, pV);"),
            3139, "DAO.Database", "Syntax error in PARAMETER clause.", publishesErrorInfo: false);

        AssertDaoError(
            Method(db, "CreateQueryDef", "", "PARAMETERS pV Decimal; SELECT pV AS V FROM W;"),
            3139, "DAO.Database", "Syntax error in PARAMETER clause.", publishesErrorInfo: false);
    }

    // -------------------------------------------------------------------------
    // Cluster 2 — DAO TXN-Cursor Lifecycle
    // -------------------------------------------------------------------------

    [Fact]
    public void Cluster2_PendingEditAcrossRollback_MatchesOracle()
    {
        // evidence/r-txn-1/pending-edit-across-rollback (1ed716233e.a1 calls #10..#34).
        DatabaseObject db = Open(Txn1aAccdb, readOnly: false);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(db, "Execute", "UPDATE T SET V = 101 WHERE ID = 1", 128));
        SelectRecordsetObject rs = OpenSelect(db, "SELECT ID, V FROM T WHERE ID = 2", 2);
        Ok(Method(rs, "Edit"));
        Ok(PutSelectFieldValue(rs, "V", 2222));
        Assert.Equal(1, Int16Value(Ok(Get(rs, "EditMode"))));

        Ok(Method(ws, "Rollback"));

        // #21 EditMode -> 0; #22 Update -> 3020; #26 EditMode -> 0; #27/#28 Fields -> Count=2, Field.Value -> 3420 + IErrorInfo.
        Assert.Equal(0, Int16Value(Ok(Get(rs, "EditMode"))));
        AssertDaoError(Method(rs, "Update"), 3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", publishesErrorInfo: false);
        Assert.Equal(0, Int16Value(Ok(Get(rs, "EditMode"))));

        SelectFieldsObject flds = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(2, Int16Value(Ok(Get(flds, "Count"))));
        for (int i = 0; i < 2; i++)
        {
            SelectFieldObject f = Recover<SelectFieldObject>(Ok(Get(flds, "Item", i)));
            AssertDaoError(Get(f, "Value"), 3420, "DAO.Field", DaoErrors.ObjectInvalid, publishesErrorInfo: true);
        }

        // Unrecorded member stays refused by name.
        AssertNotModelled(Method(rs, "MoveNext"), "NotModelled.Txn.RecordsetAfterRollback");
        Ok(Method(rs, "Close"));

        // #30-#31: fresh snapshot verifies table T is unmodified (ID 1 -> 10, ID 2 -> 20).
        SelectRecordsetObject verify = OpenSelect(db, "SELECT ID, V FROM T ORDER BY ID", 4);
        Assert.Equal(10, IntValue(Ok(SelectFieldValue(verify, "V"))));
        Ok(Method(verify, "MoveNext"));
        Assert.Equal(20, IntValue(Ok(SelectFieldValue(verify, "V"))));
        Ok(Method(verify, "Close"));
    }

    [Fact]
    public void Cluster2_PendingEditAcrossCommit_MatchesOracle()
    {
        // evidence/r-txn-1b/rs-pending-edit-across-commit (ea9aa5413b.a1 calls #7..#37).
        DatabaseObject db = Open(Txn1bAccdb, readOnly: false);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        Ok(Method(ws, "BeginTrans"));
        SelectRecordsetObject rs = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 2);
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Edit"));
        Ok(PutSelectFieldValue(rs, "V", 888));
        Assert.Equal(1, Int16Value(Ok(Get(rs, "EditMode"))));

        Ok(Method(ws, "CommitTrans"));

        // #21 EditMode -> 1; #22 Update succeeds; #26-#34 post-commit reads see (1, 888, "r1") and RecordCount=8.
        Assert.Equal(1, Int16Value(Ok(Get(rs, "EditMode"))));
        Ok(Method(rs, "Update"));
        Assert.Equal(0, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(8, IntValue(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(0, IntValue(Ok(Get(rs, "AbsolutePosition"))));
        Assert.Equal("00020000", Hex(BytesValue(Ok(Get(rs, "Bookmark")))));
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(rs, "ID"))));
        Assert.Equal(888, IntValue(Ok(SelectFieldValue(rs, "V"))));
        Assert.Equal("r1", TextValue(Ok(SelectFieldValue(rs, "Z"))));
        Ok(Method(rs, "Close"));

        // #36-#37: fresh snapshot sees 888 persisted on disk.
        SelectRecordsetObject w = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 4);
        Assert.Equal(888, IntValue(Ok(SelectFieldValue(w, "V"))));
        Ok(Method(w, "Close"));
    }

    [Fact]
    public void Cluster2_AddNewPendingAcrossRollback_MatchesOracle()
    {
        // evidence/r-txn-1b/rs-addnew-pending-across-rollback (2659a04340.a1 calls #7..#46).
        DatabaseObject db = Open(Txn1bAccdb, readOnly: false);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        SelectRecordsetObject rs = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 2);
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rs, "AddNew"));
        Ok(PutSelectFieldValue(rs, "ID", 20));
        Ok(PutSelectFieldValue(rs, "V", 200));
        Ok(PutSelectFieldValue(rs, "Z", "new"));
        Assert.Equal(2, Int16Value(Ok(Get(rs, "EditMode"))));

        Ok(Method(ws, "Rollback"));

        // #30-#43: EditMode=0, Update->3020, BOF=0, EOF=0, RecordCount=1, AbsolutePosition=0, Bookmark=00020000, Fields->VT_NULL.
        Assert.Equal(0, Int16Value(Ok(Get(rs, "EditMode"))));
        AssertDaoError(Method(rs, "Update"), 3020, "DAO.Recordset", "Update or CancelUpdate without AddNew or Edit.", publishesErrorInfo: false);
        Assert.Equal(0, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(1, IntValue(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(0, IntValue(Ok(Get(rs, "AbsolutePosition"))));
        Assert.Equal("00020000", Hex(BytesValue(Ok(Get(rs, "Bookmark")))));

        AssertNullVariant(Ok(SelectFieldValue(rs, "ID")));
        AssertNullVariant(Ok(SelectFieldValue(rs, "V")));
        AssertNullVariant(Ok(SelectFieldValue(rs, "Z")));
        Ok(Method(rs, "Close"));

        // #45-#46: fresh snapshot sees original 8 rows.
        SelectRecordsetObject w = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 4);
        Assert.Equal(8, IntValue(Ok(Get(w, "RecordCount"))));
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(w, "ID"))));
        Ok(Method(w, "Close"));
    }

    [Fact]
    public void Cluster2_LastModifiedAcrossRollback_MatchesOracle()
    {
        // evidence/r-txn-1b/rs-lastmodified-across-rollback (1fa4c834de.a1 calls #7..#73).
        DatabaseObject db = Open(Txn1bAccdb, readOnly: false);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        SelectRecordsetObject rs = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 2);
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Edit"));
        Ok(PutSelectFieldValue(rs, "V", 777));
        Ok(Method(rs, "Update"));

        // #17-#18: Edit+Update LastModified and Bookmark are 00020000.
        Assert.Equal("00020000", Hex(BytesValue(Ok(Get(rs, "LastModified")))));
        Assert.Equal("00020000", Hex(BytesValue(Ok(Get(rs, "Bookmark")))));

        // #19-#35: AddNew+Update sets LastModified to 08020000, RecordCount=9.
        Ok(Method(rs, "AddNew"));
        Ok(PutSelectFieldValue(rs, "ID", 30));
        Ok(PutSelectFieldValue(rs, "V", 300));
        Ok(PutSelectFieldValue(rs, "Z", "lm"));
        Ok(Method(rs, "Update"));
        Assert.Equal("08020000", Hex(BytesValue(Ok(Get(rs, "LastModified")))));
        Assert.Equal("00020000", Hex(BytesValue(Ok(Get(rs, "Bookmark")))));
        Assert.Equal(9, IntValue(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(777, IntValue(Ok(SelectFieldValue(rs, "V"))));

        // #47: Rollback clears LastModified to null SAFEARRAY and enters LostCurrentAfterRollback.
        Ok(Method(ws, "Rollback"));

        AssertNullByteArray(Ok(Get(rs, "LastModified")));
        AssertDaoError(Get(rs, "Bookmark"), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
        Assert.Equal(0, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(1, IntValue(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(-1, IntValue(Ok(Get(rs, "AbsolutePosition"))));

        SelectFieldsObject flds = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(3, Int16Value(Ok(Get(flds, "Count"))));
        for (int i = 0; i < 3; i++)
        {
            SelectFieldObject f = Recover<SelectFieldObject>(Ok(Get(flds, "Item", i)));
            AssertDaoError(Get(f, "Value"), 3021, "DAO.Field", DaoErrors.NoCurrentRecord, publishesErrorInfo: true);
        }

        // #62-#71: Move(0) fails 3021 and preserves the same state.
        AssertDaoError(Method(rs, "Move", 0), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
        AssertNullByteArray(Ok(Get(rs, "LastModified")));
        Assert.Equal(1, IntValue(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(-1, IntValue(Ok(Get(rs, "AbsolutePosition"))));
        AssertDaoError(Get(rs, "Bookmark"), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void Cluster2_RsTypesAfterRollback_MatchesOracle()
    {
        // evidence/r-txn-1b/rs-types-after-rollback (99872f43ef.a1 calls #7..#262).
        DatabaseObject db = Open(Txn1bAccdb, readOnly: false);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        SelectRecordsetObject bs = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 4);
        SelectRecordsetObject bd = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 2);
        RecordsetObject bt = OpenTable(db, "R", 1);
        Ok(Put(bt, "Index", "PK_R"));
        Ok(Method(bs, "MoveFirst"));
        Ok(Method(bd, "MoveFirst"));
        Ok(Method(bt, "MoveFirst"));

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(db, "Execute", "DELETE FROM R WHERE ID = 1", 128));
        Ok(Method(db, "Execute", "INSERT INTO R (ID, V, Z) VALUES (9, 90, 'r9')", 128));
        Ok(Method(db, "Execute", "UPDATE R SET V = V + 1 WHERE ID = 3", 128));

        SelectRecordsetObject ks = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 4);
        SelectRecordsetObject kd = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 2);
        RecordsetObject kt = OpenTable(db, "R", 1);
        Ok(Put(kt, "Index", "PK_R"));
        Ok(Method(ks, "MoveFirst"));
        Ok(Method(kd, "MoveFirst"));
        Ok(Method(kt, "MoveFirst"));

        // Before Rollback: bs sees (1,10,"r1"), bd/bt see 3167, ks/kd/kt see (2,20,"r2").
        Assert.Equal("01000000", Hex(BytesValue(Ok(Get(bs, "Bookmark")))));
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(bs, "ID"))));
        AssertDaoError(SelectFieldValue(bd, "ID"), 3167, "DAO.Field", publishesErrorInfo: true);
        AssertDaoError(TableFieldValue(bt, "ID"), 3167, "DAO.Field", publishesErrorInfo: true);
        Assert.Equal("01000000", Hex(BytesValue(Ok(Get(ks, "Bookmark")))));
        Assert.Equal(2, IntValue(Ok(SelectFieldValue(ks, "ID"))));
        Assert.Equal("00020000", Hex(BytesValue(Ok(Get(kd, "Bookmark")))));
        Assert.Equal(2, IntValue(Ok(SelectFieldValue(kd, "ID"))));
        Assert.Equal(2, IntValue(Ok(TableFieldValue(kt, "ID"))));

        // #79: Rollback!
        Ok(Method(ws, "Rollback"));

        // #83-#108: bs, bd, bt remain valid and read (1, 10, "r1").
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(bs, "ID"))));
        Assert.Equal(1, IntValue(Ok(SelectFieldValue(bd, "ID"))));
        Assert.Equal(1, IntValue(Ok(TableFieldValue(bt, "ID"))));
        Ok(Method(bs, "Move", 0));
        Ok(Method(bd, "Move", 0));
        Ok(Method(bt, "Move", 0));
        Ok(Method(bs, "Requery"));
        Ok(Method(bd, "Requery"));
        AssertDaoError(Method(bt, "Requery"), 3251, "DAO.Recordset", publishesErrorInfo: false);

        // #110-#136, #167-#196, #227-#256: ks, kd, kt all become invalid on Rollback.
        foreach (SelectRecordsetObject invalidSelect in new[] { ks, kd })
        {
            Assert.Equal(0, Int16Value(Ok(Get(invalidSelect, "EditMode"))));
            Assert.False(BoolValue(Ok(Get(invalidSelect, "BOF"))));
            Assert.False(BoolValue(Ok(Get(invalidSelect, "EOF"))));
            AssertDaoError(Get(invalidSelect, "RecordCount"), 3420, "DAO.Recordset", publishesErrorInfo: false);
            AssertDaoError(Get(invalidSelect, "AbsolutePosition"), 3420, "DAO.Recordset", publishesErrorInfo: false);
            AssertDaoError(Get(invalidSelect, "Bookmark"), 3420, "DAO.Recordset", publishesErrorInfo: false);
            AssertDaoError(Method(invalidSelect, "Move", 0), 3420, "DAO.Recordset", publishesErrorInfo: false);
            AssertDaoError(Method(invalidSelect, "Requery"), 3420, "DAO.Recordset", publishesErrorInfo: false);
            SelectFieldsObject flds = Recover<SelectFieldsObject>(Ok(Get(invalidSelect, "Fields")));
            Assert.Equal(3, Int16Value(Ok(Get(flds, "Count"))));
            SelectFieldObject f0 = Recover<SelectFieldObject>(Ok(Get(flds, "Item", 0)));
            AssertDaoError(Get(f0, "Value"), 3420, "DAO.Field", publishesErrorInfo: true);
        }

        // kt (table-type): EditMode=0, BOF=0, EOF=0, RecordCount=3420, AbsPos=3251, Bookmark=3420, Move(0)=3420, Requery=3251, Fields->3420+IErrorInfo.
        Assert.Equal(0, Int16Value(Ok(Get(kt, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(kt, "BOF"))));
        Assert.False(BoolValue(Ok(Get(kt, "EOF"))));
        AssertDaoError(Get(kt, "RecordCount"), 3420, "DAO.Recordset", publishesErrorInfo: false);
        AssertDaoError(Get(kt, "AbsolutePosition"), 3251, "DAO.Recordset", publishesErrorInfo: false);
        AssertDaoError(Get(kt, "Bookmark"), 3420, "DAO.Recordset", publishesErrorInfo: false);
        AssertDaoError(Method(kt, "Move", 0), 3420, "DAO.Recordset", publishesErrorInfo: false);
        AssertDaoError(Method(kt, "Requery"), 3251, "DAO.Recordset", publishesErrorInfo: false);
        FieldsObject ktFields = Recover<FieldsObject>(Ok(Get(kt, "Fields")));
        Assert.Equal(3, Int16Value(Ok(Get(ktFields, "Count"))));
        FieldObject ktf0 = Recover<FieldObject>(Ok(Get(ktFields, "Item", 0)));
        AssertDaoError(Get(ktf0, "Value"), 3420, "DAO.Field", publishesErrorInfo: true);

        Ok(Method(kt, "Close"));
        Ok(Method(kd, "Close"));
        Ok(Method(ks, "Close"));
        Ok(Method(bt, "Close"));
        Ok(Method(bd, "Close"));
        Ok(Method(bs, "Close"));
    }

    [Theory]
    [InlineData(Txn1bAccdb, ".accdb")]
    [InlineData(Txn1bMdb, ".mdb")]
    public void Cluster2_NestDepthAggregateSnapshotRequery_AccdbAndMdb_MatchesOracle(string fixture, string ext)
    {
        // evidence/r-txn-1b/nest-depth-recordset-writes (215bf01475.a1 #144..#208)
        // evidence/r-txn-1b/nest-depth-recordset-writes-mdb (6f861a9465.a1 #144..#208).
        DatabaseObject db = Open(fixture, readOnly: false, ext: ext);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        SelectRecordsetObject rd = OpenSelect(db, "SELECT SUM(V) AS Tot, COUNT(*) AS Cnt FROM Lv", 4);
        Assert.Equal(24, IntValue(Ok(SelectFieldValue(rd, "Cnt"))));

        // Inside nested transactions (depths 1..3), aggregate snapshot Requery fails 3246 without IErrorInfo.
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(ws, "BeginTrans"));
        AssertDaoError(Method(rd, "Requery"), 3246, "DAO.Recordset", "Operation not supported in transactions.", publishesErrorInfo: false);
        Assert.Equal(24, IntValue(Ok(SelectFieldValue(rd, "Cnt"))));

        Ok(Method(ws, "Rollback"));
        AssertDaoError(Method(rd, "Requery"), 3246, "DAO.Recordset", "Operation not supported in transactions.", publishesErrorInfo: false);

        // Once back at depth 0, Requery succeeds on both ACCDB and Jet 4 MDB.
        Ok(Method(ws, "Rollback"));
        Ok(Method(rd, "Requery"));
        Assert.Equal(24, IntValue(Ok(SelectFieldValue(rd, "Cnt"))));
        Ok(Method(rd, "Close"));
    }

    [Fact]
    public void Cluster2_TempQueryDefRecordsetRollback_MatchesOracle()
    {
        // evidence/r-txn-1b/temp-querydef-recordset-rollback (698b07d998.a1 calls #7..#25).
        DatabaseObject db = Open(Txn1bAccdb, readOnly: false);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        Ok(Method(ws, "BeginTrans"));
        QueryDefObject qt = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT ID, V FROM R ORDER BY ID")));
        SelectRecordsetObject rq = Recover<SelectRecordsetObject>(Ok(Method(qt, "OpenRecordset", 2)));
        while (!BoolValue(Ok(Get(rq, "EOF"))))
        {
            Ok(Method(rq, "MoveNext"));
        }
        Ok(Method(db, "Execute", "UPDATE R SET V = V + 1 WHERE ID = 1", 128));
        Ok(Method(rq, "MoveFirst"));
        Assert.Equal(11, IntValue(Ok(SelectFieldValue(rq, "V"))));
        while (!BoolValue(Ok(Get(rq, "EOF"))))
        {
            Ok(Method(rq, "MoveNext"));
        }

        Ok(Method(ws, "Rollback"));

        // #18-#22: MoveFirst -> 3420, EOF -> True, Requery -> 3420, qt.OpenRecordset(2) -> 3420 from DAO.Database!
        AssertDaoError(Method(rq, "MoveFirst"), 3420, "DAO.Recordset", DaoErrors.ObjectInvalid, publishesErrorInfo: false);
        Assert.True(BoolValue(Ok(Get(rq, "EOF"))));
        AssertDaoError(Method(rq, "Requery"), 3420, "DAO.Recordset", DaoErrors.ObjectInvalid, publishesErrorInfo: false);
        Assert.True(BoolValue(Ok(Get(rq, "EOF"))));
        AssertDaoError(Method(qt, "OpenRecordset", 2), 3420, "DAO.Database", DaoErrors.ObjectInvalid, publishesErrorInfo: false);
        // r-txn-1b/temp-querydef-execute-rollback call 19 admits SQL get after depth-1 rollback; unrecorded members stay refused.
        Assert.Equal("SELECT ID, V FROM R ORDER BY ID", TextValue(Ok(Get(qt, "SQL"))));
        AssertNotModelled(Get(qt, "Type"), "NotModelled.Txn.TempQueryDefAfterRollback");
        Ok(Method(rq, "Close"));
    }

    [Fact]
    public void Cluster2_DdlDropTableWithOpenRecordset_MatchesOracle()
    {
        // evidence/r-txn-1b/ddl-drop-table-with-open-recordset (d4c33c403b.a1 calls #7..#35).
        DatabaseObject db = Open(Txn1bAccdb, readOnly: false);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        Ok(Method(ws, "BeginTrans"));
        RecordsetObject rs = OpenTable(db, "S", 2);
        Ok(Method(rs, "MoveFirst"));
        AssertDaoError(Method(db, "Execute", "DROP TABLE S", 128), 3211, "DAO.Database", publishesErrorInfo: false);
        Assert.Equal(11, IntValue(Ok(TableFieldValue(rs, "ID"))));

        Ok(Method(ws, "Rollback"));

        // #29-#31: rs.MoveFirst -> 3420; rs.Fields succeeds (Count=4) and Field.Value -> 3420 (DAO.Field + IErrorInfo).
        AssertDaoError(Method(rs, "MoveFirst"), 3420, "DAO.Recordset", DaoErrors.ObjectInvalid, publishesErrorInfo: false);
        FieldsObject flds = Recover<FieldsObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(4, Int16Value(Ok(Get(flds, "Count"))));
        for (int i = 0; i < 4; i++)
        {
            FieldObject f = Recover<FieldObject>(Ok(Get(flds, "Item", i)));
            AssertDaoError(Get(f, "Value"), 3420, "DAO.Field", DaoErrors.ObjectInvalid, publishesErrorInfo: true);
        }
        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // Cluster 3 — SelectRecordset Metadata (Union Properties & EqNumericDomains SourceTable)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(Sql1Accdb, ".accdb")]
    [InlineData(Sql1Mdb, ".mdb")]
    public void Cluster3_UnionFieldProperties_AccdbAndMdb_MatchesOracle(string fixture, string ext)
    {
        // evidence/r-sql-1/union-binding (968666d2bf.a1 #8[0].5..#78[0].5),
        // evidence/r-sql-1/union-types (319d8d2279.a1 #28[0].5..#88[0].5),
        // evidence/r-sql-1/union-types-mdb (63df53cfcd.a1 #28[0].5..#88[0].5).
        DatabaseObject db = Open(fixture, readOnly: true, ext: ext);

        (string sql, short expectedType, int expectedSize)[] cases =
        [
            ("SELECT id AS a, name AS b FROM L UNION SELECT rid AS c, qty AS d FROM R", 4, 4),
            ("SELECT id AS v FROM L WHERE 1 = 0 UNION SELECT name FROM L", 10, 255),
            ("SELECT d AS v FROM E UNION SELECT name FROM L", 10, 255),
            ("TABLE L UNION SELECT rid, 'r' FROM R", 4, 4),
            ("SELECT * FROM QL UNION SELECT rid, 'r' FROM R", 4, 4),
            ("SELECT id, name FROM L UNION SELECT * FROM QL2", 4, 4),
            ("SELECT l AS v FROM N UNION SELECT t FROM N", 10, 255),
            ("SELECT dt AS v FROM N UNION SELECT d FROM N", 10, 255),
            ("SELECT c AS v FROM N UNION SELECT Null FROM L", 5, 8),
        ];

        foreach ((string sql, short expectedType, int expectedSize) in cases)
        {
            SelectRecordsetObject rs = OpenSelect(db, sql, 4);
            SelectFieldsObject flds = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
            SelectFieldObject f0 = Recover<SelectFieldObject>(Ok(Get(flds, "Item", 0)));
            Assert.Equal(expectedType, Int16Value(Ok(Get(f0, "Type"))));
            Assert.Equal(expectedSize, IntValue(Ok(Get(f0, "Size"))));
            Assert.Equal("", TextValue(Ok(Get(f0, "SourceTable"))));
            Assert.Equal("", TextValue(Ok(Get(f0, "SourceField"))));

            PropertiesObject props = Recover<PropertiesObject>(Ok(Get(f0, "Properties")));
            PropertyObject prec = Recover<PropertyObject>(Ok(Get(props, "Item", "Precision")));
            PropertyObject scale = Recover<PropertyObject>(Ok(Get(props, "Item", "Scale")));
            Assert.Equal(1033, Int16Value(Ok(Get(prec, "Value"))));
            Assert.Equal(0, Int16Value(Ok(Get(scale, "Value"))));
            AssertDaoError(Get(props, "Item", "DecimalPlaces"), 3270, "DAO.Properties", "Property not found.", publishesErrorInfo: false);

            Ok(Method(rs, "Close"));
        }

        // ut7 ("SELECT t AS v FROM S UNION ALL SELECT m FROM S"): Type=12, Size=120 (r-sql-1/union-types #499),
        // and Field.Properties succeed (Precision=1033, Scale=0, DecimalPlaces=3270).
        {
            SelectRecordsetObject ut7 = OpenSelect(db, "SELECT t AS v FROM S UNION ALL SELECT m FROM S", 4);
            SelectFieldsObject flds = Recover<SelectFieldsObject>(Ok(Get(ut7, "Fields")));
            SelectFieldObject f0 = Recover<SelectFieldObject>(Ok(Get(flds, "Item", 0)));
            Assert.Equal(12, Int16Value(Ok(Get(f0, "Type"))));
            Assert.Equal(120, IntValue(Get(f0, "Size")));
            PropertiesObject props = Recover<PropertiesObject>(Ok(Get(f0, "Properties")));
            Assert.Equal(1033, Int16Value(Ok(Get(Recover<PropertyObject>(Ok(Get(props, "Item", "Precision"))), "Value"))));
            Assert.Equal(0, Int16Value(Ok(Get(Recover<PropertyObject>(Ok(Get(props, "Item", "Scale"))), "Value"))));
            AssertDaoError(Get(props, "Item", "DecimalPlaces"), 3270, "DAO.Properties", "Property not found.", publishesErrorInfo: false);
            Ok(Method(ut7, "Close"));
        }

        // ub3 / ut8 (Wave 86 Track 1: r-sql-1/union-binding #26, r-sql-1/union-types #76): Null-first pure distinct UNION
        // over Long / Currency now opens cleanly with Type=10, Size=255; ut5 / ut6 stay refused at RepresentativeSpelling.
        foreach (string nullFirstSql in new[]
        {
            "SELECT Null AS v FROM L UNION SELECT id FROM L",
            "SELECT Null AS v FROM L UNION SELECT c FROM N",
        })
        {
            SelectRecordsetObject nf = OpenSelect(db, nullFirstSql, 4);
            SelectFieldsObject nfFlds = Recover<SelectFieldsObject>(Ok(Get(nf, "Fields")));
            SelectFieldObject nf0 = Recover<SelectFieldObject>(Ok(Get(nfFlds, "Item", 0)));
            Assert.Equal(10, Int16Value(Ok(Get(nf0, "Type"))));
            Assert.Equal(255, IntValue(Get(nf0, "Size")));
            Ok(Method(nf, "Close"));
        }
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT name AS v FROM L UNION SELECT t FROM S", 4), "NotModelled.RepresentativeSpelling");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT t AS v FROM S UNION SELECT m FROM S", 4), "NotModelled.RepresentativeSpelling");
    }

    [Fact]
    public void Cluster3_EqNumericDomains_GroupByCaseCollidingSourceTable_MatchesOracle()
    {
        // evidence/r-sql-1/eq-numeric-domains (86439dd58d.a1 calls #6..#78).
        DatabaseObject db = Open(Sql1Accdb, readOnly: true);

        (string sql, string expectedSourceTable)[] cases =
        [
            ("SELECT d, Count(*) AS n FROM N GROUP BY d", "n"),
            ("SELECT DISTINCT s FROM N", "N"),
            ("SELECT c, Count(*) AS n FROM N GROUP BY c", "n"),
            ("SELECT dt, Count(*) AS n FROM N GROUP BY dt", "n"),
            ("SELECT v, Count(*) AS n FROM NB GROUP BY v", "NB"),
            ("SELECT v, Count(*) AS n FROM NS GROUP BY v", "NS"),
            ("SELECT d, Count(*) AS n FROM E GROUP BY d", "E"),
        ];

        foreach ((string sql, string expectedSourceTable) in cases)
        {
            SelectRecordsetObject rs = OpenSelect(db, sql, 4);
            SelectFieldsObject flds = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
            SelectFieldObject f0 = Recover<SelectFieldObject>(Ok(Get(flds, "Item", 0)));
            Assert.Equal(expectedSourceTable, TextValue(Ok(Get(f0, "SourceTable"))));
            PropertiesObject props = Recover<PropertiesObject>(Ok(Get(f0, "Properties")));
            Assert.Equal(1033, Int16Value(Ok(Get(Recover<PropertyObject>(Ok(Get(props, "Item", "Precision"))), "Value"))));
            Assert.Equal(0, Int16Value(Ok(Get(Recover<PropertyObject>(Ok(Get(props, "Item", "Scale"))), "Value"))));
            AssertDaoError(Get(props, "Item", "DecimalPlaces"), 3270, "DAO.Properties", "Property not found.", publishesErrorInfo: false);
            Ok(Method(rs, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private DatabaseObject Open(string fixtureHash, bool readOnly, string ext = ".accdb")
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w85-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, CalcDb.Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(fixtureHash));
        _files.Add(path);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(_engine.DefaultWorkspace, "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private SelectRecordsetObject OpenSelect(DatabaseObject db, string sql, int type) =>
        Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, type)));

    private RecordsetObject OpenTable(DatabaseObject db, string table, int type) =>
        Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", table, type)));

    private CallResult SelectFieldValue(SelectRecordsetObject rs, string name)
    {
        SelectFieldsObject fields = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
        SelectFieldObject field = Recover<SelectFieldObject>(Ok(Get(fields, "Item", name)));
        return Get(field, "Value");
    }

    private CallResult PutSelectFieldValue(SelectRecordsetObject rs, string name, object? value)
    {
        SelectFieldsObject fields = Recover<SelectFieldsObject>(Ok(Get(rs, "Fields")));
        SelectFieldObject field = Recover<SelectFieldObject>(Ok(Get(fields, "Item", name)));
        return Put(field, "Value", value);
    }

    private CallResult TableFieldValue(RecordsetObject rs, string name)
    {
        FieldsObject fields = Recover<FieldsObject>(Ok(Get(rs, "Fields")));
        FieldObject field = Recover<FieldObject>(Ok(Get(fields, "Item", name)));
        return Get(field, "Value");
    }

    [Fact]
    public void Cluster2_Gate4TightenedGuards()
    {
        DatabaseObject db = Open(Txn1bAccdb, readOnly: false);
        WorkspaceObject ws = _engine.DefaultWorkspace;

        // 1) DISTINCT snapshot Requery inside an active transaction stays refused by name (not 3246).
        SelectRecordsetObject distSnap = OpenSelect(db, "SELECT DISTINCT V FROM R", 4);
        Ok(Method(ws, "BeginTrans"));
        AssertNotModelled(Method(distSnap, "Requery"), "NotModelled.QueryRecordsetRequery");
        Ok(Method(ws, "Rollback"));
        Ok(Method(distSnap, "Close"));

        // 2) After Close() on a rollback-invalidated table-type Recordset, AbsolutePosition and EditMode fail 3420 (not 3251 / 0).
        //    On a rollback-invalidated SELECT snapshot, MoveFirst refuses by name (only dynaset MoveFirst is recorded).
        //    On a rolled-back temporary QueryDef, OpenRecordset(4) refuses by name (only OpenRecordset(2) is recorded).
        Ok(Method(ws, "BeginTrans"));
        RecordsetObject kt = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "R", 1)));
        SelectRecordsetObject ks = OpenSelect(db, "SELECT ID, V, Z FROM R ORDER BY ID", 4);
        QueryDefObject qt = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT ID, V, Z FROM R ORDER BY ID")));
        Ok(Method(ws, "Rollback"));

        AssertDaoError(Get(kt, "AbsolutePosition"), 3251, "DAO.Recordset", publishesErrorInfo: false);
        Ok(Method(kt, "Close"));
        AssertDaoError(Get(kt, "AbsolutePosition"), 3420, "DAO.Recordset", publishesErrorInfo: false);
        AssertDaoError(Get(kt, "EditMode"), 3420, "DAO.Recordset", publishesErrorInfo: false);

        AssertNotModelled(Method(ks, "MoveFirst"), "NotModelled.Txn.RecordsetAfterRollback");
        Ok(Method(ks, "Close"));

        AssertNotModelled(Method(qt, "OpenRecordset", 4), "NotModelled.Txn.TempQueryDefAfterRollback");
        AssertDaoError(Method(qt, "OpenRecordset", 2), 3420, "DAO.Database", publishesErrorInfo: false);
        Ok(Method(qt, "Close"));
    }

    private void AssertSingleParameter(QueryDefObject qd, string expectedName, short expectedType)
    {
        DefinitionCollection ps = Recover<DefinitionCollection>(Ok(Get(qd, "Parameters")));
        Assert.Equal(1, Int16Value(Ok(Get(ps, "Count"))));
        ParameterObject p = Recover<ParameterObject>(Ok(Get(ps, "Item", 0)));
        Assert.Equal(expectedName, TextValue(Ok(Get(p, "Name"))));
        Assert.Equal(expectedType, Int16Value(Ok(Get(p, "Type"))));
        Assert.Equal(1, Int16Value(Ok(Get(p, "Direction"))));
        CallResult val = Ok(Get(p, "Value"));
        NativeVariant v = val.HasScalar ? val.Scalar : *val.Value!.Pointer;
        Assert.Equal(VarType.Empty, (VarType)v.Vt);
        val.ReleaseUntaken();
    }

    private void AssertLastEngineError(int expectedNumber, string expectedSource)
    {
        IReadOnlyList<Failure> errors = _engine.Errors;
        Assert.Single(errors);
        Assert.Equal(expectedNumber, errors[0].Number);
        Assert.Equal(expectedSource, errors[0].Source);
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
                v->Int64 = b ? -1 : 0;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = i;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            default:
                throw new NotSupportedException(value.GetType().Name);
        }
        return (nint)v;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        var cells = new nint[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(target.Declaration.Member(member, kind), cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyPut, args);

    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private static CallResult Ok(CallResult result)
    {
        Assert.Null(result.Failure);
        return result;
    }

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description);
    }

    private static void AssertDaoError(CallResult result, int expectedNumber, string expectedSource, string? expectedDescription = null, bool? publishesErrorInfo = null)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(expectedNumber, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
        if (publishesErrorInfo is bool expectedInfo)
        {
            Assert.Equal(expectedInfo, result.Failure.PublishesErrorInfo);
        }
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short value = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static int IntValue(CallResult result)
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
        bool value = v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static void AssertNullVariant(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Null, (VarType)v.Vt);
        result.ReleaseUntaken();
    }

    private static void AssertNullByteArray(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        Assert.Equal(0, v.Pointer);
        result.ReleaseUntaken();
        result.Value?.Dispose();
    }

    private static byte[] BytesValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        Assert.NotEqual(0, v.Pointer);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] bytes = new byte[shape[0].Count];
        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), bytes.Length).CopyTo(bytes);
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return bytes;
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add((obj, result.Scalar.Pointer));
        return obj;
    }
}
