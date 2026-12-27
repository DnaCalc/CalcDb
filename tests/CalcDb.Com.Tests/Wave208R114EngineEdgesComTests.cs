using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 208 Track 2 managed COM tests replaying all 4 sealed <c>evidence/r-q114-engine-edges/</c> ACE 16 records:
/// <list type="bullet">
/// <item><c>expr-nesting-and-getstring-accdb</c> (<c>97bcd163cb.a1</c>): DAO <c>IIf</c>/<c>Switch</c>/<c>Choose</c> nesting, arity, and eager error-phase parity + ADO <c>Recordset.GetString</c> default delimiters and EOF/empty <c>0x800A0BCD</c>.</item>
/// <item><c>dao-getrows-unshrunk-and-lockedits-accdb</c> (<c>f7d888ee03.a1</c>): DAO <c>GetRows</c> bounds across 1, 2, 3, 5 columns + mutating <c>LockEdits</c> during active <c>Edit</c> and <c>AddNew</c> on Dynaset and Table-type recordsets.</item>
/// <item><c>insert-select-explicit-autonumber-accdb</c> (<c>5a57fa00d9.a1</c>): DAO <c>BeginTrans</c>/<c>CommitTrans</c>/<c>Rollback</c> multi-row explicit AutoNumber <c>INSERT ... SELECT</c>.</item>
/// <item><c>compact-multipage-tdef-and-calcmemo-accdb</c> (<c>3786ef449a.a1</c>): DAO <c>CompactDatabase</c> (omitted Options) with <c>CalcMemoT</c> and <c>DropPropT</c> (FK + column <c>Description</c> + dropped column).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave208R114EngineEdgesComTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;

    [Fact]
    public void Expr_nesting_arity_eagerness_and_Ado_GetString_match_97bcd163cb()
    {
        string path = TempPath("expr-getstr.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A LONG, B TEXT(20))", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 10, 'alpha')", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 20, NULL)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (3, 30, 'gamma')", DbFailOnError));

        // 1. IIf depths 7, 13, 14 succeed; 15 & 16 fail DAO 3075 at OpenRecordset.
        Assert.Equal(7, EvalSingleInt(db, "SELECT IIf(ID=99,1,IIf(ID=98,2,IIf(ID=97,3,IIf(ID=96,4,IIf(ID=95,5,IIf(ID=94,6,IIf(ID=1,7,0))))))) FROM T WHERE ID=1"));
        Assert.Equal(13, EvalSingleInt(db, "SELECT IIf(ID=99,1,IIf(ID=98,2,IIf(ID=97,3,IIf(ID=96,4,IIf(ID=95,5,IIf(ID=94,6,IIf(ID=93,7,IIf(ID=92,8,IIf(ID=91,9,IIf(ID=90,10,IIf(ID=89,11,IIf(ID=88,12,IIf(ID=1,13,0))))))))))))) FROM T WHERE ID=1"));
        Assert.Equal(14, EvalSingleInt(db, "SELECT IIf(ID=99,1,IIf(ID=98,2,IIf(ID=97,3,IIf(ID=96,4,IIf(ID=95,5,IIf(ID=94,6,IIf(ID=93,7,IIf(ID=92,8,IIf(ID=91,9,IIf(ID=90,10,IIf(ID=89,11,IIf(ID=88,12,IIf(ID=87,13,IIf(ID=1,14,0)))))))))))))) FROM T WHERE ID=1"));

        AssertDaoFailure(Method(db, "OpenRecordset",
            "SELECT IIf(ID=99,1,IIf(ID=98,2,IIf(ID=97,3,IIf(ID=96,4,IIf(ID=95,5,IIf(ID=94,6,IIf(ID=93,7,IIf(ID=92,8,IIf(ID=91,9,IIf(ID=90,10,IIf(ID=89,11,IIf(ID=88,12,IIf(ID=87,13,IIf(ID=86,14,IIf(ID=1,15,0))))))))))))))) FROM T WHERE ID=1",
            DbOpenSnapshot), 3075);

        AssertDaoFailure(Method(db, "OpenRecordset",
            "SELECT IIf(ID=99,1,IIf(ID=98,2,IIf(ID=97,3,IIf(ID=96,4,IIf(ID=95,5,IIf(ID=94,6,IIf(ID=93,7,IIf(ID=92,8,IIf(ID=91,9,IIf(ID=90,10,IIf(ID=89,11,IIf(ID=88,12,IIf(ID=87,13,IIf(ID=86,14,IIf(ID=85,15,IIf(ID=1,16,0)))))))))))))))) FROM T WHERE ID=1",
            DbOpenSnapshot), 3075);

        // 2. Choose(Null, 'a', 'b') constant folds at OpenRecordset -> DAO 3464 (97bcd163cb.a1 call 46).
        AssertDaoFailure(Method(db, "OpenRecordset",
            "SELECT Switch(ID=1,10,ID=2,20), Switch(ID=99,1,ID=98,2), Choose(0,'a','b'), Choose(1,'a','b'), Choose(2,'a','b'), Choose(3,'a','b'), Choose(Null,'a','b') FROM T WHERE ID=1",
            DbOpenSnapshot), 3464);

        // 3. Switch(ID=1,10,ID=2,1/0): OpenRecordset SUCCEEDS; Field.Value FAILS 11 (0x800A000B Division by zero) (calls 52..55).
        DispatchObject rswDiv0 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT Switch(ID=1,10,ID=2,1/0) FROM T WHERE ID=1", DbOpenSnapshot)));
        DispatchObject fDiv0 = Item(Recover<DispatchObject>(Ok(Get(rswDiv0, "Fields"))), 0);
        CallResult valDiv0 = Get(fDiv0, "Value");
        AssertDaoFailure(valDiv0, 11);
        Ok(Method(rswDiv0, "Close"));

        // 4. Choose(1,10,1/0): constant-folded at OpenRecordset -> FAILS 11 (0x800A000B) on OpenRecordset itself (call 60).
        AssertDaoFailure(Method(db, "OpenRecordset", "SELECT Choose(1,10,1/0) FROM T WHERE ID=1", DbOpenSnapshot), 11);

        // 5. Choose(28, 1..28) succeeds (28); Choose(15, 1..29) fails 3075 (calls 74, 106).
        Assert.Equal(28, EvalSingleInt(db, "SELECT Choose(28,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28) FROM T WHERE ID=1"));
        AssertDaoFailure(Method(db, "OpenRecordset",
            "SELECT Choose(15,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29) FROM T WHERE ID=1",
            DbOpenSnapshot), 3075);

        // 6. Switch odd arity -> 3075; 14 pairs -> 14; 15 pairs -> 3075 (calls 82, 90, 98).
        AssertDaoFailure(Method(db, "OpenRecordset", "SELECT Switch(ID=1,1,ID=2) FROM T WHERE ID=1", DbOpenSnapshot), 3075);
        Assert.Equal(14, EvalSingleInt(db,
            "SELECT Switch(ID=91,1,ID=92,2,ID=93,3,ID=94,4,ID=95,5,ID=96,6,ID=97,7,ID=98,8,ID=99,9,ID=100,10,ID=101,11,ID=102,12,ID=103,13,ID=1,14) FROM T WHERE ID=1"));
        AssertDaoFailure(Method(db, "OpenRecordset",
            "SELECT Switch(ID=91,1,ID=92,2,ID=93,3,ID=94,4,ID=95,5,ID=96,6,ID=97,7,ID=98,8,ID=99,9,ID=100,10,ID=101,11,ID=102,12,ID=103,13,ID=104,14,ID=1,15) FROM T WHERE ID=1",
            DbOpenSnapshot), 3075);

        Ok(Method(db, "Close"));

        // 7. ADODB.Recordset.GetString (97bcd163cb.a1 calls 123..138).
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject ars = CreateAdoRecordset();
        Ok(Method(ars, "Open", "SELECT ID, A, B FROM T ORDER BY ID", cn, 3, 1));
        Assert.Equal("1\t10\talpha\r2\t20\t\r3\t30\tgamma\r", TextValue(Ok(Method(ars, "GetString", 2, -1, "", "", ""))));
        Assert.True(BoolValue(Ok(Get(ars, "EOF"))));
        Ok(Method(ars, "MoveFirst"));
        Assert.Equal("1|10|alpha;2|20|<NULL>;", TextValue(Ok(Method(ars, "GetString", 2, 2, "|", ";", "<NULL>"))));
        Assert.False(BoolValue(Ok(Get(ars, "EOF"))));
        Assert.Equal("3|30|gamma;", TextValue(Ok(Method(ars, "GetString", 2, -1, "|", ";", "<NULL>"))));
        Assert.True(BoolValue(Ok(Get(ars, "EOF"))));

        // GetString at EOF -> 0x800A0BCD (NoCurrentRecord).
        CallResult eofGs = Method(ars, "GetString", 2, -1, "", "", "");
        Assert.NotNull(eofGs.Failure);
        Assert.Equal(unchecked((int)0x800A0BCD), eofGs.Failure!.Scode);

        // Negative boundary (Gate 4): BOF without EOF (MoveFirst -> MovePrevious) stays NotImplemented.
        Ok(Method(ars, "MoveFirst"));
        Ok(Method(ars, "MovePrevious"));
        Assert.True(BoolValue(Ok(Get(ars, "BOF"))));
        Assert.False(BoolValue(Ok(Get(ars, "EOF"))));
        CallResult bofOnlyGs = Method(ars, "GetString", 2, -1, "", "", "");
        Assert.NotNull(bofOnlyGs.Failure);
        Assert.Equal(FailureKind.NotImplemented, bofOnlyGs.Failure!.Kind);
        Ok(Method(ars, "Close"));

        // GetString on empty recordset -> 0x800A0BCD.
        AdoRecordsetObject arse = CreateAdoRecordset();
        Ok(Method(arse, "Open", "SELECT ID, A, B FROM T WHERE 1=0", cn, 3, 1));
        CallResult emptyGs = Method(arse, "GetString", 2, -1, "", "", "");
        Assert.NotNull(emptyGs.Failure);
        Assert.Equal(unchecked((int)0x800A0BCD), emptyGs.Failure!.Scode);
        Ok(Method(arse, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void Dao_GetRows_bounds_and_LockEdits_during_Edit_and_AddNew_match_f7d888ee03()
    {
        string path = TempPath("getrows-lockedits.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T5 (A LONG CONSTRAINT PK_T5 PRIMARY KEY, B TEXT(10), C LONG, D TEXT(10), E LONG)", DbFailOnError));
        for (int i = 1; i <= 5; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO T5 VALUES ({i}, 'b{i}', {i * 10}, 'd{i}', {i * 100})", DbFailOnError));
        }

        // 1-col GetRows: (2) -> [1,2], (10) -> [1,3], EOF=True, (2) at EOF -> 3021.
        DispatchObject r1 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT A FROM T5 ORDER BY A", DbOpenSnapshot)));
        AssertSafeArrayShape(Ok(Method(r1, "GetRows", 2)), 1, 2);
        Assert.False(BoolValue(Ok(Get(r1, "EOF"))));
        AssertSafeArrayShape(Ok(Method(r1, "GetRows", 10)), 1, 3);
        Assert.True(BoolValue(Ok(Get(r1, "EOF"))));
        AssertDaoFailure(Method(r1, "GetRows", 2), 3021);
        Ok(Method(r1, "Close"));

        // 2-col GetRows: missing -> [2,1], (0) -> 3001, (3) -> [2,3], (5) -> [2,1].
        DispatchObject r2 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT A, B FROM T5 ORDER BY A", DbOpenSnapshot)));
        AssertSafeArrayShape(Ok(Method(r2, "GetRows", Missing())), 2, 1);
        AssertDaoFailure(Method(r2, "GetRows", 0), 3001);
        AssertSafeArrayShape(Ok(Method(r2, "GetRows", 3)), 2, 3);
        AssertSafeArrayShape(Ok(Method(r2, "GetRows", 5)), 2, 1);
        Ok(Method(r2, "Close"));

        // 3-col GetRows: (2) -> [3,2], (4) -> [3,3], (-1) at EOF -> 3001 (arg validation precedes EOF check!).
        DispatchObject r3 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT A, B, C FROM T5 ORDER BY A", DbOpenSnapshot)));
        AssertSafeArrayShape(Ok(Method(r3, "GetRows", 2)), 3, 2);
        AssertSafeArrayShape(Ok(Method(r3, "GetRows", 4)), 3, 3);
        AssertDaoFailure(Method(r3, "GetRows", -1), 3001);
        Ok(Method(r3, "Close"));

        // 5-col GetRows: (3) -> [5,3], (8) -> [5,2].
        DispatchObject r5 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT A, B, C, D, E FROM T5 ORDER BY A", DbOpenSnapshot)));
        AssertSafeArrayShape(Ok(Method(r5, "GetRows", 3)), 5, 3);
        AssertSafeArrayShape(Ok(Method(r5, "GetRows", 8)), 5, 2);
        Ok(Method(r5, "Close"));

        // Dynaset (type 2): LockEdits put during Edit and AddNew succeeds preserving EditMode, and AddNew + Update succeeds!
        DispatchObject rd = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT A, B, C, D, E FROM T5 ORDER BY A", DbOpenDynaset)));
        Assert.True(BoolValue(Ok(Get(rd, "LockEdits"))));
        Ok(Method(rd, "Edit"));
        Ok(Put(rd, "LockEdits", false));
        Assert.Equal((short)1, Int16Value(Ok(Get(rd, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(rd, "LockEdits"))));
        // Negative boundary: Update after changing LockEdits during Edit stays refused by name.
        CallResult updAfterEditFlip = Method(rd, "Update");
        Assert.NotNull(updAfterEditFlip.Failure);
        Assert.Equal(FailureKind.NotModelled, updAfterEditFlip.Failure!.Kind);
        Assert.Contains("NotModelled.Edit.UpdateAfterLockEditsChange", updAfterEditFlip.Failure.Description);
        Ok(Method(rd, "CancelUpdate"));

        Ok(Put(rd, "LockEdits", false));
        Ok(Method(rd, "Edit"));
        Ok(Put(rd, "LockEdits", true));
        Assert.Equal((short)1, Int16Value(Ok(Get(rd, "EditMode"))));
        Assert.True(BoolValue(Ok(Get(rd, "LockEdits"))));
        // Gate 4 regression check: MoveNext discards pending Edit and resets _lockEditsChangedDuringEdit so a
        // subsequent unrelated Edit -> Update succeeds cleanly.
        Ok(Method(rd, "MoveNext"));
        Ok(Method(rd, "Edit"));
        DispatchObject rdfMove = Recover<DispatchObject>(Ok(Get(rd, "Fields")));
        Ok(Put(Item(rdfMove, "C"), "Value", 22));
        Ok(Method(rd, "Update"));

        Ok(Method(rd, "AddNew"));
        Ok(Put(rd, "LockEdits", false));
        Assert.Equal((short)2, Int16Value(Ok(Get(rd, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(rd, "LockEdits"))));
        DispatchObject rdf = Recover<DispatchObject>(Ok(Get(rd, "Fields")));
        Ok(Put(Item(rdf, "A"), "Value", 6));
        Ok(Method(rd, "Update"));
        Ok(Method(rd, "Close"));

        // Table-type (type 1): LockEdits put during Edit and AddNew succeeds preserving EditMode!
        DispatchObject rt = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T5", DbOpenTable)));
        Ok(Method(rt, "Edit"));
        Ok(Put(rt, "LockEdits", false));
        Assert.Equal((short)1, Int16Value(Ok(Get(rt, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(rt, "LockEdits"))));
        Ok(Method(rt, "CancelUpdate"));

        Ok(Method(rt, "AddNew"));
        Ok(Put(rt, "LockEdits", true));
        Assert.Equal((short)2, Int16Value(Ok(Get(rt, "EditMode"))));
        Assert.True(BoolValue(Ok(Get(rt, "LockEdits"))));
        Ok(Method(rt, "CancelUpdate"));
        Ok(Method(rt, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Dao_CompactDatabase_calcmemo_and_dropprop_fk_lvprop_match_3786ef449a()
    {
        DBEngineObject eng = CreateDaoEngine();
        string src = TempPath("compact-edges-src.accdb");
        string dst = TempPath("compact-edges-dst.accdb");
        DatabaseObject db = CreateDaoDatabase(src, DbVersion120, DbLangGeneral, eng);

        // CalcMemoT with Calculated Memo (Type=12)
        DispatchObject tcm = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "CalcMemoT")));
        DispatchObject fcm = Recover<DispatchObject>(Ok(Get(tcm, "Fields")));
        Ok(Method(fcm, "Append", Recover<DispatchObject>(Ok(Method(tcm, "CreateField", "ID", 4)))));
        Ok(Method(fcm, "Append", Recover<DispatchObject>(Ok(Method(tcm, "CreateField", "A", 10, 50)))));
        DispatchObject fcCm = Recover<DispatchObject>(Ok(Method(tcm, "CreateField", "CM", 12)));
        Ok(Put(fcCm, "Expression", "[A] & \"-\" & [A]"));
        Ok(Method(fcm, "Append", fcCm));
        Ok(Method(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "Append", tcm));

        Ok(Method(db, "Execute", "INSERT INTO CalcMemoT (ID, A) VALUES (1, 'hello')", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO CalcMemoT (ID, A) VALUES (2, 'world')", DbFailOnError));

        // ParentT + DropPropT (FK + KeepCol Description + DROP COLUMN DropMe)
        Ok(Method(db, "Execute", "CREATE TABLE ParentT (PID LONG CONSTRAINT PK_ParentT PRIMARY KEY)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO ParentT VALUES (10)", DbFailOnError));
        Ok(Method(db, "Execute", "CREATE TABLE DropPropT (ID LONG CONSTRAINT PK_DropPropT PRIMARY KEY, KeepCol TEXT(30), DropMe LONG, FkRef LONG CONSTRAINT FK_DropProp REFERENCES ParentT(PID))", DbFailOnError));

        DispatchObject tdfs2 = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs2, "Refresh"));
        DispatchObject tdp = Item(tdfs2, "DropPropT");
        DispatchObject fkc = Item(Recover<DispatchObject>(Ok(Get(tdp, "Fields"))), "KeepCol");
        DispatchObject prdesc = Recover<DispatchObject>(Ok(Method(fkc, "CreateProperty", "Description", 10, "kept column note")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(fkc, "Properties"))), "Append", prdesc));

        Ok(Method(db, "Execute", "INSERT INTO DropPropT VALUES (1, 'kept', 777, 10)", DbFailOnError));
        Ok(Method(db, "Execute", "ALTER TABLE DropPropT DROP COLUMN DropMe", DbFailOnError));
        Ok(Method(db, "Close"));

        // CompactDatabase with 2 args (omitted DstLocale and Options=0) matching 3786ef449a.a1 call 50.
        Ok(Method(eng, "CompactDatabase", src, dst));

        byte[] dstBytes = File.ReadAllBytes(dst);
        Assert.Equal(0x03, dstBytes[0x14]);
        Assert.Equal(0x00, dstBytes[0x15]);
        InspectionReport report = Inspector.Inspect(dstBytes, FormatDescriptor.Jet4Family);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);

        // Reopen compacted DB read-only and verify rows + Description property.
        DatabaseObject dr = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", dst, false, true)));
        DispatchObject rcm = Recover<DispatchObject>(Ok(Method(dr, "OpenRecordset", "SELECT ID, A, CM FROM CalcMemoT ORDER BY ID", DbOpenSnapshot)));
        DispatchObject flCm = Recover<DispatchObject>(Ok(Get(rcm, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flCm, 0), "Value"))));
        Assert.Equal("hello", TextValue(Ok(Get(Item(flCm, 1), "Value"))));
        Assert.Equal("hello-hello", TextValue(Ok(Get(Item(flCm, 2), "Value"))));
        Ok(Method(rcm, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(Item(flCm, 0), "Value"))));
        Assert.Equal("world", TextValue(Ok(Get(Item(flCm, 1), "Value"))));
        Assert.Equal("world-world", TextValue(Ok(Get(Item(flCm, 2), "Value"))));
        Ok(Method(rcm, "Close"));

        DispatchObject rdp = Recover<DispatchObject>(Ok(Method(dr, "OpenRecordset", "SELECT ID, KeepCol, FkRef FROM DropPropT ORDER BY ID", DbOpenSnapshot)));
        DispatchObject flDp = Recover<DispatchObject>(Ok(Get(rdp, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flDp, 0), "Value"))));
        Assert.Equal("kept", TextValue(Ok(Get(Item(flDp, 1), "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(Item(flDp, 2), "Value"))));
        Ok(Method(rdp, "Close"));
        Ok(Method(dr, "Close"));
    }

    private int EvalSingleInt(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        int val = Int32Value(Ok(Get(Item(fl, 0), "Value")));
        Ok(Method(rs, "Close"));
        return val;
    }

    private static void AssertDaoFailure(CallResult res, int expectedNumber)
    {
        Assert.NotNull(res.Failure);
        Assert.Equal(FailureKind.Dao, res.Failure!.Kind);
        Assert.Equal(expectedNumber, res.Failure.Number);
    }

    private static void AssertSafeArrayShape(CallResult res, int expectedCols, int expectedRows)
    {
        Assert.NotNull(res.Value);
        using OwnedVariant owned = res.Value!;
        NativeVariant* v = owned.Pointer;
        Assert.Equal((ushort)(VarType.Array | VarType.Variant), v->Vt);
        nint psa = v->Pointer;
        Assert.NotEqual(0, psa);
        Assert.Equal(0, SafeArrayGetLBound(psa, 1, out int lb1));
        Assert.Equal(0, SafeArrayGetUBound(psa, 1, out int ub1));
        Assert.Equal(0, SafeArrayGetLBound(psa, 2, out int lb2));
        Assert.Equal(0, SafeArrayGetUBound(psa, 2, out int ub2));
        Assert.Equal(expectedCols, ub1 - lb1 + 1);
        Assert.Equal(expectedRows, ub2 - lb2 + 1);
    }

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetLBound(nint psa, uint nDim, out int plLbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetUBound(nint psa, uint nDim, out int plUbound);
}
