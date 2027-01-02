using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 102 Track 2 COM/DAO/ADO fast-lane parity tests grounded in sealed ACE 16 evidence records:
/// <list type="bullet">
/// <item><c>r-fix-expr-sql/eq-decimal-bigint-groups</c>: non-expression <c>GROUP BY</c> key <c>Field.Size</c> for Decimal (<c>16</c>) and BigInt (<c>8</c>).</item>
/// <item><c>r-cplx-rebuild/{read-cx-attach,read-cx-mv-text,read-cx-types}</c>: TableDef complex <c>Field.Precision</c> (<c>VT_I2 1</c>) when <c>CollatingOrder == 1</c>.</item>
/// <item><c>r-par-1/err-union-bad-late-arm</c>: pure <c>UNION ALL</c> snapshot <c>GetRows</c> stops before a failing row (<c>EOF=False</c>, <c>DBEngine.Errors=3021</c>), then reads <c>VT_NULL</c> and continues.</item>
/// <item><c>r-q-expr-sql/demand-saved-querydefs</c>: saved single-table <c>WHERE</c> failure snapshot <c>RecordCount</c> after full population / <c>MoveLast</c>.</item>
/// <item><c>r-q-cat-txn-lock/txn-support-ado-nesting</c>: <c>ADODB.Connection.Attributes</c> (<c>131072</c>/<c>262144</c>) mid-transaction mutation, retaining commit at depth 2, and nesting to depth 5.</item>
/// <item><c>r-txn-1b/{temp-querydef-execute-rollback,temp-querydef-parameter-rollback}</c>: temporary <c>QueryDef</c> <c>SQL</c>/<c>Name</c>/<c>RecordsAffected</c>/<c>Execute(128)</c> and <c>Parameter.Value</c> after depth-1 rollback.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave102ComFastParityTests : ComManagedTestBase
{
    private const string FixExprSql1Accdb = "4da03bd3e91da6cc916cb2d6d6eb9473c38d7d54b8276baa0cf941167dfe6ff7"; // r-fix-expr-sql-sql1.accdb
    private const string AttachFixture = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485";    // r-cplx-rebuild-cx-attach.accdb
    private const string Par1Error = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016";        // r-par-1-error.accdb
    private const string LockAccdb = "3151e8ba5ecdcea3d9100e9f2f047d7ed4c355d43f2c7cf34b309481ff9e7bad";        // r-q-cat-txn-lock-lock-accdb.accdb
    private const string Txn1bAccdb = "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb";       // r-txn-1b-main-accdb.accdb
    private const string RQ32Accdb = "55b55055cb8bcf929f6a3b29450ed0545dcb638b14d5b2a4134ac9f15588b0d0";        // r-q32-accdb.accdb (table T has Decimal(38) column FDec)
    private const int DbOpenForwardOnly = 8;

    private static OwnedVariant TakeArray(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        Assert.NotNull(result.Value);
        return result.Value!;
    }

    private static void AssertDaoFailure(CallResult result, int expectedNumber, string expectedSource, string? expectedDescription, bool publishesErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(expectedNumber, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
        Assert.Equal(publishesErrorInfo, result.Failure.PublishesErrorInfo);
    }

    private static void AssertNotModelledCode(CallResult result, string code)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(code + ":", result.Failure.Description);
    }

    [Fact]
    public void Target1_GroupKey_Decimal_and_BigInt_FieldSize_and_refused_neighbours()
    {
        // evidence/r-fix-expr-sql/eq-decimal-bigint-groups (c56046f9b8.a1 calls 40..68, 76..104):
        // GROUP BY over stored DECIMAL(18,4) -> Size 16 (Precision 18, Scale 4); GROUP BY over BigInt -> Size 8.
        string path = CopyFixture(FixExprSql1Accdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        SelectRecordsetObject decRs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT x, Count(*) AS n FROM ND GROUP BY x", DbOpenSnapshot)));
        DispatchObject decFields = Recover<DispatchObject>(Ok(Get(decRs, "Fields")));
        DispatchObject fX = Item(decFields, 0);
        Assert.Equal((short)20, Int16Value(Ok(Get(fX, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(fX, "Size"))));
        DispatchObject fN = Item(decFields, 1);
        Assert.Equal(4, Int32Value(Ok(Get(fN, "Size"))));
        Ok(Method(decRs, "Close"));

        SelectRecordsetObject bigRs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT v, Count(*) AS n FROM NB GROUP BY v", DbOpenSnapshot)));
        DispatchObject bigFields = Recover<DispatchObject>(Ok(Get(bigRs, "Fields")));
        DispatchObject fV = Item(bigFields, 0);
        Assert.Equal((short)16, Int16Value(Ok(Get(fV, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(fV, "Size"))));
        Ok(Method(bigRs, "Close"));

        // Calls 76..104: GROUP BY over UNION ALL of Currency + DECIMAL(18,4) -> Size 8 (Currency first) / 16 (Decimal first).
        SelectRecordsetObject uCurFirst = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT v, Count(*) AS n FROM (SELECT c AS v FROM N UNION ALL SELECT x FROM ND) GROUP BY v", DbOpenSnapshot)));
        DispatchObject fUCur = Item(Recover<DispatchObject>(Ok(Get(uCurFirst, "Fields"))), 0);
        Assert.Equal((short)5, Int16Value(Ok(Get(fUCur, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(fUCur, "Size"))));
        Ok(Method(uCurFirst, "Close"));

        SelectRecordsetObject uDecFirst = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT v, Count(*) AS n FROM (SELECT x AS v FROM ND UNION ALL SELECT c FROM N) GROUP BY v", DbOpenSnapshot)));
        DispatchObject fUDec = Item(Recover<DispatchObject>(Ok(Get(uDecFirst, "Fields"))), 0);
        Assert.Equal((short)20, Int16Value(Ok(Get(fUDec, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(fUDec, "Size"))));
        Ok(Method(uDecFirst, "Close"));

        // Refused neighbours: unrecorded Dynaset (2) and ForwardOnly (8) GroupKey over Decimal(18,4) and stored Decimal(38) GroupKey stay refused by name.
        foreach (int badCursor in new[] { DbOpenDynaset, DbOpenForwardOnly })
        {
            SelectRecordsetObject decBad = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
                "SELECT x, Count(*) AS n FROM ND GROUP BY x", badCursor)));
            DispatchObject decBadField = Item(Recover<DispatchObject>(Ok(Get(decBad, "Fields"))), 0);
            AssertNotModelledCode(Get(decBadField, "Size"), "NotModelled.FieldSize.DecimalCursorType");
            Ok(Method(decBad, "Close"));
        }

        string dec38Path = CopyFixture(RQ32Accdb, ".accdb");
        DatabaseObject dec38Db = OpenDaoPath(dec38Path, readOnly: true);
        SelectRecordsetObject dec38Grp = Recover<SelectRecordsetObject>(Ok(Method(dec38Db, "OpenRecordset",
            "SELECT FDec, Count(*) AS n FROM T WHERE ID <= 2 GROUP BY FDec", DbOpenSnapshot)));
        DispatchObject dec38Field = Item(Recover<DispatchObject>(Ok(Get(dec38Grp, "Fields"))), 0);
        AssertNotModelledCode(Get(dec38Field, "Size"), "NotModelled.FieldSize");
        Ok(Method(dec38Grp, "Close"));
    }

    [Fact]
    public void Target2_TableDef_Field_Precision_CollatingOrder_1_and_refused_neighbours()
    {
        // evidence/r-cplx-rebuild/read-cx-attach (5350cdaed9.a1 call 18[2].15[22]):
        // Complex Attachment TableDef field has CollatingOrder == 1 and Precision == VT_I2 1 (property Type == 18).
        string path = CopyFixture(AttachFixture, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        DispatchObject td = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "T");
        DispatchObject att = Item(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Att");
        Assert.Equal(1, Int32Value(Ok(Get(att, "CollatingOrder"))));
        Assert.Equal((short)1, Int16Value(Ok(Get(att, "Precision"))));

        DispatchObject precProp = Item(Recover<DispatchObject>(Ok(Get(att, "Properties"))), "Precision");
        Assert.Equal((short)18, Int16Value(Ok(Get(precProp, "Type"))));
        Assert.Equal((short)1, Int16Value(Ok(Get(precProp, "Value"))));

        // Refused neighbour: table-type Recordset Field.Precision with CollatingOrder == 1 has no record and stays refused by name.
        DispatchObject rsTbl = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenTable)));
        DispatchObject rsAtt = Item(Recover<DispatchObject>(Ok(Get(rsTbl, "Fields"))), "Att");
        CallResult rsPrec = Get(rsAtt, "Precision");
        Assert.NotNull(rsPrec.Failure);
        Assert.Equal(FailureKind.NotModelled, rsPrec.Failure!.Kind);
        Assert.StartsWith("NotModelled.FieldPrecisionCollatingOrder:", rsPrec.Failure.Description);
        Ok(Method(rsTbl, "Close"));
    }

    [Fact]
    public void Target3_UnionAll_late_arm_fetch_failure_GetRows_stops_and_continues_with_Null()
    {
        // evidence/r-par-1/err-union-bad-late-arm (f656b5c036.a1 calls 5..25, 27, 49..69, 71):
        string path = CopyFixture(Par1Error, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));

        // Calls 5..25: A UNION ALL B (late arm fails on id=60, row 108 overall):
        SelectRecordsetObject u0 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER", DbOpenSnapshot)));
        for (int i = 0; i < 3; i++)
        {
            using OwnedVariant chunk = TakeArray(Ok(Method(u0, "GetRows", 30)));
            Assert.Equal([(0, 1), (0, 30)], SafeArrays.Shape(chunk.Pointer->Pointer));
            Assert.False(BoolValue(Ok(Get(u0, "EOF"))));
        }

        // Call 12: stops at 18 rows before failing row, leaves EOF=False, records DAO 3021 in DBEngine.Errors.
        using (OwnedVariant partial = TakeArray(Ok(Method(u0, "GetRows", 30))))
        {
            Assert.Equal([(0, 1), (0, 18)], SafeArrays.Shape(partial.Pointer->Pointer));
        }
        Assert.False(BoolValue(Ok(Get(u0, "EOF"))));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Item(errs, 0);
        Assert.Equal(3021, Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal("DAO.Recordset", TextValue(Ok(Get(err0, "Source"))));
        Assert.Equal(DaoErrors.NoCurrentRecord, TextValue(Ok(Get(err0, "Description"))));

        // Call 14: next GetRows(30) reads VT_NULL for the failing row and 29 ones cleanly.
        using (OwnedVariant resumed = TakeArray(Ok(Method(u0, "GetRows", 30))))
        {
            Assert.Equal([(0, 1), (0, 30)], SafeArrays.Shape(resumed.Pointer->Pointer));
            NativeVariant* cell0 = (NativeVariant*)SafeArrays.ElementPointer(resumed.Pointer->Pointer, 0, 0);
            NativeVariant* cell1 = (NativeVariant*)SafeArrays.ElementPointer(resumed.Pointer->Pointer, 0, 1);
            NativeVariant* cell29 = (NativeVariant*)SafeArrays.ElementPointer(resumed.Pointer->Pointer, 0, 29);
            Assert.Equal(VarType.Null, (VarType)cell0->Vt);
            Assert.Equal(VarType.I4, (VarType)cell1->Vt);
            Assert.Equal(1, (int)cell1->Int64);
            Assert.Equal(VarType.I4, (VarType)cell29->Vt);
            Assert.Equal(1, (int)cell29->Int64);
        }
        Assert.False(BoolValue(Ok(Get(u0, "EOF"))));
        Ok(Method(u0, "Close"));

        // Refused neighbours: non-UNION WHERE fetch failure (3071) stays refused at GetRows as NotModelled.GetRowsFetchFailure;
        // Dynaset UNION ALL with late row failure now opens and delivers good prefix + VT_NULL per
        // evidence/r-q126-order-agg-union/union-all-row-failures-accdb (f07_a1r1_clng_d), while distinct UNION (#27) and
        // top-level single-column UNION ALL ... ORDER BY (#71, r-par-1/err-union-bad-late-arm) fail ACE 3464 at OpenRecordset.
        SelectRecordsetObject nonUnionFail = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT id FROM ER WHERE CLng(tx) > 0", DbOpenSnapshot)));
        using (OwnedVariant nu0 = TakeArray(Ok(Method(nonUnionFail, "GetRows", 30))))
        {
            Assert.Equal([(0, 1), (0, 30)], SafeArrays.Shape(nu0.Pointer->Pointer));
        }
        AssertNotModelledCode(Method(nonUnionFail, "GetRows", 30), "NotModelled.GetRowsFetchFailure");
        Ok(Method(nonUnionFail, "Close"));

        SelectRecordsetObject uDyn = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT CLng(tx) AS v FROM ER UNION ALL SELECT id AS v FROM ER WHERE id < 50", DbOpenDynaset)));
        using (OwnedVariant d0 = TakeArray(Ok(Method(uDyn, "GetRows", 30))))
        {
            Assert.Equal([(0, 1), (0, 30)], SafeArrays.Shape(d0.Pointer->Pointer));
        }
        using (OwnedVariant d1 = TakeArray(Ok(Method(uDyn, "GetRows", 30))))
        {
            Assert.Equal([(0, 1), (0, 29)], SafeArrays.Shape(d1.Pointer->Pointer));
        }
        Assert.False(BoolValue(Ok(Get(uDyn, "EOF"))));
        Ok(Method(uDyn, "Close"));
        AssertDaoFailure(Method(db, "OpenRecordset",
            "SELECT id AS v FROM ER WHERE id < 50 UNION SELECT CLng(tx) AS v FROM ER", DbOpenSnapshot),
            3464, "DAO.Database", null, publishesErrorInfo: false);
        AssertDaoFailure(Method(db, "OpenRecordset",
            "SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER ORDER BY v", DbOpenSnapshot),
            3464, "DAO.Database", null, publishesErrorInfo: false);

        // Calls 49..69: B UNION ALL A (failing arm first, bad at row 59): GetRows(30) -> 30, then 29, then Null + 29 ones.
        SelectRecordsetObject u2 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT CLng(tx) AS v FROM ER UNION ALL SELECT id AS v FROM ER WHERE id < 50", DbOpenSnapshot)));
        using (OwnedVariant first = TakeArray(Ok(Method(u2, "GetRows", 30))))
        {
            Assert.Equal([(0, 1), (0, 30)], SafeArrays.Shape(first.Pointer->Pointer));
        }
        using (OwnedVariant second = TakeArray(Ok(Method(u2, "GetRows", 30))))
        {
            Assert.Equal([(0, 1), (0, 29)], SafeArrays.Shape(second.Pointer->Pointer));
        }
        Assert.False(BoolValue(Ok(Get(u2, "EOF"))));
        using (OwnedVariant third = TakeArray(Ok(Method(u2, "GetRows", 30))))
        {
            Assert.Equal([(0, 1), (0, 30)], SafeArrays.Shape(third.Pointer->Pointer));
            NativeVariant* cell0 = (NativeVariant*)SafeArrays.ElementPointer(third.Pointer->Pointer, 0, 0);
            Assert.Equal(VarType.Null, (VarType)cell0->Vt);
        }
        Ok(Method(u2, "Close"));
        Assert.Equal(3021, Int32Value(Ok(Get(Item(errs, 0), "Number"))));
    }

    [Fact]
    public void Target4_Saved_QueryDef_Where_FetchFailure_RecordCount_after_MoveLast()
    {
        // evidence/r-q-expr-sql/demand-saved-querydefs (03c2aee28d.a1 calls 26..42):
        // after stepping through a mid-scan WHERE 1 / z > 0 failure to EOF and MoveLast, RecordCount returns 4.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Bad (id LONG CONSTRAINT PK_Bad PRIMARY KEY, z LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (1, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (2, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (3, 0)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (4, 1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Bad (id, z) VALUES (5, 1)", 128));
        QueryDefObject qWhere = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QWhere", "SELECT id FROM Bad WHERE 1 / z > 0;")));

        SelectRecordsetObject qrs3 = Recover<SelectRecordsetObject>(Ok(Method(qWhere, "OpenRecordset", DbOpenSnapshot)));
        DispatchObject fId = Item(Recover<DispatchObject>(Ok(Get(qrs3, "Fields"))), 0);

        Assert.Equal(1, Int32Value(Ok(Get(fId, "Value"))));
        Ok(Method(qrs3, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));

        // Call 35[1].3: MoveNext onto z=0 fails DAO 3071; Field.Value fails 3021; mid-failure RecordCount stays refused.
        AssertDaoFailure(Method(qrs3, "MoveNext"), 3071, "DAO.Recordset", null, publishesErrorInfo: false);
        AssertDaoFailure(Get(fId, "Value"), 3021, "DAO.Field", null, publishesErrorInfo: true);
        CallResult midCount = Get(qrs3, "RecordCount");
        Assert.NotNull(midCount.Failure);
        Assert.Equal(FailureKind.NotModelled, midCount.Failure!.Kind);
        Assert.StartsWith("NotModelled.QueryRecordCount.FetchFailure:", midCount.Failure.Description);

        // Calls 35[2].3..40: advance to EOF, MoveLast, RecordCount -> 4.
        Ok(Method(qrs3, "MoveNext"));
        Assert.Equal(4, Int32Value(Ok(Get(fId, "Value"))));
        Ok(Method(qrs3, "MoveNext"));
        Assert.Equal(5, Int32Value(Ok(Get(fId, "Value"))));
        Ok(Method(qrs3, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(qrs3, "EOF"))));
        Ok(Method(qrs3, "MoveLast"));
        Assert.Equal(4, Int32Value(Ok(Get(qrs3, "RecordCount"))));
        Ok(Method(qrs3, "Close"));
    }

    [Fact]
    public void Target5_Ado_Connection_Attributes_and_retaining_nesting()
    {
        // evidence/r-q-cat-txn-lock/txn-support-ado-nesting (fb0463730a.a1 calls 10..46):
        string path = CopyFixture(LockAccdb, ".accdb");
        nint cnPtr = 0;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &cnPtr));
        try
        {
            AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(cnPtr);
            Ok(Put(cn, "Provider", AceProvider));
            CallResult propsRes = Ok(Get(cn, "Properties"));
            nint propsPtr = propsRes.Scalar.Pointer;
            DispatchObject props = ComObject.Recover<DispatchObject>(propsPtr);
            CallResult dsRes = Ok(Get(props, "Item", "Data Source"));
            nint dsPtr = dsRes.Scalar.Pointer;
            DispatchObject ds = ComObject.Recover<DispatchObject>(dsPtr);
            Ok(Put(ds, "Value", path));
            Marshal.Release(dsPtr);
            Marshal.Release(propsPtr);
            Ok(Method(cn, "Open"));

            // Refused neighbour at depth 0: Attributes=262144 is not recorded outside a transaction.
            Assert.Equal(HResults.E_NOTIMPL, Put(cn, "Attributes", 262144).Failure!.Scode);

            Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
            Assert.Equal(2, Int32Value(Ok(Method(cn, "BeginTrans"))));
            Assert.Equal(3, Int32Value(Ok(Method(cn, "BeginTrans"))));
            Ok(Method(cn, "Execute", "UPDATE T SET V = V + 1 WHERE ID = 1"));
            Assert.Equal(0, Int32Value(Ok(Get(cn, "Attributes"))));
            Ok(Method(cn, "CommitTrans")); // depth 2
            Ok(Method(cn, "CommitTrans")); // depth 1

            // Calls 19..24: Attributes = 131072 mid-transaction, BeginTrans -> 2, CommitTrans retains depth 2, BeginTrans -> 3.
            Ok(Put(cn, "Attributes", 131072));
            Assert.Equal(131072, Int32Value(Ok(Get(cn, "Attributes"))));
            Assert.Equal(2, Int32Value(Ok(Method(cn, "BeginTrans"))));
            Ok(Method(cn, "Execute", "UPDATE T SET V = V + 131 WHERE ID = 2"));
            Ok(Method(cn, "CommitTrans"));
            Assert.Equal(3, Int32Value(Ok(Method(cn, "BeginTrans"))));
            Assert.Equal(HResults.E_NOTIMPL, Method(cn, "BeginTrans").Failure!.Scode);

            // Calls 27..32: Attributes = 262144 mid-transaction, BeginTrans -> 4, BeginTrans -> 5.
            Ok(Put(cn, "Attributes", 262144));
            Assert.Equal(262144, Int32Value(Ok(Get(cn, "Attributes"))));
            Assert.Equal(4, Int32Value(Ok(Method(cn, "BeginTrans"))));
            Ok(Method(cn, "Execute", "UPDATE T SET V = V + 262 WHERE ID = 2"));
            Assert.Equal(5, Int32Value(Ok(Method(cn, "BeginTrans"))));

            // Refused neighbours mid-transaction: Attributes=0, Attributes=393216, unsupported Attributes=1, depth 5 BeginTrans, CommitTrans/RollbackTrans with 262144.
            Assert.Equal(HResults.E_NOTIMPL, Put(cn, "Attributes", 0).Failure!.Scode);
            Assert.Equal(HResults.E_NOTIMPL, Put(cn, "Attributes", 393216).Failure!.Scode);
            Assert.Equal(HResults.E_NOTIMPL, Put(cn, "Attributes", 1).Failure!.Scode);
            Assert.Equal(HResults.E_NOTIMPL, Method(cn, "BeginTrans").Failure!.Scode);
            Assert.Equal(HResults.E_NOTIMPL, Method(cn, "CommitTrans").Failure!.Scode);
            Assert.Equal(HResults.E_NOTIMPL, Method(cn, "RollbackTrans").Failure!.Scode);

            // Call 42: Close while in a transaction fails 0x800A0CAE.
            CallResult closeInTxn = Method(cn, "Close");
            Assert.Equal(unchecked((int)0x800A0CAE), closeInTxn.Failure!.Scode);
        }
        finally
        {
            if (cnPtr != 0)
            {
                // Call 43: Releasing Connection at depth 5 triggers implicit rollback of all uncommitted levels.
                Marshal.Release(cnPtr);
            }
        }

        DatabaseObject verifyDb = OpenDaoPath(path, readOnly: true);
        SelectRecordsetObject verifyRs = Recover<SelectRecordsetObject>(Ok(Method(verifyDb, "OpenRecordset",
            "SELECT ID, V FROM T WHERE ID IN (1, 2) ORDER BY ID", DbOpenSnapshot)));
        DispatchObject vf = Item(Recover<DispatchObject>(Ok(Get(verifyRs, "Fields"))), "V");
        Assert.Equal(0, Int32Value(Ok(Get(vf, "Value"))));
        Ok(Method(verifyRs, "MoveNext"));
        Assert.Equal(0, Int32Value(Ok(Get(vf, "Value"))));
        Ok(Method(verifyRs, "Close"));
    }

    [Fact]
    public void Target6_TempQueryDef_after_depth1_rollback_SQL_Name_RecordsAffected_and_Execute()
    {
        // evidence/r-txn-1b/temp-querydef-execute-rollback (e27e989052.a1 calls 7..26) and
        // evidence/r-txn-1b/temp-querydef-parameter-rollback (10bd54f838.a1 calls 7..26):
        string path = CopyFixture(Txn1bAccdb, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);

        Ok(Method(ws, "BeginTrans"));
        QueryDefObject qt = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "UPDATE Lv SET V = 5 WHERE ID = 3")));
        Ok(Method(qt, "Execute", 128));
        Assert.Equal(1, Int32Value(Ok(Get(qt, "RecordsAffected"))));
        Ok(Method(ws, "Rollback"));

        // Calls 19..23: SQL, Name, RecordsAffected stay readable; Execute(128) resets RecordsAffected to 0 and fails 3420.
        Assert.Equal("UPDATE Lv SET V = 5 WHERE ID = 3", TextValue(Ok(Get(qt, "SQL"))));
        Assert.Equal("#Temporary QueryDef#", TextValue(Ok(Get(qt, "Name"))));
        Assert.Equal(1, Int32Value(Ok(Get(qt, "RecordsAffected"))));
        AssertDaoFailure(Method(qt, "Execute", 128), 3420, "DAO.QueryDef", DaoErrors.ObjectInvalid, publishesErrorInfo: false);
        Assert.Equal(0, Int32Value(Ok(Get(qt, "RecordsAffected"))));

        // Refused neighbours: omitted Execute(), non-UPDATE Execute(128), and unrecorded properties stay refused.
        AssertNotModelledCode(Method(qt, "Execute"), "NotModelled.Txn.TempQueryDefAfterRollback");
        AssertNotModelledCode(Get(qt, "Type"), "NotModelled.Txn.TempQueryDefAfterRollback");
        Ok(Method(qt, "Close"));

        Ok(Method(ws, "BeginTrans"));
        QueryDefObject qtSel = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT ID, V FROM Lv ORDER BY ID")));
        Ok(Method(ws, "Rollback"));
        AssertNotModelledCode(Method(qtSel, "Execute", 128), "NotModelled.Txn.TempQueryDefAfterRollback");
        Ok(Method(qtSel, "Close"));

        // Parameterized temp QueryDef after rollback: Parameter.Value readable & writable, Execute(128) fails 3420.
        Ok(Method(ws, "BeginTrans"));
        QueryDefObject qtParam = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pV Long; UPDATE Lv SET V = pV WHERE ID = 1;")));
        DispatchObject pV = Item(Recover<DispatchObject>(Ok(Get(qtParam, "Parameters"))), "pV");
        Ok(Put(pV, "Value", 7));
        Ok(Method(qtParam, "Execute", 128));
        Ok(Method(ws, "Rollback"));

        Assert.Equal(7, Int32Value(Ok(Get(pV, "Value"))));
        Ok(Put(pV, "Value", 8));
        AssertDaoFailure(Method(qtParam, "Execute", 128), 3420, "DAO.QueryDef", DaoErrors.ObjectInvalid, publishesErrorInfo: false);
        Ok(Method(qtParam, "Close"));
    }
}
