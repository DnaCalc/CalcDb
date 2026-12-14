using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

using DaoParameterObject = CalcDb.Com.Dao.ParameterObject;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 82 Track 2 COM/DAO/ADO ACE 16 parity tests (W-08 / R-DAO-1 / R-ADO-1 / R-ERR-1):
/// <list type="bullet">
/// <item>Cluster 1: <c>DAO.Parameter.Value</c> handling of <c>VT_ERROR</c> (<c>DISP_E_PARAMNOTFOUND</c>) as <c>VT_NULL</c>
/// (<c>r-expr-1/a-parameter-inputs</c> #30-31, #109-110, #172-173) and Text parameter scalar coercion
/// (<c>r-expr-1/a-parameter-inputs</c> #212-253, <c>r-expr-1/b-floating-fidelity</c> #100-149,
/// <c>r-expr-1/b-integer-conversion</c> #106-155, <c>r-expr-1/c-date-payloads</c> #160-189).</item>
/// <item>Cluster 2: Odd-byte <c>VT_BSTR</c> on DAO <c>Memo</c> writes <c>""</c> before failing <c>3702</c> while
/// <c>Text</c> leaves <c>Null</c> before failing <c>4043</c> (<c>r-def-expr-sql/create-main</c> #120-129 &amp; final <c>Tx</c> rows,
/// <c>r-def-expr-sql/create-mdb</c> #120-129, <c>r-def-expr-sql/str-stored-length-and-codes</c> ID=4,5,
/// <c>r-wire/put-tags-memo</c> #70 &amp; ID=16); ADO <c>Connection.Execute</c> undefined function (<c>3085</c>, <c>0x80040E14</c>,
/// <c>5003085</c>) and expression parse syntax error (<c>3075</c>, <c>0x80040E14</c>, <c>5003950</c>)
/// (<c>r-expr-1b/route-ado-and-dao-battery</c> #177, #189, #193, #197, #205, #253, #273).</item>
/// <item>Cluster 3: <c>OpenDatabase</c> <c>;pwd=</c> &gt; 20 chars failing <c>3031</c> and <c>;pwd=semi;colon</c> failing <c>3001</c>
/// (<c>r-def-cat-txn/enc-password-ladder-accdb</c>, <c>enc-password-ladder-mdb</c> #149/#161, #329/#341);
/// Jet 4 MDB host refusing ACCDB linked table with <c>3845</c> (<c>0x800A0F05</c>, <c>DAO.TableDefs</c>, no <c>IErrorInfo</c>;
/// <c>r-def-cat-txn/link-mdb-host-accdb-source</c> #6-8); and <c>Index.DistinctCount</c> session caching across wrapper
/// release/re-fetch until <c>Indexes.Refresh()</c> / <c>TableDefs.Refresh()</c>
/// (<c>r-def-cat-txn/fmt-index-growth-ladder</c> #16/#33/#50, <c>r-q-cursor-dao/index-distinctcount-dml</c> #13-#17).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave82ComDaoAdoAceParityTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w82-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_0820, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private DBEngineObject CreateEngine()
    {
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private ConnectionObject CreateAdoConnection()
    {
        nint conn;
        Assert.Equal(0, ConnectionObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &conn));
        _held.Add(conn);
        ConnectionObject obj = ComObject.Recover<ConnectionObject>(conn);
        _ptrs[obj] = conn;
        return obj;
    }

    private nint Cell(NativeVariant value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        *v = value;
        _cells.Add((nint)v);
        return (nint)v;
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case byte b:
                v->Vt = (ushort)VarType.UI1;
                v->Int64 = b;
                break;
            case short s:
                v->Vt = (ushort)VarType.I2;
                v->Int64 = (ushort)s;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case float f:
                v->Vt = (ushort)VarType.R4;
                v->Int64 = (uint)BitConverter.SingleToInt32Bits(f);
                break;
            case double d:
                v->Vt = (ushort)VarType.R8;
                v->Double = d;
                break;
            case bool flag:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = flag ? 0xFFFF : 0;
                break;
            case string text:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(text);
                break;
            case DispatchObject obj:
                nint ptr = _ptrs[obj];
                Marshal.AddRef(ptr);
                _held.Add(ptr);
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = ptr;
                break;
            default:
                NativeMemory.Free(v);
                throw new NotSupportedException(value.GetType().Name);
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private nint MissingCell() => Cell(new NativeVariant
    {
        Vt = (ushort)VarType.Error,
        Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND),
    });

    private nint CurrencyCell(decimal amount) => Cell(new NativeVariant
    {
        Vt = (ushort)VarType.Currency,
        Int64 = decimal.ToOACurrency(amount),
    });

    private nint DateCell(double serial) => Cell(new NativeVariant
    {
        Vt = (ushort)VarType.Date,
        Double = serial,
    });

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [Arg(value)]);

    private CallResult PutCell(DispatchObject target, string name, nint cell) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [cell]);

    private CallResult PutRawBstr(DispatchObject target, string name, byte[] rawBytes)
    {
        OwnedVariant ov = OwnedVariant.FromBstrBytes(rawBytes);
        _ownedVariants.Add(ov);
        return target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [(nint)ov.Pointer]);
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            r.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint bstr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = new(Bstrs.Chars(bstr));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return s;
    }

    private static (VarType Type, long Raw) ScalarOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        if (r.HasScalar)
        {
            var res = ((VarType)r.Scalar.Vt, r.Scalar.Int64);
            r.ReleaseUntaken();
            return res;
        }
        Assert.NotNull(r.Value);
        var valRes = ((VarType)r.Value!.Pointer->Vt, r.Value!.Pointer->Int64);
        r.Value.Dispose();
        return valRes;
    }

    private DatabaseObject CreateDbWithOne(DBEngineObject engine, string fileName, int version = DbVersion120)
    {
        string path = Path.Combine(_dir, fileName);
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, version));
        Assert.Null(Method(db, "Execute", "CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO One (ID) VALUES (1)", DbFailOnError).Failure);
        return db;
    }

    [Fact]
    public void Dao_Parameter_Missing_Stores_Null_On_Long_And_Text_And_Refuses_Unrecorded_Types()
    {
        // evidence/r-expr-1/a-parameter-inputs (d375f6c653.a1 calls 30-31 [Long], 109-110 [Text], 172-173 [undeclared Text]).
        DBEngineObject engine = CreateEngine();
        DatabaseObject db = CreateDbWithOne(engine, "param-missing.accdb");

        // Declared Long (DaoType 4): Missing (both raw VT_ERROR DISP_E_PARAMNOTFOUND and Dispatch.cs's translated 0) stores VT_NULL.
        QueryDefObject qdLong = As<QueryDefObject>(Method(db, "CreateQueryDef", "", "PARAMETERS pl Long; SELECT pl AS v, IsNull(pl) AS n FROM One"));
        DefinitionCollection longParams = As<DefinitionCollection>(Get(qdLong, "Parameters"));
        DaoParameterObject pLong = As<DaoParameterObject>(Get(longParams, "Item", "pl"));
        Assert.Null(Put(pLong, "Value", 7).Failure);
        Assert.Equal((VarType.I4, 7L), ScalarOf(Get(pLong, "Value")));
        Assert.Null(PutCell(pLong, "Value", MissingCell()).Failure);
        Assert.Equal(VarType.Null, ScalarOf(Get(pLong, "Value")).Type);
        Assert.Null(PutCell(pLong, "Value", 0).Failure);
        Assert.Equal(VarType.Null, ScalarOf(Get(pLong, "Value")).Type);
        SelectRecordsetObject rsLong = As<SelectRecordsetObject>(Method(qdLong, "OpenRecordset", 4));
        SelectFieldsObject sfLong = As<SelectFieldsObject>(Get(rsLong, "Fields"));
        Assert.Equal(VarType.Null, ScalarOf(Get(As<SelectFieldObject>(Get(sfLong, "Item", 0)), "Value")).Type);
        Assert.Equal((VarType.I2, unchecked((long)0xFFFF)), ScalarOf(Get(As<SelectFieldObject>(Get(sfLong, "Item", 1)), "Value")));
        Assert.Null(Method(rsLong, "Close").Failure);

        // Declared Text (DaoType 10): Missing stores VT_NULL.
        QueryDefObject qdText = As<QueryDefObject>(Method(db, "CreateQueryDef", "", "PARAMETERS pt Text; SELECT pt AS v, IsNull(pt) AS n FROM One"));
        DefinitionCollection textParams = As<DefinitionCollection>(Get(qdText, "Parameters"));
        DaoParameterObject pText = As<DaoParameterObject>(Get(textParams, "Item", "pt"));
        Assert.Null(PutCell(pText, "Value", MissingCell()).Failure);
        Assert.Equal(VarType.Null, ScalarOf(Get(pText, "Value")).Type);

        // Undeclared [pv] (DaoType 10): Missing stores VT_NULL.
        QueryDefObject qdImp = As<QueryDefObject>(Method(db, "CreateQueryDef", "", "SELECT [pv] AS v, IsNull([pv]) AS n FROM One"));
        DefinitionCollection impParams = As<DefinitionCollection>(Get(qdImp, "Parameters"));
        DaoParameterObject pImp = As<DaoParameterObject>(Get(impParams, "Item", "pv"));
        Assert.Null(PutCell(pImp, "Value", 0).Failure);
        Assert.Equal(VarType.Null, ScalarOf(Get(pImp, "Value")).Type);

        // Unrecorded type (Double, DaoType 7): Missing refuses explicitly by name rather than guessing.
        QueryDefObject qdDbl = As<QueryDefObject>(Method(db, "CreateQueryDef", "", "PARAMETERS pd IEEEDouble; SELECT pd AS v FROM One"));
        DefinitionCollection dblParams = As<DefinitionCollection>(Get(qdDbl, "Parameters"));
        DaoParameterObject pDbl = As<DaoParameterObject>(Get(dblParams, "Item", "pd"));
        CallResult dblMissing = PutCell(pDbl, "Value", MissingCell());
        Failure dblFail = Assert.IsType<Failure>(dblMissing.Failure);
        Assert.Equal(FailureKind.NotModelled, dblFail.Kind);
        Assert.StartsWith("NotModelled.ParameterValue:", dblFail.Description);

        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void Dao_TextParameter_Coerces_Scalars_Floats_Dates_And_Booleans_Like_Ace()
    {
        // evidence/r-expr-1/a-parameter-inputs (d375f6c653.a1 #212-253),
        // evidence/r-expr-1/b-floating-fidelity (c580cdca94.a1 #100-149),
        // evidence/r-expr-1/b-integer-conversion (4a417fa48a.a1 #106-155),
        // evidence/r-expr-1/c-date-payloads (28a1b72090.a1 #160-189).
        DBEngineObject engine = CreateEngine();
        DatabaseObject db = CreateDbWithOne(engine, "param-text-coerce.accdb");

        QueryDefObject qd = As<QueryDefObject>(Method(db, "CreateQueryDef", "", "SELECT [u] AS v FROM One"));
        DefinitionCollection prms = As<DefinitionCollection>(Get(qd, "Parameters"));
        DaoParameterObject prm = As<DaoParameterObject>(Get(prms, "Item", "u"));

        // Integers, byte, boolean (-1), currency.
        Assert.Null(Put(prm, "Value", (short)-1).Failure);
        Assert.Equal("-1", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", (byte)255).Failure);
        Assert.Equal("255", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", true).Failure);
        Assert.Equal("-1", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", false).Failure);
        Assert.Equal("0", TextOf(Get(prm, "Value")));

        Assert.Null(PutCell(prm, "Value", CurrencyCell(1.5m)).Failure);
        Assert.Equal("1.5", TextOf(Get(prm, "Value")));

        // Floating-point fidelity: -0, NaN, +Inf, -Inf, subnormals, 15-digit rounding, plus OpenRecordset behavior.
        Assert.Null(Put(prm, "Value", -0.0).Failure);
        Assert.Equal("-0", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", -0.0f).Failure);
        Assert.Equal("-0", TextOf(Get(prm, "Value")));

        // Unrecorded non-finite VT_R4 (NaN, +Inf, -Inf) refuses explicitly rather than guessing.
        foreach (float nonFinite in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            Failure r4Fail = Assert.IsType<Failure>(Put(prm, "Value", nonFinite).Failure);
            Assert.Equal(FailureKind.NotModelled, r4Fail.Kind);
            Assert.StartsWith("NotModelled.ParameterValue:", r4Fail.Description);
        }

        Assert.Null(Put(prm, "Value", double.NaN).Failure);
        Assert.Equal("nan", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", double.PositiveInfinity).Failure);
        Assert.Equal("inf", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", double.NegativeInfinity).Failure);
        Assert.Equal("-inf", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", BitConverter.Int64BitsToDouble(1)).Failure);
        Assert.Equal("4.94065645841247E-324", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", BitConverter.Int32BitsToSingle(1)).Failure);
        Assert.Equal("1.401298E-45", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", 2.4999999999999996).Failure);
        Assert.Equal("2.5", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", 2.5000000000000004).Failure);
        Assert.Equal("2.5", TextOf(Get(prm, "Value")));

        Assert.Null(Put(prm, "Value", -0.25).Failure);
        Assert.Equal("-0.25", TextOf(Get(prm, "Value")));

        // Verify SELECT CInt([px]) AS v FROM One with VT_R8 2.5 -> 2 (r-expr-1/b-integer-conversion #106-110).
        QueryDefObject qdCInt = As<QueryDefObject>(Method(db, "CreateQueryDef", "", "SELECT CInt([px]) AS v FROM One"));
        DefinitionCollection cIntPrms = As<DefinitionCollection>(Get(qdCInt, "Parameters"));
        DaoParameterObject pCInt = As<DaoParameterObject>(Get(cIntPrms, "Item", "px"));
        Assert.Null(Put(pCInt, "Value", 2.5).Failure);
        Assert.Equal("2.5", TextOf(Get(pCInt, "Value")));
        SelectRecordsetObject rsCInt = As<SelectRecordsetObject>(Method(qdCInt, "OpenRecordset", 4));
        SelectFieldsObject sfCInt = As<SelectFieldsObject>(Get(rsCInt, "Fields"));
        Assert.Equal((VarType.I2, 2L), ScalarOf(Get(As<SelectFieldObject>(Get(sfCInt, "Item", 0)), "Value")));
        Assert.Null(Method(rsCInt, "Close").Failure);

        // VT_DATE -0.25 and 0.25 format identically through OLE Automation under the session LCID.
        Assert.Null(PutCell(prm, "Value", DateCell(-0.25)).Failure);
        string negQuarter = TextOf(Get(prm, "Value"));
        Assert.Null(PutCell(prm, "Value", DateCell(0.25)).Failure);
        string posQuarter = TextOf(Get(prm, "Value"));
        Assert.Equal(posQuarter, negQuarter);
        Assert.Contains("6:00:00", posQuarter, StringComparison.Ordinal);

        Assert.Null(Method(db, "Close").Failure);
    }

    [Theory]
    [InlineData(DbVersion120, "tx-odd-memo.accdb")]
    [InlineData(DbVersion40, "tx-odd-memo.mdb")]
    public void Dao_OddByteBstr_On_Memo_Stores_EmptyString_While_Text_Stays_Null(int version, string fileName)
    {
        // evidence/r-def-expr-sql/create-main (e7178cf25c.a1 #120-129 & final Tx rows ID=4,5),
        // evidence/r-def-expr-sql/create-mdb (a43fed511f.a1 #120-129),
        // evidence/r-def-expr-sql/str-stored-length-and-codes (6517ad2737.a1 ID=4,5: Len(T)=Null, Len(M)=0),
        // evidence/r-wire/put-tags-memo (#70 & ID=16: FMemo="").
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, fileName);
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, version));
        Assert.Null(Method(db, "Execute", "CREATE TABLE Tx (ID LONG CONSTRAINT PK_Tx PRIMARY KEY, T TEXT(255), M MEMO)", DbFailOnError).Failure);

        DaoRecordsetObject rs = As<DaoRecordsetObject>(Method(db, "OpenRecordset", "Tx", 1));
        FieldsObject fields = As<FieldsObject>(Get(rs, "Fields"));
        FieldObject fId = As<FieldObject>(Get(fields, "Item", "ID"));
        FieldObject fText = As<FieldObject>(Get(fields, "Item", "T"));
        FieldObject fMemo = As<FieldObject>(Get(fields, "Item", "M"));

        foreach ((int id, byte[] odd) in new[] { (4, new byte[] { 0x41 }), (5, new byte[] { 0x41, 0x00, 0x42 }) })
        {
            Assert.Null(Method(rs, "AddNew").Failure);
            Assert.Null(Put(fId, "Value", id).Failure);
            Assert.Equal(unchecked((int)0x800A0FCB), Assert.IsType<Failure>(PutRawBstr(fText, "Value", odd).Failure).Scode);
            Assert.Equal(unchecked((int)0x800A0E76), Assert.IsType<Failure>(PutRawBstr(fMemo, "Value", odd).Failure).Scode);
            Assert.Null(Method(rs, "Update").Failure);
        }
        Assert.Null(Method(rs, "Close").Failure);

        // Read back through SQL SELECT: T is Null, M is "" (Len(T)=Null, Len(M)=0).
        SelectRecordsetObject check = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, T, M, Len(T) AS lt, Len(M) AS lm FROM Tx ORDER BY ID", 4));
        for (int expectedId = 4; expectedId <= 5; expectedId++)
        {
            Assert.Equal((VarType.Bool, 0L), ScalarOf(Get(check, "EOF")));
            SelectFieldsObject sf = As<SelectFieldsObject>(Get(check, "Fields"));
            Assert.Equal((VarType.I4, (long)expectedId), ScalarOf(Get(As<SelectFieldObject>(Get(sf, "Item", 0)), "Value")));
            Assert.Equal(VarType.Null, ScalarOf(Get(As<SelectFieldObject>(Get(sf, "Item", 1)), "Value")).Type);
            Assert.Equal("", TextOf(Get(As<SelectFieldObject>(Get(sf, "Item", 2)), "Value")));
            Assert.Equal(VarType.Null, ScalarOf(Get(As<SelectFieldObject>(Get(sf, "Item", 3)), "Value")).Type);
            Assert.Equal((VarType.I4, 0L), ScalarOf(Get(As<SelectFieldObject>(Get(sf, "Item", 4)), "Value")));
            Assert.Null(Method(check, "MoveNext").Failure);
        }
        Assert.Null(Method(check, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void Ado_Execute_UndefinedFunction_3085_And_ParseSyntax_3075_And_DivZero_Match_Ace()
    {
        // evidence/r-expr-1b/route-ado-and-dao-battery (b3e1d58ad7.a1 #177, #189, #193, #197, #205, #253, #273).
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "route-ado-battery.accdb");
        DatabaseObject db = CreateDbWithOne(engine, "route-ado-battery.accdb");
        Assert.Null(Method(db, "Close").Failure);

        ConnectionObject cn = CreateAdoConnection();
        Assert.Null(Put(cn, "ConnectionString", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};").Failure);
        Assert.Null(Method(cn, "Open").Failure);

        foreach ((string sql, string expectedDesc) in new[]
        {
            ("SELECT Nz(Null, 'x') FROM One", "Undefined function 'Nz' in expression."),
            ("SELECT Environ('R_EXPR_1B_NOVAR') FROM One", "Undefined function 'Environ' in expression."),
            ("SELECT CurDir() FROM One", "Undefined function 'CurDir' in expression."),
            ("SELECT FileLen('C:\\r-expr-1b-nofile.txt') FROM One", "Undefined function 'FileLen' in expression."),
            ("SELECT Eval('1+1') FROM One", "Undefined function 'Eval' in expression."),
        })
        {
            CallResult fail = Method(cn, "Execute", sql);
            Failure f = Assert.IsType<Failure>(fail.Failure);
            Assert.Equal(unchecked((int)0x80040E14), f.Scode);
            Assert.Equal("Microsoft Access Database Engine", f.Source);
            Assert.Equal(expectedDesc, f.Description);
            Assert.Null(f.HelpFile);
            Assert.Equal(5003085, f.HelpContext);
            Assert.True(f.PublishesErrorInfo);
            Assert.Equal(AdoTestHarness.IidCommand, f.ErrorInfoIid);
        }

        // Call 253: SELECT 1 / 0 FROM One succeeds and Field.Value returns VT_EMPTY.
        AdoRecordsetObject divRs = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT 1 / 0 FROM One"));
        AdoFieldsObject divFields = As<AdoFieldsObject>(Get(divRs, "Fields"));
        AdoFieldObject divField = As<AdoFieldObject>(Get(divFields, "Item", 0));
        Assert.Equal((VarType.I4, 5L), ScalarOf(Get(divField, "Type")));
        Assert.Equal(VarType.Empty, ScalarOf(Get(divField, "Value")).Type);
        Assert.Null(Method(divRs, "Close").Failure);

        // Call 273: SELECT Split('a b', ' ')(1) FROM One fails 0x80040E14, helpContext 5003950, IID_ICommand.
        CallResult splitFail = Method(cn, "Execute", "SELECT Split('a b', ' ')(1) FROM One");
        Failure sf = Assert.IsType<Failure>(splitFail.Failure);
        Assert.Equal(unchecked((int)0x80040E14), sf.Scode);
        Assert.Equal("Microsoft Access Database Engine", sf.Source);
        Assert.Equal("Invalid use of '.', '!', or '()'. in query expression 'Split('a b', ' ')(1'.", sf.Description);
        Assert.Null(sf.HelpFile);
        Assert.Equal(5003950, sf.HelpContext);
        Assert.True(sf.PublishesErrorInfo);
        Assert.Equal(AdoTestHarness.IidCommand, sf.ErrorInfoIid);

        Assert.Null(Method(cn, "Close").Failure);
    }

    [Theory]
    [InlineData(DbVersion120, "enc-ladder.accdb")]
    [InlineData(DbVersion40, "enc-ladder.mdb")]
    public void Dao_OpenDatabase_Rejects_21Char_Password_3031_And_Malformed_Pwd_Semicolon_3001(int version, string fileName)
    {
        // evidence/r-def-cat-txn/enc-password-ladder-accdb (189afe2bcf.a1 #149/#161, #329/#341),
        // evidence/r-def-cat-txn/enc-password-ladder-mdb (604ea7bc93.a1 #149/#161, #329/#341).
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, fileName);
        DatabaseObject created = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, version));
        Assert.Null(Method(created, "Close").Failure);

        // 21-char password (> 20-char ACE limit) fails 3031 from DAO.Workspace even on an unencrypted file.
        foreach ((bool excl, bool ro) in new[] { (false, true), (true, false) })
        {
            CallResult overLimit = Method(engine, "OpenDatabase", path, excl, ro, ";pwd=abcdefghijklmnopqrstu");
            Failure f = Assert.IsType<Failure>(overLimit.Failure);
            Assert.Equal(FailureKind.Dao, f.Kind);
            Assert.Equal(unchecked((int)0x800A0BD7), f.Scode);
            Assert.Equal("DAO.Workspace", f.Source);
            Assert.Equal("Not a valid password.", f.Description);
            Assert.Equal("jeterr40.chm", f.HelpFile);
            Assert.Equal(5003031, f.HelpContext);
            Assert.False(f.PublishesErrorInfo);
        }

        // ';pwd=semi;colon' fails 3001 ("Invalid argument.") from DAO.Workspace.
        foreach ((bool excl, bool ro) in new[] { (false, true), (true, false) })
        {
            CallResult semi = Method(engine, "OpenDatabase", path, excl, ro, ";pwd=semi;colon");
            Failure f = Assert.IsType<Failure>(semi.Failure);
            Assert.Equal(FailureKind.Dao, f.Kind);
            Assert.Equal(unchecked((int)0x800A0BB9), f.Scode);
            Assert.Equal("DAO.Workspace", f.Source);
            Assert.Equal("Invalid argument.", f.Description);
            Assert.Equal("jeterr40.chm", f.HelpFile);
            Assert.Equal(5003001, f.HelpContext);
            Assert.False(f.PublishesErrorInfo);
        }

        // Unrecorded Connect combinations (trailing whitespace after ';', duplicate PWD=, overlong+bare token) stay NotImplemented.
        foreach (string unrecorded in new[] { ";pwd=abc; ", ";pwd=a;pwd=b", ";pwd=abcdefghijklmnopqrstu;colon" })
        {
            Failure f = Assert.IsType<Failure>(Method(engine, "OpenDatabase", path, false, true, unrecorded).Failure);
            Assert.Equal(FailureKind.NotImplemented, f.Kind);
        }
    }

    [Fact]
    public void Dao_TableDefs_Append_MdbHost_Linking_AccdbSource_Fails_3845()
    {
        // evidence/r-def-cat-txn/link-mdb-host-accdb-source (e4fd09bc56.a1 calls 3-13).
        DBEngineObject engine = CreateEngine();
        string srcPath = Path.Combine(_dir, "lksrc-accdb.accdb");
        DatabaseObject src = As<DatabaseObject>(Method(engine, "CreateDatabase", srcPath, DbLangGeneral, DbVersion120));
        Assert.Null(Method(src, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbFailOnError).Failure);
        Assert.Null(Method(src, "Close").Failure);

        string hostPath = Path.Combine(_dir, "lkhost-mdb.mdb");
        DatabaseObject host = As<DatabaseObject>(Method(engine, "CreateDatabase", hostPath, DbLangGeneral, DbVersion40));
        NewTableDefObject draft = As<NewTableDefObject>(Method(host, "CreateTableDef", "LK", 0, "T", $";DATABASE={srcPath}"));
        DefinitionCollection tdfs = As<DefinitionCollection>(Get(host, "TableDefs"));

        CallResult append = Method(tdfs, "Append", draft);
        Failure f = Assert.IsType<Failure>(append.Failure);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(unchecked((int)0x800A0F05), f.Scode);
        Assert.Equal("DAO.TableDefs", f.Source);
        Assert.Equal(
            "Microsoft Access does not support linking to an Access database or Microsoft Office Excel workbook saved in a format that is a later version than the current database format.",
            f.Description);
        Assert.Null(f.HelpFile);
        Assert.Equal(-1, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);

        // LK was not appended: TableDefs.Item("LK") fails 3265.
        CallResult missing = Get(tdfs, "Item", "LK");
        Assert.Equal(unchecked((int)0x800A0CC1), Assert.IsType<Failure>(missing.Failure).Scode);

        Assert.Null(Method(host, "Close").Failure);
    }

    [Fact]
    public void Dao_Index_DistinctCount_Stays_Cached_Across_Release_Until_Refresh()
    {
        // evidence/r-def-cat-txn/fmt-index-growth-ladder (67fe73c02a.a1 #16/#33/#50),
        // evidence/r-q-cursor-dao/index-distinctcount-dml (b37dd13cdc.a1 #13-#17).
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "idx-distinct-cache.accdb");
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(100), V LONG)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE INDEX IX_K ON T (K)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, K, V) VALUES (1, 'key-1', 0)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, K, V) VALUES (2, 'key-2', 0)", DbFailOnError).Failure);

        // First read (2 rows) and release all intermediate TableDef/Indexes/Index handles (mirroring fmt-index-growth-ladder calls 12-20).
        int ReadDistinctCountFresh(bool refreshIndexes = false, bool refreshTableDefs = false)
        {
            CallResult tdfsRes = Get(db, "TableDefs");
            nint tdfsPtr = tdfsRes.Scalar.Pointer;
            try
            {
                var tdfsObj = ComObject.Recover<DefinitionCollection>(tdfsPtr);
                if (refreshTableDefs)
                {
                    Assert.Null(Method(tdfsObj, "Refresh").Failure);
                }
                CallResult tdRes = Get(tdfsObj, "Item", "T");
                nint tdPtr = tdRes.Scalar.Pointer;
                try
                {
                    var tdObj = ComObject.Recover<TableDefObject>(tdPtr);
                    CallResult idxsRes = Get(tdObj, "Indexes");
                    nint idxsPtr = idxsRes.Scalar.Pointer;
                    try
                    {
                        var idxsObj = ComObject.Recover<DefinitionCollection>(idxsPtr);
                        if (refreshIndexes)
                        {
                            Assert.Null(Method(idxsObj, "Refresh").Failure);
                        }
                        CallResult ixRes = Get(idxsObj, "Item", "IX_K");
                        nint ixPtr = ixRes.Scalar.Pointer;
                        try
                        {
                            var ixObj = ComObject.Recover<IndexObject>(ixPtr);
                            return (int)ScalarOf(Get(ixObj, "DistinctCount")).Raw;
                        }
                        finally { Marshal.Release(ixPtr); }
                    }
                    finally { Marshal.Release(idxsPtr); }
                }
                finally { Marshal.Release(tdPtr); }
            }
            finally { Marshal.Release(tdfsPtr); }
        }

        Assert.Equal(2, ReadDistinctCountFresh());

        // Insert 14 more rows (16 distinct keys total) without Refresh -> DistinctCount stays 2.
        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, K, V) SELECT ID + 2, 'key-' & (ID + 2), V FROM T", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, K, V) SELECT ID + 4, 'key-' & (ID + 4), V FROM T", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, K, V) SELECT ID + 8, 'key-' & (ID + 8), V FROM T", DbFailOnError).Failure);
        Assert.Equal(2, ReadDistinctCountFresh());

        // Indexes.Refresh() clears the cached DistinctCount so the next read observes 16.
        Assert.Equal(16, ReadDistinctCountFresh(refreshIndexes: true));

        // Another insert without Refresh stays 16, then TableDefs.Refresh() observes 17 even when TableDef/Index handles are held.
        CallResult heldTdfsRes = Get(db, "TableDefs");
        nint heldTdfsPtr = heldTdfsRes.Scalar.Pointer;
        try
        {
            var heldTdfs = ComObject.Recover<DefinitionCollection>(heldTdfsPtr);
            CallResult heldTdfRes = Get(heldTdfs, "Item", "T");
            nint heldTdfPtr = heldTdfRes.Scalar.Pointer;
            try
            {
                var heldTdf = ComObject.Recover<TableDefObject>(heldTdfPtr);
                CallResult heldIdxsRes = Get(heldTdf, "Indexes");
                nint heldIdxsPtr = heldIdxsRes.Scalar.Pointer;
                try
                {
                    var heldIdxs = ComObject.Recover<DefinitionCollection>(heldIdxsPtr);
                    CallResult heldIxRes = Get(heldIdxs, "Item", "IX_K");
                    nint heldIxPtr = heldIxRes.Scalar.Pointer;
                    try
                    {
                        var heldIx = ComObject.Recover<IndexObject>(heldIxPtr);
                        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, K, V) VALUES (17, 'key-17', 0)", DbFailOnError).Failure);
                        Assert.Equal(16, (int)ScalarOf(Get(heldIx, "DistinctCount")).Raw);
                        Assert.Null(Method(heldTdfs, "Refresh").Failure);
                        Assert.Equal(17, (int)ScalarOf(Get(heldIx, "DistinctCount")).Raw);
                        Assert.Equal(17, ReadDistinctCountFresh());
                    }
                    finally { Marshal.Release(heldIxPtr); }
                }
                finally { Marshal.Release(heldIdxsPtr); }
            }
            finally { Marshal.Release(heldTdfPtr); }
        }
        finally { Marshal.Release(heldTdfsPtr); }

        // SQL DROP INDEX + INSERT + CREATE INDEX invalidates the cached DistinctCount for fresh handles.
        Assert.Null(Method(db, "Execute", "DROP INDEX IX_K ON T", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, K, V) VALUES (18, 'key-18', 0)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE INDEX IX_K ON T (K)", DbFailOnError).Failure);
        Assert.Equal(18, ReadDistinctCountFresh());

        Assert.Null(Method(db, "Close").Failure);
    }
}
