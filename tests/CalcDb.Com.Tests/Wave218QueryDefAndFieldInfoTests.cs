using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 218 Cluster 2B (<c>R-DAO-1 / R-SQL-3 / R-CURSOR-1: SQL-META, CUR-PROV, DAO-PROP</c>):
/// replays all 13 sealed ACCDB and Jet 4 MDB oracle records in
/// <c>evidence/r-q120-dao-field-info-and-querydef-fields/</c>:
/// <list type="bullet">
/// <item><c>qdf-lifecycle-{accdb,mdb}</c> (<c>5f182f1cc1.a1</c>, <c>b0f844c89c.a1</c>);</item>
/// <item><c>qdf-schema-alter-{accdb,mdb}</c> (<c>beafd3c9e3.a1</c>, <c>aa7f293b36.a1</c>);</item>
/// <item><c>qdf-transform-projections-{accdb,mdb}</c> (<c>91da957aa0.a1</c>, <c>8093fe3d1d.a1</c>);</item>
/// <item><c>field-info-base-{accdb,mdb}</c> (<c>311ade1d72.a1</c>, <c>be1ab1a1e6.a1</c>);</item>
/// <item><c>field-info-expr-agg-join-{accdb,mdb}</c> (<c>cee7928c22.a1</c>, <c>bc9a01420b.a1</c>);</item>
/// <item><c>field-properties-{accdb,mdb}</c> (<c>4d7fd54593.a1</c>, <c>8d05a2a212.a1</c>);</item>
/// <item><c>field-info-calculated-accdb</c> (<c>b915818a03.a1</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave218QueryDefAndFieldInfoTests : IDisposable
{
    private const string Dao1bRichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95";
    private const string Dao1bRichMdb = "c0c012762114c7d6a0ab6369e1ffac46cea8718f22c86152dce1f8ba3c3a7c75";
    private const string DefCursorMainAccdb = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";
    private const string DefCursorMainMdb = "af2f812ccca59485010332dfa1dea88a41aec02f070d61373c18905ec48d8c06";
    private const string Fmt1QueryDefAccdb = "6b5197f3c2967d8c4fff5da35b2cec1ed89ac9a1adff713d843c6a9b1dd19b5e";
    private const string Fmt1QueryDefMdb = "35d3988f095266d7d0563f6cc071525af43f6a41a63f3a14b4ddda3583c0edfa";
    private const string CxCalcAccdb = "da6db6ad8b79a461db18ca2d4392132713ea644815152641ef6193290c5fdfd5";

    private readonly List<string> _files = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly EngineState _engine = new(new HostBinding(0xDA0_218B, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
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
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }

    // -------------------------------------------------------------------------
    // 1. qdf-lifecycle-{accdb,mdb} (5f182f1cc1.a1, b0f844c89c.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(Fmt1QueryDefAccdb, ".accdb")]
    [InlineData(Fmt1QueryDefMdb, ".mdb")]
    public void Rq120_QdfLifecycle_SavedAndTemp_BeforeDuringAfterOpen_And_Append_MatchesSealedRecords(string fixture, string ext)
    {
        foreach (bool readOnly in new[] { true, false })
        {
            DatabaseObject db = Open(fixture, ext, readOnly);
            DispatchObject qdefs = Obj(db, "QueryDefs");

            // Saved plain QueryDef (QSelect): Fields works before, during, and after OpenRecordset(2 / 4), even on ReadOnly DB.
            foreach (int cursorType in new[] { 2, 4 })
            {
                QueryDefObject q1 = Recover<QueryDefObject>(Ok(Get(qdefs, "Item", "QSelect")));
                SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(q1, "OpenRecordset", cursorType)));
                DispatchObject fs1 = Obj(q1, "Fields");
                Assert.Equal((short)2, Int16Value(Ok(Get(fs1, "Count"))));
                DispatchObject fV = Obj(fs1, "Item", 1);
                AssertQueryField(fV, "V", type: 10, size: 20, attrs: 34, dataUpdatable: true, required: false, srcTable: "T", srcField: "V", propsCount: 24);
                Ok(Method(rs1, "Close"));
                Assert.Equal((short)2, Int16Value(Ok(Get(fs1, "Count"))));
                Assert.True(BoolValue(Ok(Get(Obj(fs1, "Item", 1), "DataUpdatable"))));
                Ok(Method(fs1, "Refresh"));
                Assert.Equal((short)2, Int16Value(Ok(Get(fs1, "Count"))));
                Ok(Method(q1, "Close"));

                // Saved parameterized QueryDef (QParam): Fields works after OpenRecordset + Close + Refresh.
                QueryDefObject qp = Recover<QueryDefObject>(Ok(Get(qdefs, "Item", "QParam")));
                DispatchObject pms = Obj(qp, "Parameters");
                Ok(Put(Obj(pms, "Item", 0), "Value", 1));
                SelectRecordsetObject rsp = Recover<SelectRecordsetObject>(Ok(Method(qp, "OpenRecordset", cursorType)));
                Ok(Method(rsp, "Close"));
                DispatchObject fsp = Obj(qp, "Fields");
                Assert.Equal((short)2, Int16Value(Ok(Get(fsp, "Count"))));
                AssertQueryField(Obj(fsp, "Item", 1), "V", type: 10, size: 20, attrs: 34, dataUpdatable: true, required: false, srcTable: "T", srcField: "V", propsCount: 24);
                Ok(Method(fsp, "Refresh"));
                Assert.Equal((short)2, Int16Value(Ok(Get(fsp, "Count"))));
                Ok(Method(qp, "Close"));

                // Temporary plain and parameterized QueryDefs.
                QueryDefObject qt = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT ID, V FROM T ORDER BY ID;")));
                SelectRecordsetObject rst = Recover<SelectRecordsetObject>(Ok(Method(qt, "OpenRecordset", cursorType)));
                DispatchObject fst = Obj(qt, "Fields");
                Assert.Equal((short)2, Int16Value(Ok(Get(fst, "Count"))));
                AssertQueryField(Obj(fst, "Item", 1), "V", type: 10, size: 20, attrs: 34, dataUpdatable: true, required: false, srcTable: "T", srcField: "V", propsCount: 24);
                Ok(Method(rst, "Close"));
                Ok(Method(fst, "Refresh"));
                Assert.Equal((short)2, Int16Value(Ok(Get(fst, "Count"))));
                Ok(Method(qt, "Close"));

                QueryDefObject qtp = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pId Long; SELECT * FROM T WHERE ID = pId;")));
                Ok(Put(Obj(Obj(qtp, "Parameters"), "Item", 0), "Value", 1));
                SelectRecordsetObject rstp = Recover<SelectRecordsetObject>(Ok(Method(qtp, "OpenRecordset", cursorType)));
                Ok(Method(rstp, "Close"));
                DispatchObject fstp = Obj(qtp, "Fields");
                Assert.Equal((short)2, Int16Value(Ok(Get(fstp, "Count"))));
                AssertQueryField(Obj(fstp, "Item", 1), "V", type: 10, size: 20, attrs: 34, dataUpdatable: true, required: false, srcTable: "T", srcField: "V", propsCount: 24);
                Ok(Method(fstp, "Refresh"));
                Assert.Equal((short)2, Int16Value(Ok(Get(fstp, "Count"))));
                Ok(Method(qtp, "Close"));
            }

            if (!readOnly)
            {
                // Lookup errors (3265) + Append argument validation (Missing -> 3001 IErrorInfo, Null -> 3421 IErrorInfo,
                // valid Field -> 3273 no IErrorInfo) + Delete -> 3273 no IErrorInfo (calls 2195-2237).
                QueryDefObject qa = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT ID, V AS Title FROM T")));
                SelectRecordsetObject rsa = Recover<SelectRecordsetObject>(Ok(Method(qa, "OpenRecordset", 4)));
                Ok(Method(rsa, "Close"));
                DispatchObject fsa = Obj(qa, "Fields");
                Assert.Equal("Title", TextValue(Ok(Get(Obj(fsa, "Item", "Title"), "Name"))));
                AssertDaoError(Get(fsa, "Item", "NoSuchField"), 3265, "DAO.Fields", publishesErrorInfo: false);
                AssertDaoError(Get(fsa, "Item", 99), 3265, "DAO.Fields", publishesErrorInfo: false);
                Assert.Equal((short)2, Int16Value(Ok(Get(fsa, "Count"))));

                DispatchObject td = Obj(Obj(db, "TableDefs"), "Item", "T");
                DispatchObject validFld = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Extra", 4)));
                AssertDaoError(Method(fsa, "Append", validFld), 3273, "DAO.Fields", publishesErrorInfo: false);
                AssertDaoError(MethodRaw(fsa, "Append", MissingArg()), 3001, "DAO.Fields", publishesErrorInfo: true);
                // Also verify real COM IDispatch::Invoke with VT_ERROR DISP_E_PARAMNOTFOUND (qdf-lifecycle-* call 2221).
                AssertAppendViaInvokeMissing(fsa);
                AssertDaoError(MethodRaw(fsa, "Append", NullArg()), 3421, "DAO.Fields", publishesErrorInfo: true);
                // Unrecorded non-Field IDispatch (QueryDef) and Nothing (null VT_DISPATCH) stay refused by name.
                AssertNotModelled(Method(fsa, "Append", qa), "NotModelled.QueryDefFieldsAppend");
                AssertNotModelled(MethodRaw(fsa, "Append", NullDispatchArg()), "NotModelled.QueryDefFieldsAppend");
                AssertDaoError(Method(fsa, "Delete", "ID"), 3273, "DAO.Fields", publishesErrorInfo: false);
                Ok(Method(qa, "Close"));

                // Standalone 1-column all-Null IIf on QueryDef.Fields is not probed in r-q120 and stays refused by name.
                QueryDefObject qSoloNull = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT IIf(True, Null, Null) AS Unrec FROM T")));
                DispatchObject fSolo = Obj(Obj(qSoloNull, "Fields"), "Item", 0);
                AssertNotModelled(Get(fSolo, "Type"), "NotModelled.ExpressionFieldType");
                Ok(Method(qSoloNull, "Close"));
            }

            Ok(Method(db, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 2. qdf-schema-alter-{accdb,mdb} (beafd3c9e3.a1, aa7f293b36.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(Fmt1QueryDefAccdb, ".accdb")]
    [InlineData(Fmt1QueryDefMdb, ".mdb")]
    public void Rq120_QdfSchemaAlter_LazyMaterialization_And_HeldFieldIdentityByName_MatchesSealedRecords(string fixture, string ext)
    {
        DatabaseObject db = Open(fixture, ext, readOnly: false);

        QueryDefObject qStar = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QStar", "SELECT * FROM T;")));
        QueryDefObject qTemp = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT * FROM T;")));

        // Materialize qStar.Fields BEFORE OpenRecordset and ALTER TABLE.
        DispatchObject fsStar = Obj(qStar, "Fields");
        Assert.Equal((short)2, Int16Value(Ok(Get(fsStar, "Count"))));
        Ok(Method(Recover<SelectRecordsetObject>(Ok(Method(qStar, "OpenRecordset", 4))), "Close"));

        // Open and close qTemp, then obtain qTemp.Fields WITHOUT reading Count/Item yet (must stay unmaterialized).
        SelectRecordsetObject rsTemp = Recover<SelectRecordsetObject>(Ok(Method(qTemp, "OpenRecordset", 4)));
        Assert.Equal((short)2, Int16Value(Ok(Get(Obj(rsTemp, "Fields"), "Count"))));
        Ok(Method(rsTemp, "Close"));
        DispatchObject fsTemp = Obj(qTemp, "Fields");

        // Hold V on qDrop before ALTER TABLE.
        QueryDefObject qDrop = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT * FROM T;")));
        DispatchObject fsDrop = Obj(qDrop, "Fields");
        QueryFieldObject heldV = Recover<QueryFieldObject>(Ok(Get(fsDrop, "Item", 1)));
        Assert.Equal("V", TextValue(Ok(Get(heldV, "Name"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(heldV, "Type"))));

        // ALTER TABLE T ADD COLUMN X LONG.
        Ok(Method(db, "Execute", "ALTER TABLE T ADD COLUMN X LONG", 128));

        // fsStar was already materialized -> stays 2; fsTemp was NOT materialized -> lazily materializes 3!
        Assert.Equal((short)2, Int16Value(Ok(Get(fsStar, "Count"))));
        Assert.Equal((short)3, Int16Value(Ok(Get(fsTemp, "Count"))));
        Assert.Equal("X", TextValue(Ok(Get(Obj(fsTemp, "Item", 2), "Name"))));

        // Live OpenRecordset on qStar sees 3; fsStar.Refresh() updates fsStar to 3.
        SelectRecordsetObject rsStar2 = Recover<SelectRecordsetObject>(Ok(Method(qStar, "OpenRecordset", 4)));
        Assert.Equal((short)3, Int16Value(Ok(Get(Obj(rsStar2, "Fields"), "Count"))));
        Ok(Method(rsStar2, "Close"));
        Ok(Method(fsStar, "Refresh"));
        Assert.Equal((short)3, Int16Value(Ok(Get(fsStar, "Count"))));

        // fsDrop.Refresh() adds X; hold X while V stays live.
        Ok(Method(fsDrop, "Refresh"));
        Assert.Equal((short)3, Int16Value(Ok(Get(fsDrop, "Count"))));
        QueryFieldObject heldX = Recover<QueryFieldObject>(Ok(Get(fsDrop, "Item", 2)));
        Assert.Equal("X", TextValue(Ok(Get(heldX, "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(heldX, "Type"))));
        Assert.Equal("V", TextValue(Ok(Get(heldV, "Name"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(heldV, "Type"))));

        // ALTER TABLE T ADD COLUMN Y TEXT(5): fsTemp stays cached at 3 and qTemp.Fields returns same COM identity; Refresh updates to 4.
        Ok(Method(db, "Execute", "ALTER TABLE T ADD COLUMN Y TEXT(5)", 128));
        Assert.Equal((short)3, Int16Value(Ok(Get(fsTemp, "Count"))));
        DispatchObject fsTempAgain = Obj(qTemp, "Fields");
        Assert.Equal(fsTemp.Identity, fsTempAgain.Identity);
        Assert.Equal((short)3, Int16Value(Ok(Get(fsTempAgain, "Count"))));
        Ok(Method(fsTemp, "Refresh"));
        Assert.Equal((short)4, Int16Value(Ok(Get(fsTemp, "Count"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(fsTempAgain, "Count"))));

        // ALTER TABLE T DROP COLUMN V + fsDrop.Refresh(): heldV -> 3420, heldX stays live with SAME COM identity at new ordinal 1!
        Ok(Method(db, "Execute", "ALTER TABLE T DROP COLUMN V", 128));
        Ok(Method(fsDrop, "Refresh"));
        Assert.Equal((short)3, Int16Value(Ok(Get(fsDrop, "Count"))));
        QueryFieldObject item1AfterDrop = Recover<QueryFieldObject>(Ok(Get(fsDrop, "Item", 1)));
        Assert.Equal(heldX.Identity, item1AfterDrop.Identity);
        Assert.Equal("X", TextValue(Ok(Get(item1AfterDrop, "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(item1AfterDrop, "Type"))));
        Assert.Equal((short)1, Int16Value(Ok(Get(heldX, "OrdinalPosition"))));

        AssertDaoError(Get(heldV, "Name"), 3420, "DAO.Field", publishesErrorInfo: false);
        AssertDaoError(Get(heldV, "Type"), 3420, "DAO.Field", publishesErrorInfo: false);
        Assert.Equal("X", TextValue(Ok(Get(heldX, "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(heldX, "Type"))));

        Ok(Method(qDrop, "Close"));
        Ok(Method(qTemp, "Close"));
        Ok(Method(qStar, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. qdf-transform-projections-{accdb,mdb} (91da957aa0.a1, 8093fe3d1d.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorMainAccdb, ".accdb")]
    [InlineData(DefCursorMainMdb, ".mdb")]
    public void Rq120_QdfTransformProjections_DynamicFixedInAndAllQueryShapes_MatchesSealedRecords(string fixture, string ext)
    {
        DatabaseObject db = Open(fixture, ext, readOnly: false);

        // (a) Unparameterized dynamic TRANSFORM: Count = 9 before, during, after, and after Refresh.
        QueryDefObject qDyn = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N PIVOT Cd")));
        DispatchObject fsDyn = Obj(qDyn, "Fields");
        Assert.Equal((short)9, Int16Value(Ok(Get(fsDyn, "Count"))));
        SelectRecordsetObject rsDyn = Recover<SelectRecordsetObject>(Ok(Method(qDyn, "OpenRecordset", 4)));
        Assert.Equal((short)9, Int16Value(Ok(Get(Obj(rsDyn, "Fields"), "Count"))));
        Assert.Equal((short)9, Int16Value(Ok(Get(fsDyn, "Count"))));
        Ok(Method(rsDyn, "Close"));
        Ok(Method(fsDyn, "Refresh"));
        Assert.Equal((short)9, Int16Value(Ok(Get(fsDyn, "Count"))));
        Ok(Method(qDyn, "Close"));

        // (b) Parameterized dynamic TRANSFORM: Count = 0 before/after param set/during/after OpenRecordset; Refresh -> 3061!
        QueryDefObject qParamDyn = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pId Long; TRANSFORM Sum(ID) SELECT N FROM T WHERE ID >= pId GROUP BY N PIVOT Cd")));
        DispatchObject fsParamDyn = Obj(qParamDyn, "Fields");
        Assert.Equal((short)0, Int16Value(Ok(Get(fsParamDyn, "Count"))));
        Ok(Put(Obj(Obj(qParamDyn, "Parameters"), "Item", 0), "Value", 1));
        Assert.Equal((short)0, Int16Value(Ok(Get(fsParamDyn, "Count"))));
        SelectRecordsetObject rsParamDyn = Recover<SelectRecordsetObject>(Ok(Method(qParamDyn, "OpenRecordset", 4)));
        Assert.Equal((short)9, Int16Value(Ok(Get(Obj(rsParamDyn, "Fields"), "Count"))));
        Assert.Equal((short)0, Int16Value(Ok(Get(fsParamDyn, "Count"))));
        Ok(Method(rsParamDyn, "Close"));
        AssertDaoError(Method(fsParamDyn, "Refresh"), 3061, "DAO.Fields", publishesErrorInfo: false);
        Assert.Equal((short)0, Int16Value(Ok(Get(fsParamDyn, "Count"))));
        Ok(Method(qParamDyn, "Close"));

        // (c) Parameterized fixed PIVOT ... IN ('c1','c2'): static Count = 3 at all times + Refresh succeeds!
        QueryDefObject qParamFix = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS pId Long; TRANSFORM Sum(ID) SELECT N FROM T WHERE ID >= pId GROUP BY N PIVOT Cd IN ('c1','c2')")));
        DispatchObject fsParamFix = Obj(qParamFix, "Fields");
        Assert.Equal((short)3, Int16Value(Ok(Get(fsParamFix, "Count"))));
        Assert.Equal("N", TextValue(Ok(Get(Obj(fsParamFix, "Item", 0), "Name"))));
        Assert.Equal("c1", TextValue(Ok(Get(Obj(fsParamFix, "Item", 1), "Name"))));
        Assert.Equal("c2", TextValue(Ok(Get(Obj(fsParamFix, "Item", 2), "Name"))));
        Ok(Put(Obj(Obj(qParamFix, "Parameters"), "Item", 0), "Value", 1));
        SelectRecordsetObject rsParamFix = Recover<SelectRecordsetObject>(Ok(Method(qParamFix, "OpenRecordset", 4)));
        Assert.Equal((short)3, Int16Value(Ok(Get(fsParamFix, "Count"))));
        Ok(Method(rsParamFix, "Close"));
        Ok(Method(fsParamFix, "Refresh"));
        Assert.Equal((short)3, Int16Value(Ok(Get(fsParamFix, "Count"))));
        Ok(Method(qParamFix, "Close"));

        // (d) Expressions projection (calls 200-223).
        QueryDefObject qExpr = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT ID AS Key1, ID + N AS SumTwo, Left(S, 3) AS LeftS, IIf(True, Null, Null) AS Unrec FROM T")));
        DispatchObject fsExpr = Obj(qExpr, "Fields");
        Assert.Equal((short)4, Int16Value(Ok(Get(fsExpr, "Count"))));
        AssertQueryField(Obj(fsExpr, "Item", 0), "Key1", type: 4, size: 4, attrs: 33, dataUpdatable: true, required: false, srcTable: "T", srcField: "ID", propsCount: 24);
        AssertQueryField(Obj(fsExpr, "Item", 1), "SumTwo", type: 4, size: 4, attrs: 1, dataUpdatable: false, required: false, srcTable: "T", srcField: "", propsCount: 24);
        AssertQueryField(Obj(fsExpr, "Item", 2), "LeftS", type: 10, size: 0, attrs: 2, dataUpdatable: false, required: false, srcTable: "T", srcField: "S", propsCount: 24);
        AssertQueryField(Obj(fsExpr, "Item", 3), "Unrec", type: 9, size: 0, attrs: 1, dataUpdatable: false, required: false, srcTable: "", srcField: "", propsCount: 24);
        Ok(Method(qExpr, "Close"));

        // (e) DISTINCT, GROUP BY, LEFT JOIN, UNION, Derived UNION (calls 225-348).
        QueryDefObject qDist = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT DISTINCT N, S FROM T")));
        DispatchObject fsDist = Obj(qDist, "Fields");
        AssertQueryField(Obj(fsDist, "Item", 0), "N", type: 4, size: 4, attrs: 1, dataUpdatable: false, required: false, srcTable: "T", srcField: "N", propsCount: 24);
        AssertQueryField(Obj(fsDist, "Item", 1), "S", type: 10, size: 20, attrs: 2, dataUpdatable: false, required: false, srcTable: "T", srcField: "S", propsCount: 24);
        Ok(Method(qDist, "Close"));

        QueryDefObject qGrp = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT N, Count(*) AS C, Sum(ID) AS Total, Min(S) AS FirstS FROM T GROUP BY N")));
        DispatchObject fsGrp = Obj(qGrp, "Fields");
        AssertQueryField(Obj(fsGrp, "Item", 0), "N", type: 4, size: 4, attrs: 1, dataUpdatable: false, required: false, srcTable: "T", srcField: "N", propsCount: 24);
        AssertQueryField(Obj(fsGrp, "Item", 1), "C", type: 4, size: 4, attrs: 1, dataUpdatable: false, required: false, srcTable: "", srcField: "", propsCount: 24);
        AssertQueryField(Obj(fsGrp, "Item", 2), "Total", type: 7, size: 8, attrs: 1, dataUpdatable: false, required: false, srcTable: "", srcField: "", propsCount: 24);
        AssertQueryField(Obj(fsGrp, "Item", 3), "FirstS", type: 10, size: 0, attrs: 2, dataUpdatable: false, required: false, srcTable: "", srcField: "", propsCount: 24);
        Ok(Method(qGrp, "Close"));

        QueryDefObject qJoin = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT PA.ID, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID")));
        DispatchObject fsJoin = Obj(qJoin, "Fields");
        AssertQueryField(Obj(fsJoin, "Item", 0), "ID", type: 4, size: 4, attrs: 33, dataUpdatable: true, required: false, srcTable: "PA", srcField: "ID", propsCount: 24);
        AssertQueryField(Obj(fsJoin, "Item", 1), "W", type: 10, size: 10, attrs: 34, dataUpdatable: true, required: false, srcTable: "CH", srcField: "W", propsCount: 24);
        Ok(Method(qJoin, "Close"));

        QueryDefObject qUni = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT S FROM T UNION SELECT V FROM PA")));
        AssertQueryField(Obj(Obj(qUni, "Fields"), "Item", 0), "S", type: 10, size: 255, attrs: 2, dataUpdatable: false, required: false, srcTable: "", srcField: "", propsCount: 24);
        Ok(Method(qUni, "Close"));

        QueryDefObject qDerUni = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT ID FROM (SELECT ID FROM T UNION ALL SELECT ID FROM PA) AS U")));
        AssertQueryField(Obj(Obj(qDerUni, "Fields"), "Item", 0), "ID", type: 4, size: 4, attrs: 1, dataUpdatable: false, required: false, srcTable: "", srcField: "", propsCount: 24);
        Ok(Method(qDerUni, "Close"));

        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. field-info-base-{accdb,mdb} (311ade1d72.a1, be1ab1a1e6.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(Dao1bRichAccdb, ".accdb")]
    [InlineData(Dao1bRichMdb, ".mdb")]
    public void Rq120_FieldInfoBase_AllTypesDerivedJoinsUnionsAndAutoNumber_MatchesSealedRecords(string fixture, string ext)
    {
        foreach (bool readOnly in new[] { false, true })
        {
            DatabaseObject db = Open(fixture, ext, readOnly);
            foreach (int cursorType in new[] { 2, 4, 8 })
            {
                bool upd = !readOnly && cursorType == 2;
                int f = upd ? 33 : 1;
                int v = upd ? 34 : 2;
                int auto = upd ? 49 : 17;

                SelectRecordsetObject rsTyped = OpenRs(db, "SELECT K, TLong, TText, TMemo, TCur, TBool, TByte, TSingle, TDate, TOle, TGuid FROM Typed", cursorType);
                DispatchObject fs = Obj(rsTyped, "Fields");
                AssertSelectField(Obj(fs, "Item", 0), "K", 4, 4, auto, upd, "Typed", "K", req: false, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 1), "TLong", 4, 4, f, upd, "Typed", "TLong", req: true, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 2), "TText", 10, 25, v, upd, "Typed", "TText", req: false, azl: true, def: "\"dflt\"");
                AssertSelectField(Obj(fs, "Item", 3), "TMemo", 12, 0, v, upd, "Typed", "TMemo", req: false, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 4), "TCur", 5, 8, f, upd, "Typed", "TCur", req: false, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 5), "TBool", 1, 1, f, upd, "Typed", "TBool", req: false, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 6), "TByte", 2, 1, f, upd, "Typed", "TByte", req: false, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 7), "TSingle", 6, 4, f, upd, "Typed", "TSingle", req: false, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 8), "TDate", 8, 8, f, upd, "Typed", "TDate", req: false, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 9), "TOle", 11, 0, v, upd, "Typed", "TOle", req: false, azl: false, def: "");
                AssertSelectField(Obj(fs, "Item", 10), "TGuid", 15, 16, v, upd, "Typed", "TGuid", req: false, azl: false, def: "");
                Ok(Method(rsTyped, "Close"));

                if (!readOnly && cursorType is 2 or 4)
                {
                    // Comma join -> DataUpdatable = False.
                    SelectRecordsetObject rsComma = OpenRs(db, "SELECT K AS AutoK, TLong AS LongAlias, [Name] AS ReqAlias FROM Typed, Parent WHERE Typed.K = Parent.ID", cursorType);
                    DispatchObject fc = Obj(rsComma, "Fields");
                    AssertSelectField(Obj(fc, "Item", 0), "AutoK", 4, 4, 17, false, "Typed", "K", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fc, "Item", 1), "LongAlias", 4, 4, 1, false, "Typed", "TLong", req: true, azl: false, def: "");
                    AssertSelectField(Obj(fc, "Item", 2), "ReqAlias", 10, 30, 2, false, "Parent", "Name", req: true, azl: false, def: "");
                    Ok(Method(rsComma, "Close"));

                    // Non-equality LEFT JOIN -> DataUpdatable = False.
                    SelectRecordsetObject rsNeLeft = OpenRs(db, "SELECT Grand.GID, Parent.[Name] FROM Grand LEFT JOIN Parent ON Grand.GID = Parent.ID + 10", cursorType);
                    DispatchObject fn = Obj(rsNeLeft, "Fields");
                    AssertSelectField(Obj(fn, "Item", 0), "GID", 4, 4, 1, false, "Grand", "GID", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fn, "Item", 1), "Name", 10, 30, 2, false, "Parent", "Name", req: true, azl: false, def: "");
                    Ok(Method(rsNeLeft, "Close"));

                    // Aggregates over Currency, Yes/No, Byte, Single.
                    SelectRecordsetObject rsAgg = OpenRs(db, "SELECT Sum(TCur) AS SumC, Avg(TCur) AS AvgC, Min(TBool) AS MinB, Min(TByte) AS MinY, Min(TSingle) AS MinS FROM Typed", cursorType);
                    DispatchObject fa = Obj(rsAgg, "Fields");
                    AssertSelectField(Obj(fa, "Item", 0), "SumC", 5, 8, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fa, "Item", 1), "AvgC", 5, 8, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fa, "Item", 2), "MinB", 3, 2, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fa, "Item", 3), "MinY", 4, 4, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fa, "Item", 4), "MinS", 6, 4, 1, false, "", "", req: false, azl: false, def: "");
                    Ok(Method(rsAgg, "Close"));

                    // IIf multi-column same-table expressions across 6 types.
                    SelectRecordsetObject rsIif = OpenRs(db, "SELECT IIf(K = 1, TBool, Null) AS B, IIf(K = 1, TByte, Null) AS Y, IIf(K = 1, TSingle, Null) AS S, IIf(K = 1, TCur, Null) AS C, IIf(K = 1, TGuid, Null) AS G, IIf(K = 1, TOle, Null) AS O FROM Typed", cursorType);
                    DispatchObject fi = Obj(rsIif, "Fields");
                    AssertSelectField(Obj(fi, "Item", 0), "B", 3, 2, 1, false, "Typed", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fi, "Item", 1), "Y", 4, 4, 1, false, "Typed", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fi, "Item", 2), "S", 7, 8, 1, false, "Typed", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fi, "Item", 3), "C", 5, 8, 1, false, "Typed", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fi, "Item", 4), "G", 15, 16, 2, false, "Typed", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fi, "Item", 5), "O", 9, 0, 2, false, "Typed", "", req: false, azl: false, def: "");
                    Ok(Method(rsIif, "Close"));

                    // 10-type UNION ALL.
                    SelectRecordsetObject rsUni = OpenRs(db, "SELECT K, TBool, TByte, TInt, TLong, TCur, TSingle, TDouble, TDate, TText FROM Typed UNION ALL SELECT K, TBool, TByte, TInt, TLong, TCur, TSingle, TDouble, TDate, TText FROM Typed", cursorType);
                    DispatchObject fu = Obj(rsUni, "Fields");
                    AssertSelectField(Obj(fu, "Item", 0), "K", 4, 4, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 1), "TBool", 1, 1, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 2), "TByte", 2, 1, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 3), "TInt", 3, 2, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 4), "TLong", 4, 4, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 5), "TCur", 5, 8, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 6), "TSingle", 6, 4, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 7), "TDouble", 7, 8, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 8), "TDate", 8, 8, 1, false, "", "", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fu, "Item", 9), "TText", 10, 255, 2, false, "", "", req: false, azl: false, def: "");
                    Ok(Method(rsUni, "Close"));

                    // Derived plain / DISTINCT / GROUP BY subqueries.
                    SelectRecordsetObject rsDerPlain = OpenRs(db, "SELECT K, TLong FROM (SELECT K, TLong FROM Typed) AS Q", cursorType);
                    DispatchObject fdp = Obj(rsDerPlain, "Fields");
                    AssertSelectField(Obj(fdp, "Item", 0), "K", 4, 4, auto, upd, "Typed", "K", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fdp, "Item", 1), "TLong", 4, 4, f, upd, "Typed", "TLong", req: true, azl: false, def: "");
                    Ok(Method(rsDerPlain, "Close"));

                    SelectRecordsetObject rsDerDist = OpenRs(db, "SELECT K, TLong FROM (SELECT DISTINCT K, TLong FROM Typed) AS Q", cursorType);
                    DispatchObject fdd = Obj(rsDerDist, "Fields");
                    AssertSelectField(Obj(fdd, "Item", 0), "K", 4, 4, 17, false, "Typed", "K", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fdd, "Item", 1), "TLong", 4, 4, 1, false, "Typed", "TLong", req: true, azl: false, def: "");
                    Ok(Method(rsDerDist, "Close"));

                    SelectRecordsetObject rsDerGrp = OpenRs(db, "SELECT K, TLong, C FROM (SELECT K, TLong, Count(*) AS C FROM Typed GROUP BY K, TLong) AS Q", cursorType);
                    DispatchObject fdg = Obj(rsDerGrp, "Fields");
                    AssertSelectField(Obj(fdg, "Item", 0), "K", 4, 4, 17, false, "Typed", "K", req: false, azl: false, def: "");
                    AssertSelectField(Obj(fdg, "Item", 1), "TLong", 4, 4, 1, false, "Typed", "TLong", req: true, azl: false, def: "");
                    AssertSelectField(Obj(fdg, "Item", 2), "C", 4, 4, 1, false, "", "", req: false, azl: false, def: "");
                    Ok(Method(rsDerGrp, "Close"));
                }
            }
            Ok(Method(db, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 5. field-info-expr-agg-join-{accdb,mdb} (cee7928c22.a1, bc9a01420b.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorMainAccdb, ".accdb")]
    [InlineData(DefCursorMainMdb, ".mdb")]
    public void Rq120_FieldInfoExprAggJoin_SingleMultiColStandaloneIIfAndBytes_MatchesSealedRecords(string fixture, string ext)
    {
        foreach (bool readOnly in new[] { false, true })
        {
            DatabaseObject db = Open(fixture, ext, readOnly);
            foreach (int cursorType in new[] { 2, 4, 8 })
            {
                bool upd = !readOnly && cursorType == 2;
                int f = upd ? 33 : 1;
                int v = upd ? 34 : 2;

                // Single-column and multi-column same-table expressions.
                SelectRecordsetObject rsExpr = OpenRs(db, "SELECT ID, ID + 1 AS NextId, ID + N AS SumTwo, Left(S, 3) AS LeftS, S & 'x' AS JoinedS, IIf(ID > 0, S, Null) AS CondS FROM T", cursorType);
                DispatchObject fe = Obj(rsExpr, "Fields");
                AssertSelectField(Obj(fe, "Item", 0), "ID", 4, 4, f, upd, "T", "ID", req: false, azl: false, def: "");
                AssertSelectField(Obj(fe, "Item", 1), "NextId", 4, 4, 1, false, "T", "ID", req: false, azl: false, def: "");
                AssertSelectField(Obj(fe, "Item", 2), "SumTwo", 4, 4, 1, false, "T", "", req: false, azl: false, def: "");
                AssertSelectField(Obj(fe, "Item", 3), "LeftS", 10, 0, 2, false, "T", "S", req: false, azl: false, def: "");
                AssertSelectField(Obj(fe, "Item", 4), "JoinedS", 10, 0, 2, false, "T", "S", req: false, azl: false, def: "");
                AssertSelectField(Obj(fe, "Item", 5), "CondS", 10, 0, 2, false, "T", "", req: false, azl: false, def: "");
                Ok(Method(rsExpr, "Close"));

                // Standalone IIf(True, Null, Null): Type = 0, Size = 0, Attributes = 1 across 2/4/8.
                SelectRecordsetObject rsSolo = OpenRs(db, "SELECT IIf(True, Null, Null) AS Unrec FROM T WHERE ID = 1", cursorType);
                AssertSelectField(Obj(Obj(rsSolo, "Fields"), "Item", 0), "Unrec", 0, 0, 1, false, "", "", req: false, azl: false, def: "");
                Ok(Method(rsSolo, "Close"));

                // LitNull (9, 0, 1), BinLit 0xFF (9, 0, 2), multi-col IIf(True, Null, Null) on Dynaset (9, 0, 1) / honest refusal on 4 & 8.
                SelectRecordsetObject rsLits = OpenRs(db, "SELECT ID, CInt(1) AS A5, Null AS LitNull, IIf(True, Null, Null) AS Unrec, 0xFF AS BinLit FROM T WHERE ID = 1", cursorType);
                DispatchObject fl = Obj(rsLits, "Fields");
                AssertSelectField(Obj(fl, "Item", 0), "ID", 4, 4, f, upd, "T", "ID", req: false, azl: false, def: "");
                AssertSelectField(Obj(fl, "Item", 1), "A5", 3, 2, 1, false, "", "", req: false, azl: false, def: "");
                AssertSelectField(Obj(fl, "Item", 2), "LitNull", 9, 0, 1, false, "", "", req: false, azl: false, def: "");
                if (cursorType == 2)
                {
                    AssertSelectField(Obj(fl, "Item", 3), "Unrec", 9, 0, 1, false, "", "", req: false, azl: false, def: "");
                }
                else
                {
                    AssertNotModelled(Get(Obj(fl, "Item", 3), "Type"), "NotModelled.ExpressionFieldType");
                }
                AssertSelectField(Obj(fl, "Item", 4), "BinLit", 9, 0, 2, false, "", "", req: false, azl: false, def: "");
                Ok(Method(rsLits, "Close"));

                // INNER JOIN & LEFT JOIN.
                SelectRecordsetObject rsJoin = OpenRs(db, "SELECT PA.ID AS PAID, CH.ID AS CHID, PA.V, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID", cursorType);
                DispatchObject fj = Obj(rsJoin, "Fields");
                AssertSelectField(Obj(fj, "Item", 0), "PAID", 4, 4, f, upd, "PA", "ID", req: false, azl: false, def: "");
                AssertSelectField(Obj(fj, "Item", 1), "CHID", 4, 4, f, upd, "CH", "ID", req: false, azl: false, def: "");
                AssertSelectField(Obj(fj, "Item", 2), "V", 10, 10, v, upd, "PA", "V", req: false, azl: false, def: "");
                AssertSelectField(Obj(fj, "Item", 3), "W", 10, 10, v, upd, "CH", "W", req: false, azl: false, def: "");
                Ok(Method(rsJoin, "Close"));
            }
            Ok(Method(db, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 6. field-properties-{accdb,mdb} (4d7fd54593.a1, 8d05a2a212.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorMainAccdb, ".accdb")]
    [InlineData(DefCursorMainMdb, ".mdb")]
    public void Rq120_FieldProperties_Full24ItemInventoryAndFastCountPrecisionScale_MatchesSealedRecords(string fixture, string ext)
    {
        foreach (bool readOnly in new[] { false, true })
        {
            DatabaseObject db = Open(fixture, ext, readOnly);
            foreach (int cursorType in new[] { 2, 4, 8 })
            {
                // Base + Aliased + Memo (Properties("AppendOnly") = False, FieldSize = 4, Precision = 1033, Scale = 0, DecimalPlaces -> 3270).
                SelectRecordsetObject rsBase = OpenRs(db, "SELECT ID, S AS Title, N, Mm FROM T", cursorType);
                DispatchObject fb = Obj(rsBase, "Fields");
                DispatchObject mmProps = Obj(Obj(fb, "Item", 3), "Properties");
                Assert.Equal((short)24, Int16Value(Ok(Get(mmProps, "Count"))));
                Assert.False(BoolValue(Ok(Get(Obj(mmProps, "Item", "AppendOnly"), "Value"))));
                Assert.Equal(4, Int32Value(Ok(Get(Obj(mmProps, "Item", "FieldSize"), "Value"))));
                Assert.Equal((short)1033, Int16Value(Ok(Get(Obj(mmProps, "Item", "Precision"), "Value"))));
                Assert.Equal((short)0, Int16Value(Ok(Get(Obj(mmProps, "Item", "Scale"), "Value"))));
                AssertDaoError(Get(mmProps, "Item", "DecimalPlaces"), 3270, "DAO.Properties", publishesErrorInfo: false);
                Ok(Method(rsBase, "Close"));

                // Expressions: 24 items, FieldSize -> 3259, Precision = 1033, Scale = 0.
                SelectRecordsetObject rsExpr = OpenRs(db, "SELECT ID + 1 AS NextId, Left(S, 3) AS LeftS, S & 'x' AS JoinedS FROM T", cursorType);
                DispatchObject fe = Obj(rsExpr, "Fields");
                for (int i = 0; i < 3; i++)
                {
                    DispatchObject ps = Obj(Obj(fe, "Item", i), "Properties");
                    Assert.Equal((short)24, Int16Value(Ok(Get(ps, "Count"))));
                    AssertDaoError(Get(Obj(ps, "Item", "FieldSize"), "Value"), 3259, "DAO.Field", publishesErrorInfo: false);
                    Assert.Equal((short)1033, Int16Value(Ok(Get(Obj(ps, "Item", "Precision"), "Value"))));
                    Assert.Equal((short)0, Int16Value(Ok(Get(Obj(ps, "Item", "Scale"), "Value"))));
                    AssertDaoError(Get(ps, "Item", "DecimalPlaces"), 3270, "DAO.Properties", publishesErrorInfo: false);
                }
                Ok(Method(rsExpr, "Close"));

                // Multi-column ungrouped aggregates: Precision & Scale fail 3021 on ALL columns (including Count(*)/Count(N)) across 2/4/8.
                SelectRecordsetObject rsAgg = OpenRs(db, "SELECT Count(*) AS CntAll, Count(N) AS CntN, Sum(N) AS SumN, Min(S) AS MinS, Max(N) AS MaxN FROM T", cursorType);
                DispatchObject fa = Obj(rsAgg, "Fields");
                for (int i = 0; i < 5; i++)
                {
                    DispatchObject ps = Obj(Obj(fa, "Item", i), "Properties");
                    Assert.Equal((short)24, Int16Value(Ok(Get(ps, "Count"))));
                    AssertDaoError(Get(Obj(ps, "Item", "FieldSize"), "Value"), 3259, "DAO.Field", publishesErrorInfo: false);
                    AssertDaoError(Get(Obj(ps, "Item", "Precision"), "Value"), 3021, "DAO.Field", publishesErrorInfo: false);
                    AssertDaoError(Get(Obj(ps, "Item", "Scale"), "Value"), 3021, "DAO.Field", publishesErrorInfo: false);
                }
                Ok(Method(rsAgg, "Close"));

                // GROUP BY, LEFT JOIN, UNION, UNION ALL: 24 items, Precision = 1033, Scale = 0.
                foreach (string sql in new[]
                {
                    "SELECT N, Count(*) AS C FROM T GROUP BY N",
                    "SELECT PA.ID, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID",
                    "SELECT S FROM T UNION SELECT V FROM PA",
                    "SELECT ID FROM T UNION ALL SELECT ID FROM PA",
                })
                {
                    SelectRecordsetObject rs = OpenRs(db, sql, cursorType);
                    DispatchObject fs = Obj(rs, "Fields");
                    short count = Int16Value(Ok(Get(fs, "Count")));
                    for (int i = 0; i < count; i++)
                    {
                        DispatchObject ps = Obj(Obj(fs, "Item", i), "Properties");
                        Assert.Equal((short)24, Int16Value(Ok(Get(ps, "Count"))));
                        AssertDaoError(Get(Obj(ps, "Item", "FieldSize"), "Value"), 3259, "DAO.Field", publishesErrorInfo: false);
                        Assert.Equal((short)1033, Int16Value(Ok(Get(Obj(ps, "Item", "Precision"), "Value"))));
                        Assert.Equal((short)0, Int16Value(Ok(Get(Obj(ps, "Item", "Scale"), "Value"))));
                    }
                    Ok(Method(rs, "Close"));
                }

                // Sole unfiltered single-table Count(*) / Count(N) -> Precision = 1033, Scale = 0 (before & after Value);
                // sole Sum(N) -> Precision = 3021, Scale = 3021 (before & after Value).
                if (!readOnly)
                {
                    foreach (string fastCountSql in new[] { "SELECT Count(*) AS X FROM T", "SELECT Count(N) AS X FROM T" })
                    {
                        SelectRecordsetObject rsCnt = OpenRs(db, fastCountSql, cursorType);
                        DispatchObject fCnt = Obj(Obj(rsCnt, "Fields"), "Item", 0);
                        DispatchObject psCnt = Obj(fCnt, "Properties");
                        Assert.Equal((short)1033, Int16Value(Ok(Get(Obj(psCnt, "Item", "Precision"), "Value"))));
                        Assert.Equal((short)0, Int16Value(Ok(Get(Obj(psCnt, "Item", "Scale"), "Value"))));
                        Assert.Equal(8, Int32Value(Ok(Get(fCnt, "Value"))));
                        Assert.Equal((short)1033, Int16Value(Ok(Get(Obj(psCnt, "Item", "Precision"), "Value"))));
                        Assert.Equal((short)0, Int16Value(Ok(Get(Obj(psCnt, "Item", "Scale"), "Value"))));
                        Ok(Method(rsCnt, "Close"));
                    }

                    SelectRecordsetObject rsSum = OpenRs(db, "SELECT Sum(N) AS X FROM T", cursorType);
                    DispatchObject fSum = Obj(Obj(rsSum, "Fields"), "Item", 0);
                    DispatchObject psSum = Obj(fSum, "Properties");
                    AssertDaoError(Get(Obj(psSum, "Item", "Precision"), "Value"), 3021, "DAO.Field", publishesErrorInfo: false);
                    AssertDaoError(Get(Obj(psSum, "Item", "Scale"), "Value"), 3021, "DAO.Field", publishesErrorInfo: false);
                    Ok(Get(fSum, "Value"));
                    AssertDaoError(Get(Obj(psSum, "Item", "Precision"), "Value"), 3021, "DAO.Field", publishesErrorInfo: false);
                    AssertDaoError(Get(Obj(psSum, "Item", "Scale"), "Value"), 3021, "DAO.Field", publishesErrorInfo: false);
                    Ok(Method(rsSum, "Close"));
                }
            }
            Ok(Method(db, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 7. field-info-calculated-accdb (b915818a03.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void Rq120_FieldInfoCalculatedAccdb_AllCalculatedColumnsAndCtextProperties_MatchesSealedRecord()
    {
        const string sql = "SELECT ID, A, S, C_long, C_double, C_div, C_text, C_bool, C_dec, C_iif FROM T ORDER BY ID";
        foreach (bool readOnly in new[] { false, true })
        {
            DatabaseObject db = Open(CxCalcAccdb, ".accdb", readOnly);
            foreach (int cursorType in new[] { 2, 4, 8 })
            {
                bool upd = !readOnly && cursorType == 2;
                int f = upd ? 33 : 1;
                int v = upd ? 34 : 2;
                int auto = upd ? 49 : 17;

                SelectRecordsetObject rs = OpenRs(db, sql, cursorType);
                DispatchObject fs = Obj(rs, "Fields");
                Assert.Equal((short)10, Int16Value(Ok(Get(fs, "Count"))));

                AssertCalcField(Obj(fs, "Item", 0), "ID", 4, 4, auto, upd, "");
                AssertCalcField(Obj(fs, "Item", 1), "A", 4, 4, f, upd, "");
                AssertCalcField(Obj(fs, "Item", 2), "S", 10, 30, v, upd, "");
                AssertCalcField(Obj(fs, "Item", 3), "C_long", 4, 4, f, upd, "[A]*2");
                AssertCalcField(Obj(fs, "Item", 4), "C_double", 7, 8, f, upd, "[B]*2");
                AssertCalcField(Obj(fs, "Item", 5), "C_div", 7, 8, f, upd, "[B]/[A]");
                AssertCalcField(Obj(fs, "Item", 6), "C_text", 10, 243, v, upd, "[S] & \"-x\"");
                AssertCalcField(Obj(fs, "Item", 7), "C_bool", 1, 1, f, upd, "[A]>1");
                AssertCalcField(Obj(fs, "Item", 8), "C_dec", 20, 16, f, upd, "[A]/7");
                AssertCalcField(Obj(fs, "Item", 9), "C_iif", 10, 243, v, upd, "IIf([A] Is Null,\"null\",\"set\")");

                if (!readOnly && cursorType == 2)
                {
                    // Base column A.Properties: 24 items, CollatingOrder = 1033, Precision = 1033, Scale = 0.
                    DispatchObject aProps = Obj(Obj(fs, "Item", 1), "Properties");
                    Assert.Equal((short)24, Int16Value(Ok(Get(aProps, "Count"))));
                    Assert.Equal(1033, Int32Value(Ok(Get(Obj(aProps, "Item", "CollatingOrder"), "Value"))));
                    Assert.Equal((short)1033, Int16Value(Ok(Get(Obj(aProps, "Item", "Precision"), "Value"))));
                    Assert.Equal((short)0, Int16Value(Ok(Get(Obj(aProps, "Item", "Scale"), "Value"))));

                    // Calculated column C_text.Properties: 25 items, CollatingOrder = 1024, Expression = "[S] & \"-x\"",
                    // Precision = 0, Scale = 0, ResultType (slot 24) Type = 2, Value = VT_UI1 10.
                    DispatchObject ctProps = Obj(Obj(fs, "Item", 6), "Properties");
                    Assert.Equal((short)25, Int16Value(Ok(Get(ctProps, "Count"))));
                    Assert.Equal("abc-x", TextValue(Ok(Get(Obj(ctProps, "Item", "Value"), "Value"))));
                    Assert.Equal(34, Int32Value(Ok(Get(Obj(ctProps, "Item", "Attributes"), "Value"))));
                    Assert.Equal(1024, Int32Value(Ok(Get(Obj(ctProps, "Item", "CollatingOrder"), "Value"))));
                    Assert.Equal("[S] & \"-x\"", TextValue(Ok(Get(Obj(ctProps, "Item", "Expression"), "Value"))));
                    Assert.Equal((short)0, Int16Value(Ok(Get(Obj(ctProps, "Item", "Precision"), "Value"))));
                    Assert.Equal((short)0, Int16Value(Ok(Get(Obj(ctProps, "Item", "Scale"), "Value"))));
                    DispatchObject rtProp = Obj(ctProps, "Item", 24);
                    Assert.Equal("ResultType", TextValue(Ok(Get(rtProp, "Name"))));
                    Assert.Equal((short)2, Int16Value(Ok(Get(rtProp, "Type"))));
                    Assert.Equal((byte)10, ByteValue(Ok(Get(rtProp, "Value"))));
                }

                Ok(Method(rs, "Close"));
            }
            Ok(Method(db, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void AssertQueryField(
        DispatchObject f, string name, short type, int size, int attrs, bool dataUpdatable,
        bool required, string srcTable, string srcField, short propsCount)
    {
        Assert.Equal(name, TextValue(Ok(Get(f, "Name"))));
        Assert.Equal(type, Int16Value(Ok(Get(f, "Type"))));
        Assert.Equal(size, Int32Value(Ok(Get(f, "Size"))));
        Assert.Equal(attrs, Int32Value(Ok(Get(f, "Attributes"))));
        Assert.Equal(dataUpdatable, BoolValue(Ok(Get(f, "DataUpdatable"))));
        Assert.Equal(required, BoolValue(Ok(Get(f, "Required"))));
        Assert.Equal(srcTable, TextValue(Ok(Get(f, "SourceTable"))));
        Assert.Equal(srcField, TextValue(Ok(Get(f, "SourceField"))));
        Assert.Equal(propsCount, Int16Value(Ok(Get(Obj(f, "Properties"), "Count"))));
    }

    private void AssertSelectField(
        DispatchObject f, string name, short type, int size, int attrs, bool dataUpdatable,
        string srcTable, string srcField, bool req, bool azl, string def)
    {
        Assert.Equal(name, TextValue(Ok(Get(f, "Name"))));
        Assert.Equal(type, Int16Value(Ok(Get(f, "Type"))));
        Assert.Equal(size, Int32Value(Ok(Get(f, "Size"))));
        Assert.Equal(attrs, Int32Value(Ok(Get(f, "Attributes"))));
        Assert.Equal(dataUpdatable, BoolValue(Ok(Get(f, "DataUpdatable"))));
        Assert.Equal(srcTable, TextValue(Ok(Get(f, "SourceTable"))));
        Assert.Equal(srcField, TextValue(Ok(Get(f, "SourceField"))));
        Assert.Equal(req, BoolValue(Ok(Get(f, "Required"))));
        Assert.Equal(azl, BoolValue(Ok(Get(f, "AllowZeroLength"))));
        Assert.Equal(def, TextValue(Ok(Get(f, "DefaultValue"))));
    }

    private void AssertCalcField(DispatchObject f, string name, short type, int size, int attrs, bool upd, string expr)
    {
        AssertSelectField(f, name, type, size, attrs, upd, "T", name, req: false, azl: false, def: "");
        Assert.Equal(expr, TextValue(Ok(Get(f, "Expression"))));
    }

    private SelectRecordsetObject OpenRs(DatabaseObject db, string sql, int type) =>
        Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, type)));

    private DatabaseObject Open(string sha256, string ext, bool readOnly)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w218-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, CalcDb.Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256));
        _files.Add(path);
        return Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(false), Arg(readOnly)])));
    }

    private DispatchObject Obj(DispatchObject target, string member, params object?[] args) =>
        Recover<DispatchObject>(Ok(Get(target, member, args)));

    private nint DispatchPointer(ComObject obj)
    {
        nint p;
        Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &p));
        return p;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Dispatch, (VarType)v.Vt);
        _held.Add(v.Pointer);
        return ComObject.Recover<T>(v.Pointer);
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = HResults.DISP_E_PARAMNOTFOUND;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject c:
                v->Vt = (ushort)VarType.Dispatch;
                nint disp = DispatchPointer(c);
                _held.Add(disp);
                v->Pointer = disp;
                break;
            default:
                throw new InvalidOperationException($"Unsupported arg {value.GetType().Name}");
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private nint MissingArg() => 0;

    private nint NullArg()
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        v->Vt = (ushort)VarType.Null;
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl m = target.Declaration.Member(name, InvokeKind.PropertyGet);
        nint[] padded = new nint[Math.Max(args.Length, m.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(m, padded);
    }

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [Arg(value)]);

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl m = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, m.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(m, padded);
    }

    private nint NullDispatchArg()
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        v->Vt = (ushort)VarType.Dispatch;
        v->Pointer = 0;
        _cells.Add((nint)v);
        return (nint)v;
    }

    private void AssertAppendViaInvokeMissing(DispatchObject fields)
    {
        nint disp = DispatchPointer(fields);
        try
        {
            MemberDecl m = fields.Declaration.Member("Append", InvokeKind.Method);
            var missing = new NativeVariant { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND };
            var dp = new DispParams { Args = (nint)(&missing), ArgCount = 1 };
            NativeVariant res = default;
            ExcepInfo ex = default;
            Guid iidNull = Guid.Empty;
            int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)disp)[6])(
                disp, m.MemberId, &iidNull, 1033, (ushort)InvokeKind.Method, &dp, &res, &ex, null);
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(unchecked((int)0x800A0000) | 3001, ex.Scode);
            Assert.Equal("DAO.Fields", Marshal.PtrToStringBSTR(ex.Source));
            if (ex.Source != 0) Marshal.FreeBSTR(ex.Source);
            if (ex.Description != 0) Marshal.FreeBSTR(ex.Description);
            if (ex.HelpFile != 0) Marshal.FreeBSTR(ex.HelpFile);
        }
        finally
        {
            Marshal.Release(disp);
        }
    }

    private static CallResult MethodRaw(DispatchObject target, string name, params nint[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.Method), args);

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Kind} {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        return result;
    }

    private static void AssertDaoError(CallResult result, int daoNumber, string source, bool publishesErrorInfo)
    {
        try
        {
            Assert.NotNull(result.Failure);
            Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
            Assert.Equal(unchecked((int)0x800A0000) | daoNumber, result.Failure.Scode);
            Assert.Equal(source, result.Failure.Source);
            Assert.Equal(publishesErrorInfo, result.Failure.PublishesErrorInfo);
        }
        finally
        {
            result.ReleaseUntaken();
            result.Value?.Dispose();
        }
    }

    private static void AssertNotModelled(CallResult result, string expectedPrefix)
    {
        try
        {
            Assert.NotNull(result.Failure);
            Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
            Assert.StartsWith(expectedPrefix, result.Failure.Description, StringComparison.Ordinal);
        }
        finally
        {
            result.ReleaseUntaken();
            result.Value?.Dispose();
        }
    }

    private static short Int16Value(CallResult r)
    {
        if (r.HasScalar)
        {
            Assert.Equal(VarType.I2, (VarType)r.Scalar.Vt);
            return (short)r.Scalar.Int64;
        }
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.I2, v.Type);
        return (short)v.Pointer->Int64;
    }

    private static int Int32Value(CallResult r)
    {
        if (r.HasScalar)
        {
            Assert.Equal(VarType.I4, (VarType)r.Scalar.Vt);
            return unchecked((int)r.Scalar.Int64);
        }
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.I4, v.Type);
        return unchecked((int)v.Pointer->Int64);
    }

    private static byte ByteValue(CallResult r)
    {
        if (r.HasScalar)
        {
            Assert.Equal(VarType.UI1, (VarType)r.Scalar.Vt);
            return (byte)r.Scalar.Int64;
        }
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.UI1, v.Type);
        return (byte)v.Pointer->Int64;
    }

    private static bool BoolValue(CallResult r)
    {
        if (r.HasScalar)
        {
            Assert.Equal(VarType.Bool, (VarType)r.Scalar.Vt);
            return r.Scalar.Int64 != 0;
        }
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.Bool, v.Type);
        return v.Pointer->Int64 != 0;
    }

    private static string TextValue(CallResult r)
    {
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        r.ReleaseUntaken();
        return text;
    }
}
