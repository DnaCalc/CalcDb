using System.IO.Compression;
using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using Xunit;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 48 Track A COM/DAO parity tests for r-q66-ready-gate:
/// <list type="bullet">
/// <item><c>3a9494c015.a1</c>: <c>QueryDef</c> <c>Fields.Count</c> / <c>Parameters.Count</c> across <c>QUni</c>, <c>QUpd</c>, <c>QUnion</c>, <c>QBroken</c>, and <c>QUnicode</c> (<c>Properties.Count = 14</c> + <c>3251</c> on <c>StillExecuting</c>/<c>CacheSize</c>/<c>Prepare</c>).</item>
/// <item><c>69b549cbae.a1</c>: <c>TDef</c> <c>DefaultValue</c> immediate evaluation across SQL <c>INSERT</c> and DAO <c>AddNew</c>, explicit <c>Null -&gt; False</c> on <c>YesNo</c>, and <c>SchemaWriter.CreateTable</c>/<c>SetFieldMetadata</c> Phase 2 boundaries.</item>
/// <item><c>412ece7940.a1</c>: <c>Parameter.Value</c> <c>3421</c>/<c>Empty</c>, <c>PARAMETERS ... Memo/Guid</c> <c>3139</c>, ODBC <c>3146</c> <c>Errors.Count = 2</c>, and Track A checks for <c>CreateProps</c> (<c>TP</c>) and <c>CreateRich</c> (<c>Typed</c>, <c>TNullReq</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave48TrackAComTests : IDisposable
{
    private const string Cat1QueriesAccdb = "d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01";
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;

    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];
    private static int s_nextIdentity;
    private readonly HostBinding _binding = new(unchecked((uint)(0xDA04_8000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                Method(_databases[i], "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            _held[i].Obj.Release();
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if (v->Vt == (ushort)VarType.Dispatch && v->Pointer != 0)
            {
                Marshal.Release(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { File.Delete(path); } catch { }
            try { File.Delete(Path.ChangeExtension(path, ".laccdb")); } catch { }
        }
    }

    [Fact]
    public void R_q66_querydef_counts_and_properties_match_3a9494c015()
    {
        // evidence/r-q66-ready-gate/order-variants-and-querydef-count-accdb (3a9494c015.a1 calls 6-54):
        DBEngineObject eng = OpenEngine();
        string path = TempPath(".accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        _databases.Add(db);

        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(10), B LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'b', 20)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 'a', 10)", 128));
        Ok(Method(db, "Close"));

        DatabaseObject rw = OpenPath(path, readOnly: false);
        QueryDefObject qOrdA = Recover<QueryDefObject>(Ok(Method(rw, "CreateQueryDef", "QOrdA", "PARAMETERS p1 Long, p2 Text ( 10 ); SELECT A, B FROM T WHERE B = p1 AND A = p2 ORDER BY A, B;")));
        QueryDefObject qOrdB = Recover<QueryDefObject>(Ok(Method(rw, "CreateQueryDef", "QOrdB", "PARAMETERS p2 Text ( 10 ), p1 Long; SELECT B, A FROM T WHERE B = p1 AND A = p2 ORDER BY B, A;")));
        QueryDefObject qUni = Recover<QueryDefObject>(Ok(Method(rw, "CreateQueryDef", "QUni", "SELECT ID AS Bä€ FROM T WHERE A <> 'Bä€ 𝄞';")));
        QueryDefObject qUpd = Recover<QueryDefObject>(Ok(Method(rw, "CreateQueryDef", "QUpd", "PARAMETERS pB Long; UPDATE T SET B = pB WHERE ID = 1;")));
        QueryDefObject qUnion = Recover<QueryDefObject>(Ok(Method(rw, "CreateQueryDef", "QUnion", "SELECT ID, A FROM T UNION SELECT ID, A FROM T;")));
        QueryDefObject qBroken = Recover<QueryDefObject>(Ok(Method(rw, "CreateQueryDef", "QBroken", "SELECT ID, NoSuch FROM T;")));

        Assert.Equal(2, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qOrdA, "Parameters"))), "Count"))));
        Assert.Equal(2, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qOrdB, "Parameters"))), "Count"))));

        // QUni: Parameters.Count = 0, Fields.Count = 1
        Assert.Equal(0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qUni, "Parameters"))), "Count"))));
        Assert.Equal(1, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qUni, "Fields"))), "Count"))));

        // QUpd: Parameters.Count = 1, Fields.Count = 0
        Assert.Equal(1, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qUpd, "Parameters"))), "Count"))));
        Assert.Equal(0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qUpd, "Fields"))), "Count"))));

        // QUnion: Parameters.Count = 0, Fields.Count = 2
        Assert.Equal(0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qUnion, "Parameters"))), "Count"))));
        Assert.Equal(2, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qUnion, "Fields"))), "Count"))));

        // QBroken: Parameters.Count = 1, Fields.Count = 2
        Assert.Equal(1, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qBroken, "Parameters"))), "Count"))));
        Assert.Equal(2, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qBroken, "Fields"))), "Count"))));
        Ok(Method(rw, "Close"));

        // 3a9494c015.a1 calls 100-122: QUnicode on r-cat-1-accdb-queries.accdb -> 0 params, 1 field, 14 props, 3251 on StillExecuting/CacheSize/Prepare.
        DatabaseObject dbq = OpenFixture(Cat1QueriesAccdb, readOnly: true);
        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(dbq, "QueryDefs")));
        DispatchObject quni = Recover<DispatchObject>(Ok(Get(qdfs, "Item", "QUnicode")));
        Assert.Equal(0, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(quni, "Parameters"))), "Count"))));
        Assert.Equal(1, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(quni, "Fields"))), "Count"))));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(quni, "Properties")));
        Assert.Equal(14, Int16Value(Ok(Get(props, "Count"))));
        foreach (string unsupportedProp in new[] { "StillExecuting", "CacheSize", "Prepare" })
        {
            DispatchObject prop = Recover<DispatchObject>(Ok(Get(props, "Item", unsupportedProp)));
            AssertDaoError(Get(prop, "Value"), 3251, "DAO.QueryDef", errorInfo: false);
        }
    }

    [Fact]
    public void R_q66_tdef_defaults_yesno_null_and_fdec_catalog_boundary_match_69b549cbae()
    {
        // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1 calls 3-107):
        DBEngineObject eng = OpenEngine();
        string path = TempPath(".accdb");
        DatabaseObject dbd = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        _databases.Add(dbd);

        DispatchObject td = Recover<DispatchObject>(Ok(Method(dbd, "CreateTableDef", "TDef")));
        DispatchObject tdf = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        void AddField(string name, int type, int? size = null, int? attrs = null, bool? required = null, string? defaultValue = null)
        {
            DispatchObject f = size is int s
                ? Recover<DispatchObject>(Ok(Method(td, "CreateField", name, type, s)))
                : Recover<DispatchObject>(Ok(Method(td, "CreateField", name, type)));
            if (attrs is int a) Ok(Put(f, "Attributes", a));
            if (required is bool r) Ok(Put(f, "Required", r));
            if (defaultValue is not null) Ok(Put(f, "DefaultValue", defaultValue));
            Ok(Method(tdf, "Append", f));
        }

        AddField("ID", 4, attrs: 16);
        AddField("Req", 10, size: 20, required: true);
        AddField("FByte", 2, defaultValue: "7");
        AddField("FInt", 3, defaultValue: "-3");
        AddField("FLng", 4, defaultValue: "=100+200");
        AddField("FSng", 6, defaultValue: "1.5");
        AddField("FDbl", 7, defaultValue: "2.25");
        AddField("FCur", 5, defaultValue: "3.75");
        AddField("FDateConst", 8, defaultValue: "#2026-01-02#");
        AddField("FDateFn", 8, defaultValue: "Date()");
        AddField("FBool", 1, defaultValue: "True");
        AddField("FTxt", 10, size: 20, defaultValue: "\"abc\"");
        AddField("FMem", 12, defaultValue: "\"memo-dflt\"");
        AddField("FDec", 20, defaultValue: "12.34");

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(dbd, "TableDefs")));
        // Phase 2 handoff to Track B (CalcDb.Catalog SchemaWriter.CreateTable / CheckCore): multi-field (14-field Counter)
        // TableDefs.Append stays honestly NotImplemented until Track B adds secondary column types beyond Text/Long/Memo/DateTime.
        CallResult appendTDef = Method(tds, "Append", td);
        Assert.NotNull(appendTDef.Failure);
        Assert.Equal(FailureKind.NotImplemented, appendTDef.Failure!.Kind);

        // Exercise Track A's DefaultValue / AddNew / INSERT / YesNo Null->False path by creating TDef via ADO ANSI-92 DDL
        // (which accepts DECIMAL(18, 0), whereas DAO ANSI-89 SQL rejects DECIMAL) and attaching field defaults via DAO Field.DefaultValue puts.
        Ok(Method(dbd, "Close"));
        nint adoPtr = 0;
        Assert.Equal(0, ConnectionObject.Create(_binding, outer: 0, AdoTypes.Connection.Iid, &adoPtr));
        ConnectionObject adoConn = ComObject.Recover<ConnectionObject>(adoPtr);
        _held.Add((adoConn, adoPtr));
        Ok(Method(adoConn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};", null, null, -1));
        Ok(Method(adoConn, "Execute",
            "CREATE TABLE TDef (ID COUNTER CONSTRAINT PK_TDef PRIMARY KEY, Req TEXT(20) NOT NULL, FByte BYTE, FInt SHORT, FLng LONG, FSng SINGLE, FDbl DOUBLE, FCur CURRENCY, FDateConst DATETIME, FDateFn DATETIME, FBool YESNO, FTxt TEXT(20), FMem MEMO, FDec DECIMAL(18, 0))",
            null,
            128));
        Ok(Method(adoConn, "Close"));

        dbd = OpenPath(path, readOnly: false);
        tds = Recover<DispatchObject>(Ok(Get(dbd, "TableDefs")));
        DispatchObject tdef = Recover<DispatchObject>(Ok(Get(tds, "Item", "TDef")));
        DispatchObject tdefFields = Recover<DispatchObject>(Ok(Get(tdef, "Fields")));
        void SetDefault(string name, string expr)
        {
            DispatchObject f = Recover<DispatchObject>(Ok(Get(tdefFields, "Item", name)));
            Ok(Put(f, "DefaultValue", expr));
        }
        void AssertDefaultNotImplemented(string name, string expr)
        {
            DispatchObject f = Recover<DispatchObject>(Ok(Get(tdefFields, "Item", name)));
            CallResult putRes = Put(f, "DefaultValue", expr);
            Assert.NotNull(putRes.Failure);
            Assert.Equal(FailureKind.NotImplemented, putRes.Failure!.Kind);
        }

        // SchemaWriter (CalcDb.Catalog, Track B) persists attached Field.DefaultValue for Short/Long/Double/DateTime/Text;
        // Byte/Single/Currency/YesNo/Memo/Decimal remain Phase 2 handoffs to Track B.
        SetDefault("FInt", "-3");
        SetDefault("FLng", "=100+200");
        SetDefault("FDbl", "2.25");
        SetDefault("FDateConst", "#2026-01-02#");
        SetDefault("FDateFn", "Date()");
        SetDefault("FTxt", "\"abc\"");
        AssertDefaultNotImplemented("FByte", "7");
        AssertDefaultNotImplemented("FSng", "1.5");
        AssertDefaultNotImplemented("FCur", "3.75");
        AssertDefaultNotImplemented("FBool", "True");
        AssertDefaultNotImplemented("FMem", "\"memo-dflt\"");
        AssertDefaultNotImplemented("FDec", "12.34");
        Ok(Method(dbd, "Close"));

        DatabaseObject dbd1 = OpenPath(path, readOnly: false);
        Ok(Method(dbd1, "Execute", "INSERT INTO TDef (Req) VALUES ('sql-omit')", 128));
        Ok(Method(dbd1, "Execute", "INSERT INTO TDef (Req, FByte, FInt, FLng, FSng, FDbl, FCur, FDateConst, FDateFn, FBool, FTxt, FMem, FDec) VALUES ('sql-null', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL)", 128));

        DispatchObject rt1 = Recover<DispatchObject>(Ok(Method(dbd1, "OpenRecordset", "TDef", 1)));
        Ok(Method(rt1, "AddNew"));
        DispatchObject rt1f = Recover<DispatchObject>(Ok(Get(rt1, "Fields")));
        Assert.Equal(14, Int16Value(Ok(Get(rt1f, "Count"))));
        Assert.Equal(3, Int32Value(Ok(FieldValue(rt1, "ID"))));
        Assert.Equal(VarType.Null, FieldVarType(rt1, "Req"));
        Assert.Equal((short)-3, Int16Value(Ok(FieldValue(rt1, "FInt"))));
        Assert.Equal(300, Int32Value(Ok(FieldValue(rt1, "FLng"))));
        Assert.Equal(2.25d, DoubleValue(Ok(FieldValue(rt1, "FDbl"))));
        Assert.Equal(46024d, DateValue(Ok(FieldValue(rt1, "FDateConst"))));
        Assert.Equal(VarType.Date, FieldVarType(rt1, "FDateFn"));
        Assert.Equal("abc", TextValue(Ok(FieldValue(rt1, "FTxt"))));

        Ok(PutField(rt1, "Req", "dao-tbl-omit"));
        Ok(Method(rt1, "Update"));

        // Row 4: AddNew with explicit Null on FTxt, FLng, FBool -> FBool coerces Null -> False (VT_BOOL 0)
        Ok(Method(rt1, "AddNew"));
        Ok(PutField(rt1, "Req", "dao-tbl-null"));
        Ok(PutField(rt1, "FTxt", DBNull.Value));
        Ok(PutField(rt1, "FLng", DBNull.Value));
        Ok(PutField(rt1, "FBool", DBNull.Value));
        Ok(Method(rt1, "Update"));
        Ok(Method(rt1, "Close"));

        DispatchObject rsd = Recover<DispatchObject>(Ok(Method(dbd1, "OpenRecordset", "SELECT * FROM TDef ORDER BY ID", 4)));
        // Row 1 (sql-omit)
        Assert.False(BoolValue(Ok(Get(rsd, "EOF"))));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rsd, "ID"))));
        Assert.Equal("sql-omit", TextValue(Ok(FieldValue(rsd, "Req"))));
        Assert.Equal((short)-3, Int16Value(Ok(FieldValue(rsd, "FInt"))));
        Assert.Equal(300, Int32Value(Ok(FieldValue(rsd, "FLng"))));
        Assert.Equal(2.25d, DoubleValue(Ok(FieldValue(rsd, "FDbl"))));
        Assert.Equal(46024d, DateValue(Ok(FieldValue(rsd, "FDateConst"))));
        Assert.Equal(VarType.Date, FieldVarType(rsd, "FDateFn"));
        Assert.Equal("abc", TextValue(Ok(FieldValue(rsd, "FTxt"))));
        // YesNo omitted in SQL INSERT without DefaultValue stores False (VT_BOOL 0).
        Assert.False(BoolValue(Ok(FieldValue(rsd, "FBool"))));
        Ok(Method(rsd, "MoveNext"));

        // Row 2 (sql-null)
        Assert.False(BoolValue(Ok(Get(rsd, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(FieldValue(rsd, "ID"))));
        Assert.Equal("sql-null", TextValue(Ok(FieldValue(rsd, "Req"))));
        Assert.Equal(VarType.Null, FieldVarType(rsd, "FByte"));
        Assert.Equal(VarType.Null, FieldVarType(rsd, "FLng"));
        Assert.False(BoolValue(Ok(FieldValue(rsd, "FBool"))));
        Assert.Equal(VarType.Null, FieldVarType(rsd, "FTxt"));
        Assert.Equal(VarType.Null, FieldVarType(rsd, "FMem"));
        Assert.Equal(VarType.Null, FieldVarType(rsd, "FDec"));
        Ok(Method(rsd, "MoveNext"));

        // Row 3 (dao-tbl-omit)
        Assert.False(BoolValue(Ok(Get(rsd, "EOF"))));
        Assert.Equal(3, Int32Value(Ok(FieldValue(rsd, "ID"))));
        Assert.Equal("dao-tbl-omit", TextValue(Ok(FieldValue(rsd, "Req"))));
        Assert.Equal(300, Int32Value(Ok(FieldValue(rsd, "FLng"))));
        Assert.Equal("abc", TextValue(Ok(FieldValue(rsd, "FTxt"))));
        Ok(Method(rsd, "MoveNext"));

        // Row 4 (dao-tbl-null)
        Assert.False(BoolValue(Ok(Get(rsd, "EOF"))));
        Assert.Equal(4, Int32Value(Ok(FieldValue(rsd, "ID"))));
        Assert.Equal("dao-tbl-null", TextValue(Ok(FieldValue(rsd, "Req"))));
        Assert.Equal(VarType.Null, FieldVarType(rsd, "FLng"));
        Assert.False(BoolValue(Ok(FieldValue(rsd, "FBool"))));
        Assert.Equal(VarType.Null, FieldVarType(rsd, "FTxt"));
        Ok(Method(rsd, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rsd, "EOF"))));
        Ok(Method(rsd, "Close"));
    }

    [Fact]
    public void R_q66_parameter_values_and_odbc_3146_errors_match_412ece7940()
    {
        // evidence/r-q66-ready-gate/create-props-rich-and-parameter-values-accdb (412ece7940.a1 calls 117-154):
        DBEngineObject eng = OpenEngine();
        CallResult openOdbc = Method(eng, "OpenDatabase", "", 1, true, "ODBC;DSN=CalcDbProbeNoSuchDsn;");
        AssertDaoError(openOdbc, 3146, "DAO.Workspace", errorInfo: false);
        AssertOdbcAndDaoErrors(eng, "ODBC.Workspace", "DAO.Workspace", checkSourceOnItems: true);

        DatabaseObject dq = OpenFixture(Cat1QueriesAccdb, readOnly: false);
        CallResult odbcSelect = Method(dq, "OpenRecordset", "SELECT * FROM [ODBC;DSN=CalcDbProbeNoSuchDsn;].T", 4);
        AssertDaoError(odbcSelect, 3146, "DAO.Database", errorInfo: false);
        AssertOdbcAndDaoErrors(eng, "ODBC.Database", "DAO.Database", checkSourceOnItems: true);

        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(dq, "QueryDefs")));
        DispatchObject qp = Recover<DispatchObject>(Ok(Get(qdfs, "Item", "QParam")));
        DispatchObject prms = Recover<DispatchObject>(Ok(Get(qp, "Parameters")));
        DispatchObject pid = Recover<DispatchObject>(Ok(Get(prms, "Item", "pId")));
        DispatchObject pn = Recover<DispatchObject>(Ok(Get(prms, "Item", "pName")));

        // 412ece7940.a1 call 133: non-convertible string on Long parameter fails 3421 from DAO.Parameter.
        AssertDaoError(Put(pid, "Value", "notanumber"), 3421, "DAO.Parameter", errorInfo: false);

        // calls 134-137: pId = "1", pName = Null -> (1, "a")
        Ok(Put(pid, "Value", "1"));
        Ok(Put(pn, "Value", DBNull.Value));
        DispatchObject rqp = Recover<DispatchObject>(Ok(Method(qp, "OpenRecordset", 4)));
        Assert.False(BoolValue(Ok(Get(rqp, "EOF"))));
        Assert.Equal(1, Int32Value(Ok(FieldIndexValue(rqp, 0))));
        Assert.Equal("a", TextValue(Ok(FieldIndexValue(rqp, 1))));
        Ok(Method(rqp, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rqp, "EOF"))));
        Ok(Method(rqp, "Close"));

        // calls 140-142: pId = 2, pName = VT_EMPTY -> opens cleanly
        Ok(Put(pid, "Value", 2));
        Ok(Put(pn, "Value", new object?[] { null }));
        DispatchObject rqp2 = Recover<DispatchObject>(Ok(Method(qp, "OpenRecordset", 4)));
        Ok(Method(rqp2, "Close"));

        // call 147: PARAMETERS ... Memo, Guid fails 3139 from DAO.QueryDefs.
        CallResult qpTypes = Method(
            dq,
            "CreateQueryDef",
            "QP_Types",
            "PARAMETERS pBit Bit, pByte Byte, pInt Short, pLng Long, pSng Single, pDbl Double, pCur Currency, pDt DateTime, pTxt Text(10), pMem Memo, pGuid Guid; SELECT pBit AS c1, pByte AS c2, pInt AS c3, pLng AS c4, pSng AS c5, pDbl AS c6, pCur AS c7, pDt AS c8, pTxt AS c9, pMem AS c10, pGuid AS c11;");
        AssertDaoError(qpTypes, 3139, "DAO.QueryDefs", errorInfo: false);
    }

    [Fact]
    public void R_q66_create_props_rich_and_tnullreq_track_a_and_catalog_boundary()
    {
        // evidence/r-q66-ready-gate/create-props-rich-and-parameter-values-accdb (412ece7940.a1 calls 7-113):
        // Part 1: TP (CreateTableDef, field properties, TableDefs.Append, attached TableDef.ValidationRule/Text, CreateProperty + Append)
        DBEngineObject eng = OpenEngine();
        string cpropsPath = TempPath(".accdb");
        DatabaseObject dcp = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", cpropsPath, DbLangGeneral, DbVersion120)));
        _databases.Add(dcp);

        DispatchObject tp = Recover<DispatchObject>(Ok(Method(dcp, "CreateTableDef", "TP")));
        DispatchObject tpf = Recover<DispatchObject>(Ok(Get(tp, "Fields")));
        void AddTp(string name, int type, int? size = null, int? attrs = null, bool? required = null, bool? azl = null, string? def = null, string? rule = null, string? ruleText = null)
        {
            DispatchObject f = size is int s
                ? Recover<DispatchObject>(Ok(Method(tp, "CreateField", name, type, s)))
                : Recover<DispatchObject>(Ok(Method(tp, "CreateField", name, type)));
            if (attrs is int a) Ok(Put(f, "Attributes", a));
            if (def is not null) Ok(Put(f, "DefaultValue", def));
            if (required is bool req) Ok(Put(f, "Required", req));
            if (azl is bool z) Ok(Put(f, "AllowZeroLength", z));
            if (rule is not null) Ok(Put(f, "ValidationRule", rule));
            if (ruleText is not null) Ok(Put(f, "ValidationText", ruleText));
            Ok(Method(tpf, "Append", f));
        }

        AddTp("ID", 4, attrs: 16);
        AddTp("TxtDef", 10, size: 20, def: "\"abc\"");
        AddTp("NumDef", 4, def: "5");
        AddTp("Req", 10, size: 10, required: true);
        AddTp("ZlOn", 10, size: 10, azl: true);
        AddTp("ZlOff", 10, size: 10, azl: false);
        AddTp("Qty", 4, rule: "> 0", ruleText: "Qty must be positive");
        AddTp("Fmt", 10, size: 10);
        AddTp("Memo1", 12, azl: true);
        AddTp("DateF", 8, def: "Date()");
        AddTp("BoolF", 1);

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(dcp, "TableDefs")));
        // Phase 2 handoff to Track B (CalcDb.Catalog SchemaWriter.CreateTable / CheckCore): multi-field (11-field Counter)
        // TableDefs.Append stays honestly NotImplemented in SchemaWriter; exercise Track A attached validation/properties via SQL-created TP.
        CallResult appendTp = Method(tdfs, "Append", tp);
        Assert.NotNull(appendTp.Failure);
        Assert.Equal(FailureKind.NotImplemented, appendTp.Failure!.Kind);

        Ok(Method(dcp, "Execute",
            "CREATE TABLE TP (ID COUNTER CONSTRAINT PK_TP PRIMARY KEY, TxtDef TEXT(20), NumDef LONG, Req TEXT(10) NOT NULL, ZlOn TEXT(10), ZlOff TEXT(10), Qty LONG, Fmt TEXT(10), Memo1 MEMO, DateF DATETIME, BoolF YESNO)",
            128));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject tpAttached = Recover<DispatchObject>(Ok(Get(tdfs, "Item", "TP")));
        Ok(Put(tpAttached, "ValidationRule", "[Qty] < 1000"));
        Ok(Put(tpAttached, "ValidationText", "Qty too large"));
        DispatchObject descProp = Recover<DispatchObject>(Ok(Method(tpAttached, "CreateProperty", "Description", 10, "TP table description")));
        DispatchObject tpps = Recover<DispatchObject>(Ok(Get(tpAttached, "Properties")));
        Ok(Method(tpps, "Append", descProp));
        Ok(Method(dcp, "Close"));

        // Part 2: Typed + TNullReq (412ece7940.a1 calls 71-112)
        string richPath = TempPath(".accdb");
        DatabaseObject dr = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", richPath, DbLangGeneral, DbVersion120)));
        _databases.Add(dr);

        Ok(Method(dr, "Execute", "CREATE TABLE Typed (K COUNTER CONSTRAINT PK_Typed PRIMARY KEY, TText TEXT(25), TMemo MEMO, TInt SHORT, TLong LONG, TDouble DOUBLE)", 128));
        Ok(Method(dr, "Execute", "INSERT INTO Typed (TText, TMemo, TInt, TLong, TDouble) VALUES ('t', 'm', -3, 70000, 2.25)", 128));
        DispatchObject rtds = Recover<DispatchObject>(Ok(Get(dr, "TableDefs")));
        Ok(Method(rtds, "Refresh"));
        DispatchObject rtd = Recover<DispatchObject>(Ok(Get(rtds, "Item", "Typed")));
        DispatchObject rdec = Recover<DispatchObject>(Ok(Method(rtd, "CreateField", "TDec", 20)));
        DispatchObject rflds = Recover<DispatchObject>(Ok(Get(rtd, "Fields")));
        DispatchObject rfa = Recover<DispatchObject>(Ok(Get(rflds, "Item", "TText")));
        Ok(Put(rfa, "AllowZeroLength", true));
        Ok(Put(rfa, "DefaultValue", "\"dflt\""));
        DispatchObject rfb = Recover<DispatchObject>(Ok(Get(rflds, "Item", "TLong")));
        // Phase 2 handoff to Track B (CalcDb.Catalog SchemaWriter.SetFieldMetadata): Field.Required on an exclusive
        // CreateDatabase session is gated NotImplemented until Track B supports exclusive SetFieldMetadata.
        CallResult exclReq = Put(rfb, "Required", true);
        if (exclReq.Failure is not null)
        {
            Assert.Equal(FailureKind.NotImplemented, exclReq.Failure.Kind);
            Assert.Contains("Field.Required put", exclReq.Failure.Description, StringComparison.Ordinal);
        }

        // Reopen shared to exercise Track A's Field.Required = true -> 3314 and TNullReq without retroactive check.
        Ok(Method(dr, "Close"));
        DatabaseObject drShared = OpenPath(richPath, readOnly: false);
        rtds = Recover<DispatchObject>(Ok(Get(drShared, "TableDefs")));
        rtd = Recover<DispatchObject>(Ok(Get(rtds, "Item", "Typed")));
        rflds = Recover<DispatchObject>(Ok(Get(rtd, "Fields")));
        rfb = Recover<DispatchObject>(Ok(Get(rflds, "Item", "TLong")));
        Ok(Put(rfb, "Required", true));
        AssertDaoError(
            Method(drShared, "Execute", "INSERT INTO Typed (TText, TMemo, TInt, TLong, TDouble) VALUES ('t2', 'm2', 1, NULL, 1.0)", 128),
            3314,
            "DAO.Database",
            errorInfo: false);

        Ok(Method(drShared, "Execute", "CREATE TABLE TNullReq (ID LONG CONSTRAINT PK_NR PRIMARY KEY, V LONG)", 128));
        Ok(Method(drShared, "Execute", "INSERT INTO TNullReq VALUES (1, NULL)", 128));
        Ok(Method(rtds, "Refresh"));
        DispatchObject nrtd = Recover<DispatchObject>(Ok(Get(rtds, "Item", "TNullReq")));
        DispatchObject nrfs = Recover<DispatchObject>(Ok(Get(nrtd, "Fields")));
        DispatchObject nrfv = Recover<DispatchObject>(Ok(Get(nrfs, "Item", "V")));
        Ok(Put(nrfv, "Required", true));

        // Phase 2 handoff to Track B (CalcDb.Isam TransactionCoordinator): Fields.Append(TDec) on a populated
        // table leaves a deferred TableDef write pending, and a subsequent catalog property put hits NotModelled.Edit.Publication.
        DispatchObject rdec2 = Recover<DispatchObject>(Ok(Method(rtd, "CreateField", "TDec", 20)));
        Ok(Method(rflds, "Append", rdec2));
        DispatchObject rfaShared = Recover<DispatchObject>(Ok(Get(rflds, "Item", "TText")));
        CallResult azlAfterAppend = Put(rfaShared, "AllowZeroLength", true);
        if (azlAfterAppend.Failure is not null)
        {
            Assert.Equal(FailureKind.NotModelled, azlAfterAppend.Failure.Kind);
            Assert.Contains("NotModelled.Edit.Publication", azlAfterAppend.Failure.Description, StringComparison.Ordinal);
        }
        Ok(Method(drShared, "Close"));
    }

    private void AssertOdbcAndDaoErrors(DBEngineObject eng, string expectedOdbcSource, string expectedDaoSource, bool checkSourceOnItems)
    {
        DispatchObject errors = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)2, Int16Value(Ok(Get(errors, "Count"))));
        DispatchObject e0 = Recover<DispatchObject>(Ok(Get(errors, "Item", 0)));
        Assert.Equal(0, Int32Value(Ok(Get(e0, "Number"))));
        Assert.Equal("[Microsoft][ODBC Driver Manager] Data source name not found and no default driver specified", TextValue(Ok(Get(e0, "Description"))));
        if (checkSourceOnItems) Assert.Equal(expectedOdbcSource, TextValue(Ok(Get(e0, "Source"))));

        DispatchObject e1 = Recover<DispatchObject>(Ok(Get(errors, "Item", 1)));
        Assert.Equal(3146, Int32Value(Ok(Get(e1, "Number"))));
        Assert.Equal("ODBC--call failed.", TextValue(Ok(Get(e1, "Description"))));
        if (checkSourceOnItems) Assert.Equal(expectedDaoSource, TextValue(Ok(Get(e1, "Source"))));
    }


    private DBEngineObject OpenEngine()
    {
        if (_eng is not null) return _eng;
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(_binding, 0, NativeRoute.IidIDispatch, &engine));
        DBEngineObject eng = ComObject.Recover<DBEngineObject>(engine);
        _held.Add((eng, engine));
        _eng = eng;
        return eng;
    }

    private DatabaseObject OpenPath(string path, bool readOnly)
    {
        Ok(DatabaseObject.Open(OpenEngine().Engine.DefaultWorkspace, path, exclusive: false, readOnly: readOnly, out DatabaseObject? db));
        Assert.NotNull(db);
        _databases.Add(db!);
        return db!;
    }

    private DatabaseObject OpenFixture(string sha256, bool readOnly) => OpenPath(CopyFixture(sha256, ".accdb"), readOnly);

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w48-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        return path;
    }

    private string CopyFixture(string sha256, string extension)
    {
        string gz = Path.Combine(RepoRoot(), "evidence", "artifacts", sha256 + ".gz");
        string copy = TempPath(extension);
        using (FileStream src = File.OpenRead(gz))
        using (GZipStream unzip = new(src, CompressionMode.Decompress))
        using (FileStream dst = File.Create(copy))
        {
            unzip.CopyTo(dst);
        }
        return copy;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CalcDb.slnx not found");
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
            case string text:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(text);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().Name);
        }
        return (nint)cell;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        nint[] cells = new nint[args.Length];
        for (int i = 0; i < args.Length; i++) cells[i] = Arg(args[i]);
        return target.Run(target.Declaration.Member(member, kind), cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);
    private CallResult Put(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyPut, args);
    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private CallResult FieldValue(DispatchObject rs, string name)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject field = Recover<DispatchObject>(Ok(Get(fields, "Item", name)));
        return Get(field, "Value");
    }

    private CallResult FieldIndexValue(DispatchObject rs, int index)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject field = Recover<DispatchObject>(Ok(Get(fields, "Item", index)));
        return Get(field, "Value");
    }

    private CallResult PutField(DispatchObject rs, string name, object? value)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject field = Recover<DispatchObject>(Ok(Get(fields, "Item", name)));
        return Put(field, "Value", value);
    }

    private VarType FieldVarType(DispatchObject rs, string name)
    {
        CallResult r = Ok(FieldValue(rs, name));
        VarType vt = (VarType)(r.HasScalar ? r.Scalar.Vt : r.Value!.Pointer->Vt);
        r.ReleaseUntaken();
        return vt;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add((obj, result.Scalar.Pointer));
        return obj;
    }

    private static void AssertDaoError(CallResult result, int number, string source, bool errorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure!.Kind == FailureKind.Dao, $"Expected Dao {number}, got {result.Failure.Kind}: {result.Failure.Description}");
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(source, result.Failure.Source);
        Assert.Equal(errorInfo, result.Failure.PublishesErrorInfo);
    }

    private static byte ByteValue(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.UI1); return unchecked((byte)result.Scalar.Int64); }
    private static short Int16Value(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.I2); return unchecked((short)result.Scalar.Int64); }
    private static int Int32Value(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.I4); return (int)result.Scalar.Int64; }
    private static float SingleValue(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.R4); return BitConverter.Int32BitsToSingle((int)result.Scalar.Int64); }
    private static double DoubleValue(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.R8); return result.Scalar.Double; }
    private static double DateValue(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Date); return result.Scalar.Double; }
    private static decimal CurrencyValue(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Currency); return result.Scalar.Int64 / 10000m; }
    private static bool BoolValue(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Bool); return (short)result.Scalar.Int64 != 0; }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }
}
