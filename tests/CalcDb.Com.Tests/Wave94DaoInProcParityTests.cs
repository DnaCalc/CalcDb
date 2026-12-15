using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.OleDb;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 94 Track 2 parity tests (W-08 / W-09 / W-L5; R-STRING-1 STR-LV, R-CURSOR-1 CUR-BULK, R-PAR-1, R-EXPR-1
/// EXPR-MUTATION, R-OLEDB-1 OLE-ERROR):
/// <list type="bullet">
/// <item><c>r-q32-dao-select-lv/q3-lv-deleted-accdb</c>, <c>q3-lv-deleted-mdb</c>: <c>FieldSize</c> and <c>GetChunk</c>
/// return DAO <c>3021</c> on a self-deleted SELECT dynaset row (<c>rs.Delete()</c>) and <c>3167</c> on an externally
/// deleted row, with non-LV <c>3259</c> winning over both.</item>
/// <item><c>r-q32-dao-select-lv/q4-getrows-deleted-*</c>, <c>q4-getrows-states-*</c>: <c>SelectRecordset.GetRows</c>
/// on a self-deleted row returns <c>S_OK</c> with <c>[0+0, 0+cols]</c>, leaving <c>BOF=False</c>, <c>EOF=False</c>,
/// and <c>DBEngine.Errors</c> untouched.</item>
/// <item><c>r-q32-dao-select-lv/q4-getrows-ceiling-*</c>: <c>SelectRecordset.GetRows</c> returns the unshrunk
/// <c>[0+cols, 0+NumRows]</c> array when the unused tail reaches <c>2^31</c> bytes, while keeping the unprobed middle
/// band refused as <c>NotModelled.GetRowsUnshrunkArray</c>.</item>
/// <item><c>r-fix-expr-sql/err-where-order-attributed</c>: ACCDB ad-hoc SELECT snapshot <c>GetRows</c> encountering a
/// mid-scan <c>WHERE</c> fetch failure after earlier rows returns <c>S_OK</c> with the earlier rows, leaves
/// <c>EOF=False</c>, and records DAO <c>3071</c> in <c>DBEngine.Errors</c>.</item>
/// <item><c>r-q32-dao-select-lv/create-mdb</c>: Jet 4 MDB <c>OpenRecordset(table, dbOpenTable)</c> flushes a pending
/// attached <c>TableDef.Fields.Append</c> deferred TableDef write cleanly.</item>
/// <item><c>r-q42-field-rule-and/azl-explicit-false-*</c>, <c>azl-false-order-*</c>, <c>rule-and2-ne-*</c>: ADO
/// ad-hoc <c>Connection.Execute</c> <c>INSERT ... VALUES</c> maps ACE <c>3315</c> (<c>AllowZeroLength=False</c>) and
/// field-level <c>3316</c> (<c>ValidationRule</c> with <c>ValidationText</c>) to <c>0x80004005</c> / <c>5003000</c> /
/// <c>IID_ICommand</c> while keeping unrecorded neighbours refused as <c>NotModelled.AdoProviderError</c>.</item>
/// <item><c>W-L5</c> (<c>OLE-ERROR</c>): <c>OleDbErrorPublisher.Publish</c> publishes an <c>OleDbErrorObject</c>
/// (<c>IErrorInfo</c> + <c>IErrorRecords</c>) via <c>ErrorPublication.SetRawErrorInfo</c> to the thread's COM error
/// slot for external <c>GetErrorInfo(0)</c> consumers without incrementing <c>ModuleLifetime.Objects</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave94DaoInProcParityTests : ComManagedTestBase
{
    private const string RQ32Accdb = "55b55055cb8bcf929f6a3b29450ed0545dcb638b14d5b2a4134ac9f15588b0d0";
    private const string RQ32Mdb = "cbce097e8ef4b8b84f6244a661c7e386a2469aab64057be068e5a169a2e3b1f2";
    private const string RFixExprSqlPar = "9dfb95eee7dd18b5aa19cb8b7ca5ad65eb1509febcff1827b8faf6a50c4d1533";
    private const string RQ37PlainAccdb = "5bd002eaf9f69ab1719d0ebf7e263e6853327f1c42c82f906966dca4854cb0f1";
    private const string RQ37PlainMdb = "136bce0e84a9c979a0cb63ef86039e70ecb8114ad27a2ccc22279f2c45ea6645";

    [Theory]
    [InlineData(RQ32Accdb, ".accdb")]
    [InlineData(RQ32Mdb, ".mdb")]
    public void RQ32_Q3_FieldSize_and_GetChunk_self_deleted_3021_vs_external_deleted_3167(string fixture, string ext)
    {
        // Replays evidence/r-q32-dao-select-lv/q3-lv-deleted-accdb & q3-lv-deleted-mdb (calls 4-40).
        string path = CopyFixture(fixture, ext);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false);

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT ID, FBin, FOle, FMemo, FLong FROM T WHERE ID >= 3 ORDER BY ID", DbOpenDynaset)));
        DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fMemo = Item(fl, "FMemo");
        DispatchObject fOle = Item(fl, "FOle");
        DispatchObject fBin = Item(fl, "FBin");
        DispatchObject fLong = Item(fl, "FLong");

        // Self-delete row ID=3 via rs.Delete() -> LV FieldSize/GetChunk fail 3021 ("No current record.", DAO.Field, no IErrorInfo);
        // non-LV fields still fail 3259 ("Invalid field data type.").
        Ok(Method(rs, "Delete"));
        AssertDaoFailure(Get(fMemo, "FieldSize"), 3021, "DAO.Field", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
        AssertDaoFailure(Get(fOle, "FieldSize"), 3021, "DAO.Field", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
        AssertDaoFailure(Get(fBin, "FieldSize"), 3259, "DAO.Field", DaoErrors.InvalidFieldType, publishesErrorInfo: false);
        AssertDaoFailure(Get(fLong, "FieldSize"), 3259, "DAO.Field", DaoErrors.InvalidFieldType, publishesErrorInfo: false);

        AssertDaoFailure(Method(fMemo, "GetChunk", 0, 4), 3021, "DAO.Field", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
        AssertDaoFailure(Method(fOle, "GetChunk", 0, 4), 3021, "DAO.Field", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
        AssertDaoFailure(Method(fBin, "GetChunk", 0, 4), 3259, "DAO.Field", DaoErrors.InvalidFieldType, publishesErrorInfo: false);
        AssertDaoFailure(Method(fLong, "GetChunk", 0, 4), 3259, "DAO.Field", DaoErrors.InvalidFieldType, publishesErrorInfo: false);

        // Negative GetChunk args on self-deleted row stay refused by name (unrecorded precedence).
        AssertNotModelledCode(Method(fMemo, "GetChunk", -1, 4), "NotModelled.GetChunkNegativeState");

        // Self-deleted row inside BeginTrans refuses by name (NotModelled.FieldSizeDeletedRowInTransaction / GetChunkDeletedRowInTransaction).
        string txnLvPath = CopyFixture(fixture, ext);
        DBEngineObject txnEng = CreateDaoEngine(fresh: true);
        DatabaseObject txnDb = OpenDaoPath(txnLvPath, exclusive: false, readOnly: false, engine: txnEng);
        Ok(Method(txnEng, "BeginTrans"));
        try
        {
            SelectRecordsetObject rsTxn = Recover<SelectRecordsetObject>(Ok(Method(txnDb, "OpenRecordset",
                "SELECT ID, FMemo FROM T WHERE ID >= 3 ORDER BY ID", DbOpenDynaset)));
            DispatchObject fTxnMemo = Item(Recover<DispatchObject>(Ok(Get(rsTxn, "Fields"))), "FMemo");
            Ok(Method(rsTxn, "Delete"));
            AssertNotModelledCode(Get(fTxnMemo, "FieldSize"), "NotModelled.FieldSizeDeletedRowInTransaction");
            AssertNotModelledCode(Method(fTxnMemo, "GetChunk", 0, 4), "NotModelled.GetChunkDeletedRowInTransaction");
            Ok(Method(rsTxn, "Close"));
        }
        finally
        {
            Ok(Method(txnEng, "Rollback"));
        }

        // MoveNext to row ID=4, then delete ID=4 externally -> LV FieldSize/GetChunk fail 3167 ("Record is deleted.", no IErrorInfo);
        // non-LV fields still fail 3259.
        Ok(Method(rs, "MoveNext"));
        Ok(Method(db, "Execute", "DELETE FROM T WHERE ID = 4", 128));
        AssertDaoFailure(Get(fMemo, "FieldSize"), 3167, "DAO.Field", DaoErrors.RecordDeleted, publishesErrorInfo: false);
        AssertDaoFailure(Get(fOle, "FieldSize"), 3167, "DAO.Field", DaoErrors.RecordDeleted, publishesErrorInfo: false);
        AssertDaoFailure(Get(fBin, "FieldSize"), 3259, "DAO.Field", DaoErrors.InvalidFieldType, publishesErrorInfo: false);
        AssertDaoFailure(Get(fLong, "FieldSize"), 3259, "DAO.Field", DaoErrors.InvalidFieldType, publishesErrorInfo: false);

        AssertDaoFailure(Method(fMemo, "GetChunk", 0, 4), 3167, "DAO.Field", DaoErrors.RecordDeleted, publishesErrorInfo: false);
        AssertDaoFailure(Method(fOle, "GetChunk", 0, 4), 3167, "DAO.Field", DaoErrors.RecordDeleted, publishesErrorInfo: false);
        AssertDaoFailure(Method(fBin, "GetChunk", 0, 4), 3259, "DAO.Field", DaoErrors.InvalidFieldType, publishesErrorInfo: false);
        AssertDaoFailure(Method(fLong, "GetChunk", 0, 4), 3259, "DAO.Field", DaoErrors.InvalidFieldType, publishesErrorInfo: false);

        Ok(Method(rs, "Close"));
    }

    [Theory]
    [InlineData(RQ32Accdb, ".accdb")]
    [InlineData(RQ32Mdb, ".mdb")]
    public void RQ32_Q4_GetRows_self_deleted_row_states_and_refused_neighbours(string fixture, string ext)
    {
        // Replays evidence/r-q32-dao-select-lv/q4-getrows-deleted-accdb, q4-getrows-deleted-mdb,
        // q4-getrows-states-accdb, and q4-getrows-states-mdb.
        string path = CopyFixture(fixture, ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        // 1. Self-deleted row 0 with clean Errors -> S_OK [0+0, 0+2], BOF=False, EOF=False, Errors.Count=0.
        SelectRecordsetObject rd1 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT ID, FLong FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rd1, "Delete"));
        using (OwnedVariant emptyArr = TakeArray(Ok(Method(rd1, "GetRows", 2))))
        {
            Assert.Equal([(0, 0), (0, 2)], SafeArrays.Shape(emptyArr.Pointer->Pointer));
        }
        Assert.False(BoolValue(Ok(Get(rd1, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rd1, "EOF"))));
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)0, Int16Value(Ok(Get(errs, "Count"))));
        Ok(Method(rd1, "Close"));

        // 2. Self-deleted row 0 after a prior 3021 error -> S_OK [0+0, 0+2] and prior 3021 survives untouched in Errors
        //    (q4-getrows-states-accdb / -mdb calls 11-16).
        SelectRecordsetObject rd2 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT ID, FLong FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rd2, "MoveLast"));
        Ok(Method(rd2, "MoveNext"));
        AssertDaoFailure(Method(rd2, "GetRows", 2), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
        Ok(Method(rd2, "MoveFirst"));
        Ok(Method(rd2, "Delete"));
        using (OwnedVariant emptyArr2 = TakeArray(Ok(Method(rd2, "GetRows", 2))))
        {
            Assert.Equal([(0, 0), (0, 2)], SafeArrays.Shape(emptyArr2.Pointer->Pointer));
        }
        Assert.Equal((short)1, Int16Value(Ok(Get(errs, "Count"))));
        Assert.Equal(3021, Int32Value(Ok(Get(Item(errs, 0), "Number"))));
        Ok(Method(rd2, "Close"));

        // 3. Refused neighbour: self-deleted row with expression column -> NotModelled.GetRowsDeletedRowExpression.
        SelectRecordsetObject rdExpr = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT ID, FLong + 1 AS E FROM T ORDER BY ID", DbOpenDynaset)));
        Ok(Method(rdExpr, "Delete"));
        AssertNotModelledCode(Method(rdExpr, "GetRows", 2), "NotModelled.GetRowsDeletedRowExpression");
        Ok(Method(rdExpr, "Close"));

        // 4. Refused neighbour: self-deleted row inside BeginTrans -> NotModelled.GetRowsDeletedRowInTransaction
        //    (fresh fixture copy so Jet 4 MDB data page 22 is not emptied after earlier deletes).
        string txnPath = CopyFixture(fixture, ext);
        DatabaseObject dbTxn = OpenDaoPath(txnPath, exclusive: false, readOnly: false, engine: eng);
        Ok(Method(eng, "BeginTrans"));
        try
        {
            SelectRecordsetObject rdTxn = Recover<SelectRecordsetObject>(Ok(Method(dbTxn, "OpenRecordset",
                "SELECT ID, FLong FROM T ORDER BY ID", DbOpenDynaset)));
            Ok(Method(rdTxn, "Delete"));
            AssertNotModelledCode(Method(rdTxn, "GetRows", 2), "NotModelled.GetRowsDeletedRowInTransaction");
            Ok(Method(rdTxn, "Close"));
        }
        finally
        {
            Ok(Method(eng, "Rollback"));
        }
    }

    [Fact]
    public void RFixExprSql_GetRows_mid_scan_WHERE_fetch_failure_returns_partial_rows_and_records_3071()
    {
        // Replays evidence/r-fix-expr-sql/err-where-order-attributed (calls 6-108).
        string path = CopyFixture(RFixExprSqlPar, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));

        // (a) Unfiltered WHERE 1 / zm > 0 hits row 100 (zm=0): GetRows(300) returns S_OK with rows 1..99,
        //     EOF=False, and DBEngine.Errors(0) = 3071 from DAO.Recordset.
        AssertDaoFailure(Method(db, "Execute", "DROP TABLE RfixNoSuchMarker"), 3376, "DAO.Database",
            "Table 'RfixNoSuchMarker' does not exist.", publishesErrorInfo: false);
        SelectRecordsetObject rs0 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT id FROM ER WHERE 1 / zm > 0", DbOpenSnapshot)));
        Assert.Equal(3376, Int32Value(Ok(Get(Item(errs, 0), "Number"))));

        using (OwnedVariant rows0 = TakeArray(Ok(Method(rs0, "GetRows", 300))))
        {
            Assert.Equal([(0, 1), (0, 99)], SafeArrays.Shape(rows0.Pointer->Pointer));
            NativeVariant* first = (NativeVariant*)SafeArrays.ElementPointer(rows0.Pointer->Pointer, 0, 0);
            NativeVariant* last = (NativeVariant*)SafeArrays.ElementPointer(rows0.Pointer->Pointer, 0, 98);
            Assert.Equal(1, (int)first->Int64);
            Assert.Equal(99, (int)last->Int64);
        }
        Assert.Equal((short)1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Item(errs, 0);
        Assert.Equal(3071, Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal("DAO.Recordset", TextValue(Ok(Get(err0, "Source"))));
        Assert.Equal(DaoErrors.ExpressionTooComplex, TextValue(Ok(Get(err0, "Description"))));
        Assert.False(BoolValue(Ok(Get(rs0, "EOF"))));

        // Neighbours: subsequent GetRows refuses NotModelled.GetRowsFetchFailure and BOF hits WhereFailureGuard.
        AssertNotModelledCode(Method(rs0, "GetRows", 10), "NotModelled.GetRowsFetchFailure");
        AssertNotModelledCode(Get(rs0, "BOF"), "NotModelled.QueryRecordsetAfterWhereFailure");
        Ok(Method(rs0, "Close"));

        // (b) WHERE id < 50 OR 1 / zm > 0 (call 46-55) and WHERE IIf(id < 50, True, 1 / zm > 0) (call 85-94)
        //     behave identically: S_OK [0+1, 0+99], EOF=False, Errors(0) = 3071.
        foreach (string sql in new[]
        {
            "SELECT id FROM ER WHERE id < 50 OR 1 / zm > 0",
            "SELECT id FROM ER WHERE IIf(id < 50, True, 1 / zm > 0)",
        })
        {
            AssertDaoFailure(Method(db, "Execute", "DROP TABLE RfixNoSuchMarker"), 3376, "DAO.Database",
                "Table 'RfixNoSuchMarker' does not exist.", publishesErrorInfo: false);
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
            using (OwnedVariant partial = TakeArray(Ok(Method(rs, "GetRows", 300))))
            {
                Assert.Equal([(0, 1), (0, 99)], SafeArrays.Shape(partial.Pointer->Pointer));
            }
            Assert.Equal(3071, Int32Value(Ok(Get(Item(errs, 0), "Number"))));
            Assert.Equal("DAO.Recordset", TextValue(Ok(Get(Item(errs, 0), "Source"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Ok(Method(rs, "Close"));
        }

        // (c) Short-circuited/bounded WHERE id < 50 AND 1 / zm > 0 (call 20-29) does not hit row 100:
        //     returns 49 rows, EOF=True, and leaves prior 3376 marker in Errors untouched.
        AssertDaoFailure(Method(db, "Execute", "DROP TABLE RfixNoSuchMarker"), 3376, "DAO.Database",
            "Table 'RfixNoSuchMarker' does not exist.", publishesErrorInfo: false);
        SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT id FROM ER WHERE id < 50 AND 1 / zm > 0", DbOpenSnapshot)));
        using (OwnedVariant rows1 = TakeArray(Ok(Method(rs1, "GetRows", 300))))
        {
            Assert.Equal([(0, 1), (0, 49)], SafeArrays.Shape(rows1.Pointer->Pointer));
        }
        Assert.Equal(3376, Int32Value(Ok(Get(Item(errs, 0), "Number"))));
        Assert.True(BoolValue(Ok(Get(rs1, "EOF"))));
        Ok(Method(rs1, "Close"));
    }

    [Fact]
    public void RQ32_CreateMdb_OpenRecordset_table_type_flushes_pending_Fields_Append_deferred_tdef()
    {
        // Replays evidence/r-q32-dao-select-lv/create-mdb (calls 3-26): attached TableDef.Fields.Append on Jet 4 MDB
        // followed by OpenRecordset("T", dbOpenTable) flushes the pending deferred TableDef commit cleanly.
        string path = TempPath(".mdb");
        DatabaseObject db = CreateDaoDatabase(path, options: DbVersion40);

        Ok(Method(db, "Execute",
            "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, FBin BINARY(16), FOle LONGBINARY, FMemo MEMO, FLong LONG, FText TEXT(32), FDouble DOUBLE)"));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject tdf = Item(tdfs, "T");
        DispatchObject dfld = Recover<DispatchObject>(Ok(Method(tdf, "CreateField", "FDec", 20)));
        DispatchObject dfls = Recover<DispatchObject>(Ok(Get(tdf, "Fields")));
        Ok(Method(dfls, "Append", dfld));

        // Explicit Type=1 (dbOpenTable) after attached Fields.Append succeeds and allows table edits.
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenTable)));
        Ok(Method(rs, "AddNew"));
        DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Put(Item(fl, "ID"), "Value", 1));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "Close"));

        // Unrecorded neighbour: MDB TableDefs.Append followed by OpenRecordset with omitted Type stays refused by name.
        DispatchObject td2 = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "T2")));
        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(td2, "CreateField", "ID", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td2, "Fields"))), "Append", f2));
        Ok(Method(tdfs, "Append", td2));
        AssertNotModelledCode(Method(db, "OpenRecordset", "T2"), "NotModelled.OpenRecordsetWithPendingDeferredTableDef");
    }

    [Theory]
    [InlineData(RQ37PlainAccdb, ".accdb")]
    [InlineData(RQ37PlainMdb, ".mdb")]
    public void RQ42_Ado_Connection_Execute_maps_3315_and_field_3316_accdb_and_mdb(string fixture, string ext)
    {
        // Replays evidence/r-q42-field-rule-and/azl-explicit-false-accdb, azl-explicit-false-mdb (calls 51, 95)
        // and evidence/r-q42-field-rule-and/azl-false-order-accdb, azl-false-order-mdb (call 51).

        // 1. Explicit AllowZeroLength = False (3315 beats 3316 on ''):
        string azlPath = CopyFixture(fixture, ext);
        {
            DatabaseObject db = OpenDaoPath(azlPath, exclusive: false, readOnly: false);
            DispatchObject fw = Item(
                Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "T"), "Fields"))),
                "W");
            Ok(Put(fw, "AllowZeroLength", false));
            Ok(Put(fw, "ValidationRule", "= 'a' Or = 'b'"));
            Ok(Put(fw, "ValidationText", "W must be a or b"));
            Ok(Method(db, "Close"));
        }

        byte[] beforeAzl = File.ReadAllBytes(azlPath);
        AdoConnectionObject cnAzl = OpenAceConnection(azlPath);
        CallResult azlFail = Method(cnAzl, "Execute", "INSERT INTO T (ID, W) VALUES (4, '')", -1, 1);
        Assert.NotNull(azlFail.Failure);
        Assert.Equal(FailureKind.Ado, azlFail.Failure!.Kind);
        Assert.Equal(unchecked((int)0x80004005), azlFail.Failure.Scode);
        Assert.Equal(AceErrorSource, azlFail.Failure.Source);
        Assert.Equal("Field 'T.W' cannot be a zero-length string.", azlFail.Failure.Description);
        Assert.Equal(5003000, azlFail.Failure.HelpContext);
        Assert.Equal(AdoObject.IidCommand, azlFail.Failure.ErrorInfoIid);
        Ok(Method(cnAzl, "Close"));
        Assert.Equal(beforeAzl, File.ReadAllBytes(azlPath));

        // 2. Implicit AllowZeroLength ('' reaches field ValidationRule with ValidationText -> 3316):
        string orderPath = CopyFixture(fixture, ext);
        {
            DatabaseObject db = OpenDaoPath(orderPath, exclusive: false, readOnly: false);
            DispatchObject fw = Item(
                Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "T"), "Fields"))),
                "W");
            Ok(Put(fw, "ValidationRule", "= 'a' Or = 'b'"));
            Ok(Put(fw, "ValidationText", "W must be a or b"));
            Ok(Method(db, "Close"));
        }

        byte[] beforeOrder = File.ReadAllBytes(orderPath);
        AdoConnectionObject cnOrder = OpenAceConnection(orderPath);
        CallResult ruleFail = Method(cnOrder, "Execute", "INSERT INTO T (ID, W) VALUES (3, '')", -1, 1);
        Assert.NotNull(ruleFail.Failure);
        Assert.Equal(FailureKind.Ado, ruleFail.Failure!.Kind);
        Assert.Equal(unchecked((int)0x80004005), ruleFail.Failure.Scode);
        Assert.Equal(AceErrorSource, ruleFail.Failure.Source);
        Assert.Equal("W must be a or b", ruleFail.Failure.Description);
        Assert.Equal(5003000, ruleFail.Failure.HelpContext);
        Assert.Equal(AdoObject.IidCommand, ruleFail.Failure.ErrorInfoIid);
        DispatchObject cnErrors = Recover<DispatchObject>(Ok(Get(cnOrder, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(cnErrors, "Count"))));
        DispatchObject cnErr0 = Item(cnErrors, 0);
        Assert.Equal(unchecked((int)0x80004005), Int32Value(Ok(Get(cnErr0, "Number"))));
        Assert.Equal("3316", TextValue(Ok(Get(cnErr0, "SQLState"))));
        Assert.Equal(-541462135, Int32Value(Ok(Get(cnErr0, "NativeError"))));
        Ok(Method(cnOrder, "Close"));
        Assert.Equal(beforeOrder, File.ReadAllBytes(orderPath));

        // 3. Direct AdoSqlErrors.TryMap refusal checks for unrecorded 3315 & 3316 neighbours.
        var f3315 = new SqlFailure(SqlPhase.Execute, 3315, "Field 'T.W' cannot be a zero-length string.");
        Assert.Null(AdoSqlErrors.TryMap(f3315, isSavedQuery: false, out Failure? unm3315Cmd, isConnectionExecuteAction: false, allowAdoZeroLengthViolation: true));
        Assert.Contains("NotModelled.AdoProviderError", unm3315Cmd!.Description);
        Assert.Null(AdoSqlErrors.TryMap(f3315, isSavedQuery: true, out Failure? unm3315Saved, isConnectionExecuteAction: true, allowAdoZeroLengthViolation: true));
        Assert.Contains("NotModelled.AdoProviderError", unm3315Saved!.Description);
        Assert.Null(AdoSqlErrors.TryMap(f3315, isSavedQuery: false, out Failure? unm3315Upd, isConnectionExecuteAction: true, allowAdoZeroLengthViolation: false));
        Assert.Contains("NotModelled.AdoProviderError", unm3315Upd!.Description);

        var f3316 = new SqlFailure(SqlPhase.Execute, 3316, "W must be a or b");
        Assert.Null(AdoSqlErrors.TryMap(f3316, isSavedQuery: false, out Failure? unm3316Table, isConnectionExecuteAction: true, allowAdoFieldValidationRuleViolation: false));
        Assert.Contains("NotModelled.AdoProviderError", unm3316Table!.Description);
        Assert.Null(AdoSqlErrors.TryMap(f3316, isSavedQuery: false, out Failure? unm3316Cmd, isConnectionExecuteAction: false, allowAdoFieldValidationRuleViolation: true));
        Assert.Contains("NotModelled.AdoProviderError", unm3316Cmd!.Description);
        Assert.Null(AdoSqlErrors.TryMap(f3316, isSavedQuery: true, out Failure? unm3316Saved, isConnectionExecuteAction: true, allowAdoFieldValidationRuleViolation: true));
        Assert.Contains("NotModelled.AdoProviderError", unm3316Saved!.Description);
    }

    [Fact]
    public void WL5_OleDbErrorPublisher_publishes_to_Win32_GetErrorInfo_without_ModuleLifetime_leak()
    {
        // W-L5 (II-14 §30; R-OLEDB-1 OLE-ERROR): OleDbErrorPublisher.Publish publishes an independent
        // OleDbErrorObject (IErrorInfo + IErrorRecords) to the thread's COM error slot via
        // ErrorPublication.SetRawErrorInfo -> CalcDb.Values.OleAut.SetErrorInfo without keeping
        // ModuleLifetime.Objects incremented.
        OleDbErrorPublisher.Clear();

        NativeVariant paramBstr = OleDbVariantHelper.FromBstr("p0-value");
        try
        {
            var r0 = new OleDbErrorRecordEntry(
                hrError: OleDbHResults.DB_E_NOTABLE,
                minor: 3078,
                clsid: OleDbDataSourceObject.OwnClsid,
                iid: OleDbIids.ICommand,
                source: OleDbDataSourceObject.OwnProgId,
                description: "Table 'MissingTbl' not found.",
                parameters: [paramBstr]);
            paramBstr = default; // ownership transferred to r0

            var r1 = new OleDbErrorRecordEntry(
                hrError: OleDbHResults.DB_E_ERRORSINCOMMAND,
                minor: 3129,
                clsid: OleDbDataSourceObject.OwnClsid,
                iid: OleDbIids.ICommandText,
                source: OleDbDataSourceObject.OwnProgId,
                description: "Secondary command error.");

            OleDbErrorPublisher.Publish([r0, r1]);

            // External consumer retrieves via Win32 oleaut32!GetErrorInfo(0, out nint errInfo).
            Assert.Equal(HResults.S_OK, GetErrorInfo(0, out nint errInfo));
            Assert.NotEqual(0, errInfo);
            OleDbErrorObject errObj = ComObject.Recover<OleDbErrorObject>(errInfo);
            // Published TLS error object opts out of ModuleLifetime.Objects tracking (zero leak on thread exit).
            Assert.False(errObj.TracksModuleLifetime);
            Assert.True(errObj.HasLiveHandle);
            try
            {
                // Second GetErrorInfo(0) returns S_FALSE (slot transferred and cleared), and GetThreadErrorInfo
                // also returns S_FALSE (synced with external consumption while caller still holds errInfo!).
                Assert.Equal(OleDbHResults.S_FALSE, GetErrorInfo(0, out nint second));
                Assert.Equal(0, second);
                Assert.Equal(OleDbHResults.S_FALSE, OleDbErrorPublisher.GetThreadErrorInfo(out nint syncedAfterExternal));
                Assert.Equal(0, syncedAfterExternal);

                // Inspect IErrorInfo directly on the retrieved pointer.
                Guid errGuid = Guid.Empty;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)errInfo)[3])(errInfo, &errGuid));
                Assert.Equal(OleDbIids.ICommand, errGuid);

                nint bstrSrc = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)errInfo)[4])(errInfo, &bstrSrc));
                try { Assert.Equal(OleDbDataSourceObject.OwnProgId, Marshal.PtrToStringBSTR(bstrSrc)); }
                finally { Marshal.FreeBSTR(bstrSrc); }

                nint bstrDesc = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)errInfo)[5])(errInfo, &bstrDesc));
                try { Assert.Equal("Table 'MissingTbl' not found.", Marshal.PtrToStringBSTR(bstrDesc)); }
                finally { Marshal.FreeBSTR(bstrDesc); }

                // QI for IErrorRecords and inspect both records and owned BSTR parameter.
                Guid iidErrRecs = OleDbIids.IErrorRecords;
                nint errRecs = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)errInfo)[0])(errInfo, &iidErrRecs, &errRecs));
                try
                {
                    uint count = 0;
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint*, int>)(*(nint**)errRecs)[8])(errRecs, &count));
                    Assert.Equal(2u, count);

                    OleDbErrorInfoRecord basic0 = default;
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, OleDbErrorInfoRecord*, int>)(*(nint**)errRecs)[4])(errRecs, 0, &basic0));
                    Assert.Equal(OleDbHResults.DB_E_NOTABLE, basic0.HrError);
                    Assert.Equal(3078u, basic0.Minor);

                    OleDbErrorInfoRecord basic1 = default;
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, OleDbErrorInfoRecord*, int>)(*(nint**)errRecs)[4])(errRecs, 1, &basic1));
                    Assert.Equal(OleDbHResults.DB_E_ERRORSINCOMMAND, basic1.HrError);
                    Assert.Equal(3129u, basic1.Minor);

                    OleDbDispParams dispParams = default;
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, OleDbDispParams*, int>)(*(nint**)errRecs)[7])(errRecs, 0, &dispParams));
                    try
                    {
                        Assert.Equal(1u, dispParams.ArgCount);
                        Assert.Equal((ushort)VarType.Bstr, dispParams.Args[0].Vt);
                        Assert.Equal("p0-value", Marshal.PtrToStringBSTR(dispParams.Args[0].Pointer));
                    }
                    finally
                    {
                        if (dispParams.Args is not null)
                        {
                            for (uint i = 0; i < dispParams.ArgCount; i++)
                            {
                                OleDbTaskMem.ClearVariant(&dispParams.Args[i]);
                            }
                            OleDbTaskMem.CoTaskMemFree(dispParams.Args);
                        }
                    }
                }
                finally
                {
                    ((delegate* unmanaged<nint, uint>)(*(nint**)errRecs)[2])(errRecs);
                }
            }
            finally
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)errInfo)[2])(errInfo);
            }
            Assert.False(errObj.HasLiveHandle);

            // Re-publish and then Clear(): Clear() must also clear and release the OS TLS slot.
            OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_NOTABLE, OleDbIids.ICommand, "Cleared error.");
            OleDbErrorPublisher.Clear();
            Assert.Equal(OleDbHResults.S_FALSE, GetErrorInfo(0, out nint afterClear));
            Assert.Equal(0, afterClear);
        }
        finally
        {
            if (paramBstr.Vt != 0)
            {
                OleDbTaskMem.ClearVariant(&paramBstr);
            }
            OleDbErrorPublisher.Clear();
        }
    }

    private static void AssertDaoFailure(CallResult result, int expectedNumber, string expectedSource, string expectedDescription, bool publishesErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(expectedNumber, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.Equal(expectedDescription, result.Failure.Description);
        Assert.Equal(publishesErrorInfo, result.Failure.PublishesErrorInfo);
    }

    private static void AssertNotModelledCode(CallResult result, string code)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(code + ":", result.Failure.Description);
    }

    private static OwnedVariant TakeArray(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        Assert.NotNull(result.Value);
        return result.Value!;
    }

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint reserved, out nint errorInfo);
}
