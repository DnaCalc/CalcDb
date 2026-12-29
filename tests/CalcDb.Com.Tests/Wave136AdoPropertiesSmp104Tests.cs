using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 136 Track 1 (<c>R-ADO-1</c>, <c>BUG-SMP-104</c>): replays every call and assertion of
/// <c>evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb/r-q81-ready-gate.ado-server-rs-and-field-properties-accdb.3d1ef04b43.a1.json</c>
/// for Server <c>Recordset.Properties</c> (Keyset, ForwardOnly, Static), Client Static Optimistic <c>Recordset.Properties</c>,
/// Server Keyset <c>Field.Properties</c> (5 items + 0x800A0CC1 misses), and Client Static Optimistic <c>Field.Properties</c>
/// (9 items including <c>KEYCOLUMN</c>, single-column expression origin, and writable <c>OPTIMIZE</c>).
/// </summary>
public sealed unsafe class Wave136AdoPropertiesSmp104Tests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const string ItemNotFoundDescription = "Item cannot be found in the collection corresponding to the requested name or ordinal.";
    private const int ItemNotFoundHelpContext = 1240649;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w136-smp104-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1360, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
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
        nint ptr;
        Assert.Equal(0, ConnectionObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        ConnectionObject obj = ComObject.Recover<ConnectionObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(0, AdoRecordsetObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoRecordsetObject obj = ComObject.Recover<AdoRecordsetObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private sealed class MissingMarker;

    private static readonly MissingMarker Missing = new();

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case MissingMarker:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new InvalidOperationException($"Unsupported test arg {value.GetType().Name}");
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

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

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        return r.Failure!;
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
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

    private static string Str(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint bstr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = bstr == 0 ? "" : new(Bstrs.Chars(bstr));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return s;
    }

    private static int IntVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        VarType vt = r.HasScalar ? (VarType)r.Scalar.Vt : r.Value!.Type;
        long raw = r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return vt switch
        {
            VarType.I4 => (int)raw,
            VarType.I2 => (short)raw,
            _ => throw new Xunit.Sdk.XunitException($"Expected I4/I2, got {vt}"),
        };
    }

    private static bool BoolVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        VarType vt = r.HasScalar ? (VarType)r.Scalar.Vt : r.Value!.Type;
        long raw = r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        Assert.Equal(VarType.Bool, vt);
        return (short)raw != 0;
    }

    private static void AssertNullVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        VarType vt = r.HasScalar ? (VarType)r.Scalar.Vt : r.Value!.Type;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        Assert.Equal(VarType.Null, vt);
    }

    private static void AssertPropertyNotFound(CallResult r)
    {
        Failure f = Fail(r);
        Assert.Equal(unchecked((int)0x800A0CC1), f.Scode);
        Assert.Equal("ADODB.Properties", f.Source);
        Assert.Equal(ItemNotFoundDescription, f.Description);
        Assert.Equal(ItemNotFoundHelpContext, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }

    private string CreateCustomersAccdb(string fileName)
    {
        string path = Path.Combine(_dir, fileName);
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        OkVoid(Method(db, "Execute", "CREATE TABLE Customers (CustomerID COUNTER CONSTRAINT PK_Cust PRIMARY KEY, CustName TEXT(40), Balance CURRENCY)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Customers (CustName, Balance) VALUES ('Alice', 100.50)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Customers (CustName, Balance) VALUES ('Bob', 250.75)", DbFailOnError));
        OkVoid(Method(db, "Close"));
        return path;
    }

    private ConnectionObject OpenAce(string path)
    {
        ConnectionObject cn = CreateAdoConnection();
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", path));
        OkVoid(Method(cn, "Open", Missing, Missing, Missing, Missing));
        return cn;
    }

    [Fact]
    public void Replay_R_Q81_AdoServerRsAndFieldPropertiesAccdb_3d1ef04b43()
    {
        // Full replay of evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb/r-q81-ready-gate.ado-server-rs-and-field-properties-accdb.3d1ef04b43.a1.json.
        const string sql = "SELECT CustomerID, CustName, Balance * 2 AS DoubleBal FROM Customers ORDER BY CustomerID";
        string path = CreateCustomersAccdb("q81-ado-props.accdb");
        ConnectionObject cn = OpenAce(path);

        // 1) rs1: Server Keyset (2, 1, 3) — calls 18-48.
        AdoRecordsetObject rs1 = CreateAdoRecordset();
        OkVoid(Put(rs1, "CursorLocation", 2));
        OkVoid(Method(rs1, "Open", sql, cn, 1, 3, 1));
        AdoPropertiesObject rp1 = As<AdoPropertiesObject>(Get(rs1, "Properties"));
        Assert.Equal(88, IntVal(Get(rp1, "Count")));

        AssertBoolProperty(rp1, "Bookmarkable", expectedType: 11, expectedAttr: 1537, expectedValue: true);
        AssertBoolProperty(rp1, "IRowsetIdentity", expectedType: 11, expectedAttr: 1537, expectedValue: false);
        AssertBoolProperty(rp1, "Preserve on Commit", expectedType: 11, expectedAttr: 513, expectedValue: true);
        AssertBoolProperty(rp1, "Preserve on Abort", expectedType: 11, expectedAttr: 513, expectedValue: false);
        AssertPropertyNotFound(Get(rp1, "Item", "NoSuchProp"));

        // rs1.Fields[0..2].Properties — calls 45-47.
        AdoFieldsObject fs1 = As<AdoFieldsObject>(Get(rs1, "Fields"));
        Assert.Equal(3, IntVal(Get(fs1, "Count")));
        (string FieldName, string BaseCol, bool IsAuto)[] expectedServerFields =
        [
            ("CustomerID", "CustomerID", true),
            ("CustName", "CustName", false),
            ("DoubleBal", "Balance", false),
        ];
        for (int i = 0; i < expectedServerFields.Length; i++)
        {
            AdoFieldObject f = As<AdoFieldObject>(Get(fs1, "Item", i));
            Assert.Equal(expectedServerFields[i].FieldName, Str(Get(f, "Name")));
            AdoPropertiesObject fp = As<AdoPropertiesObject>(Get(f, "Properties"));
            Assert.Equal(5, IntVal(Get(fp, "Count")));

            AssertFieldPropString(fp, 0, "BASECOLUMNNAME", 202, 1, expectedServerFields[i].BaseCol);
            AssertFieldPropString(fp, 1, "BASETABLENAME", 202, 1, "Customers");
            AssertFieldPropBool(fp, 2, "ISAUTOINCREMENT", 11, 1, expectedServerFields[i].IsAuto);
            AssertFieldPropBool(fp, 3, "ISCASESENSITIVE", 11, 1, false);
            AssertFieldPropInt(fp, 4, "COLLATINGSEQUENCE", 3, 1, 1033);

            AssertPropertyNotFound(Get(fp, "Item", "KEYCOLUMN"));
            AssertPropertyNotFound(Get(fp, "Item", "BASECATALOGNAME"));
            AssertPropertyNotFound(Get(fp, "Item", "BASESCHEMANAME"));
            AssertPropertyNotFound(Get(fp, "Item", "OPTIMIZE"));
        }
        OkVoid(Method(rs1, "Close"));

        // 2) rs2: Client Static Optimistic (3, 3, 3) — calls 50-89.
        AdoRecordsetObject rs2 = CreateAdoRecordset();
        OkVoid(Put(rs2, "CursorLocation", 3));
        OkVoid(Method(rs2, "Open", sql, cn, 3, 3, 1));
        AdoPropertiesObject rp2 = As<AdoPropertiesObject>(Get(rs2, "Properties"));
        Assert.Equal(103, IntVal(Get(rp2, "Count")));

        AssertBoolProperty(rp2, "Bookmarkable", expectedType: 11, expectedAttr: 513, expectedValue: true);
        AssertBoolProperty(rp2, "IRowsetIdentity", expectedType: 11, expectedAttr: 513, expectedValue: true);
        AssertBoolProperty(rp2, "Preserve on Commit", expectedType: 11, expectedAttr: 513, expectedValue: true);
        AssertBoolProperty(rp2, "Preserve on Abort", expectedType: 11, expectedAttr: 513, expectedValue: true);
        AssertPropertyNotFound(Get(rp2, "Item", "NoSuchProp"));

        // rs2.Fields[0..2].Properties — calls 77-84.
        AdoFieldsObject fs2 = As<AdoFieldsObject>(Get(rs2, "Fields"));
        Assert.Equal(3, IntVal(Get(fs2, "Count")));
        (string FieldName, string BaseCol, bool IsKey, bool IsAuto)[] expectedClientFields =
        [
            ("CustomerID", "CustomerID", true, true),
            ("CustName", "CustName", false, false),
            ("DoubleBal", "Balance", false, false),
        ];
        for (int i = 0; i < expectedClientFields.Length; i++)
        {
            AdoFieldObject f = As<AdoFieldObject>(Get(fs2, "Item", i));
            Assert.Equal(expectedClientFields[i].FieldName, Str(Get(f, "Name")));
            AdoPropertiesObject fp = As<AdoPropertiesObject>(Get(f, "Properties"));
            Assert.Equal(9, IntVal(Get(fp, "Count")));

            AssertFieldPropString(fp, 0, "BASECOLUMNNAME", 202, 1, expectedClientFields[i].BaseCol);
            AssertFieldPropString(fp, 1, "BASETABLENAME", 202, 1, "Customers");
            AssertFieldPropNull(fp, 2, "BASECATALOGNAME", 202, 1);
            AssertFieldPropNull(fp, 3, "BASESCHEMANAME", 202, 1);
            AssertFieldPropBool(fp, 4, "KEYCOLUMN", 11, 1, expectedClientFields[i].IsKey);
            AssertFieldPropBool(fp, 5, "ISAUTOINCREMENT", 11, 1, expectedClientFields[i].IsAuto);
            AssertFieldPropNull(fp, 6, "RELATIONCONDITIONS", 204, 1);
            AssertFieldPropNull(fp, 7, "CALCULATIONINFO", 204, 1);
            AssertFieldPropBool(fp, 8, "OPTIMIZE", 11, 1, false);
        }

        // CustName.Properties("OPTIMIZE") put True / read back True — calls 79-84.
        AdoFieldObject fcn = As<AdoFieldObject>(Get(fs2, "Item", "CustName"));
        AdoPropertiesObject fcnp = As<AdoPropertiesObject>(Get(fcn, "Properties"));
        AdoPropertyObject fopt = As<AdoPropertyObject>(Get(fcnp, "Item", "OPTIMIZE"));
        Assert.False(BoolVal(Get(fopt, "Value")));
        OkVoid(Put(fopt, "Value", true));
        Assert.True(BoolVal(Get(fopt, "Value")));
        OkVoid(Method(rs2, "Close"));

        // 3) rs3: Server ForwardOnly (2, 0, 1) — calls 91-109.
        AdoRecordsetObject rs3 = CreateAdoRecordset();
        OkVoid(Put(rs3, "CursorLocation", 2));
        OkVoid(Method(rs3, "Open", sql, cn, 0, 1, 1));
        AdoPropertiesObject rp3 = As<AdoPropertiesObject>(Get(rs3, "Properties"));
        Assert.Equal(88, IntVal(Get(rp3, "Count")));
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(rp3, "Item", "Bookmarkable")), "Value")));
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(rp3, "Item", "IRowsetIdentity")), "Value")));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(rp3, "Item", "Preserve on Commit")), "Value")));
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(rp3, "Item", "Preserve on Abort")), "Value")));
        OkVoid(Method(rs3, "Close"));

        // 4) rs4: Server Static (2, 3, 1) — calls 111-129.
        AdoRecordsetObject rs4 = CreateAdoRecordset();
        OkVoid(Put(rs4, "CursorLocation", 2));
        OkVoid(Method(rs4, "Open", sql, cn, 3, 1, 1));
        AdoPropertiesObject rp4 = As<AdoPropertiesObject>(Get(rs4, "Properties"));
        Assert.Equal(88, IntVal(Get(rp4, "Count")));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(rp4, "Item", "Bookmarkable")), "Value")));
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(rp4, "Item", "IRowsetIdentity")), "Value")));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(rp4, "Item", "Preserve on Commit")), "Value")));
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(rp4, "Item", "Preserve on Abort")), "Value")));
        OkVoid(Method(rs4, "Close"));

        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void ClientOptimisticBaseSelect_CaseInsensitivity_OptimizeToggle_AndUnrecordedRefusals()
    {
        string path = CreateCustomersAccdb("q81-edges.accdb");
        ConnectionObject cn = OpenAce(path);

        // 1) Pure base-column SELECT on Client Optimistic (3, 3, 3) (ClientBatchRowSource path):
        //    KEYCOLUMN, BASECOLUMNNAME, BASETABLENAME, ISAUTOINCREMENT, case-insensitive lookup, and OPTIMIZE put rules.
        AdoRecordsetObject rsCliBase = CreateAdoRecordset();
        OkVoid(Put(rsCliBase, "CursorLocation", 3));
        OkVoid(Method(rsCliBase, "Open", "SELECT CustomerID, CustName FROM Customers ORDER BY CustomerID", cn, 3, 3, 1));
        AdoPropertiesObject cliProps = As<AdoPropertiesObject>(Get(rsCliBase, "Properties"));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(cliProps, "Item", "bookmarkable")), "Value")));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(cliProps, "Item", "preserve on commit")), "Value")));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(cliProps, "Item", "Batch Size")).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(cliProps, "Item", 0)).Scode);
        AssertPropertyNotFound(Get(cliProps, "Item", "DoesNotExist"));

        AdoFieldsObject cliFields = As<AdoFieldsObject>(Get(rsCliBase, "Fields"));
        AdoPropertiesObject pkProps = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(cliFields, "Item", "CustomerID")), "Properties"));
        Assert.Equal(9, IntVal(Get(pkProps, "Count")));
        Assert.Equal("CustomerID", Str(Get(As<AdoPropertyObject>(Get(pkProps, "Item", "basecolumnname")), "Value")));
        Assert.Equal("Customers", Str(Get(As<AdoPropertyObject>(Get(pkProps, "Item", "BASETABLENAME")), "Value")));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(pkProps, "Item", "KEYCOLUMN")), "Value")));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(pkProps, "Item", "ISAUTOINCREMENT")), "Value")));
        // evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-accdb (2c3b6f3497.a1),
        // field-props-keys-and-miss-accdb (f1639a74eb.a1):
        // OPTIMIZE is writable (True/False) on PK/AutoNumber and non-PK base columns; out-of-range ordinal and
        // unknown BSTR miss fail 0x800A0CC1 (IErrorInfo absent); KEYCOLUMN put and non-Boolean OPTIMIZE put stay E_NOTIMPL.
        AdoPropertyObject pkOpt = As<AdoPropertyObject>(Get(pkProps, "Item", "OPTIMIZE"));
        OkVoid(Put(pkOpt, "Value", true));
        Assert.True(BoolVal(Get(pkOpt, "Value")));
        OkVoid(Put(pkOpt, "Value", false));
        Assert.False(BoolVal(Get(pkOpt, "Value")));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Put(As<AdoPropertyObject>(Get(pkProps, "Item", "KEYCOLUMN")), "Value", false)).Scode);
        AssertItemNotFound(Fail(Get(pkProps, "Item", 9)), "ADODB.Properties");
        AssertItemNotFound(Fail(Get(pkProps, "Item", "NoSuchFieldProp")), "ADODB.Properties");

        // Non-PK base column CustName: OPTIMIZE accepts True and False; non-Boolean put stays E_NOTIMPL.
        AdoPropertiesObject nameProps = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(cliFields, "Item", "CustName")), "Properties"));
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(nameProps, "Item", "KEYCOLUMN")), "Value")));
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(nameProps, "Item", "ISAUTOINCREMENT")), "Value")));
        AdoPropertyObject opt = As<AdoPropertyObject>(Get(nameProps, "Item", "optimize"));
        Assert.False(BoolVal(Get(opt, "Value")));
        OkVoid(Put(opt, "Value", true));
        Assert.True(BoolVal(Get(opt, "Value")));
        OkVoid(Put(opt, "Value", false));
        Assert.False(BoolVal(Get(opt, "Value")));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Put(opt, "Value", 1)).Scode);
        OkVoid(Method(rsCliBase, "Close"));

        // 2) Expression OPTIMIZE put on Client (3, 3, 3) stays E_NOTIMPL;
        //    constant, multi-column, PK expression, DISTINCT, and INNER JOIN now report exact ACE Field.Properties
        //    (evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-accdb 82ffda6a77.a1,
        //    field-props-client-accdb 2c3b6f3497.a1).
        AdoRecordsetObject rsExprOpt = CreateAdoRecordset();
        OkVoid(Put(rsExprOpt, "CursorLocation", 3));
        OkVoid(Method(rsExprOpt, "Open", "SELECT CustomerID, Balance * 2 AS DoubleBal FROM Customers ORDER BY CustomerID", cn, 3, 3, 1));
        AdoPropertiesObject exprFp = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsExprOpt, "Fields")), "Item", "DoubleBal")), "Properties"));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Put(As<AdoPropertyObject>(Get(exprFp, "Item", "OPTIMIZE")), "Value", true)).Scode);
        OkVoid(Method(rsExprOpt, "Close"));

        foreach ((int loc, int cur, int lck, int expectedCount) in new[] { (2, 1, 3, 5), (3, 3, 3, 9) })
        {
            // Constant expression: BASECOLUMNNAME=NULL, BASETABLENAME=NULL.
            AdoRecordsetObject rsConst = CreateAdoRecordset();
            OkVoid(Put(rsConst, "CursorLocation", loc));
            OkVoid(Method(rsConst, "Open", "SELECT 1 + 1 AS ConstVal FROM Customers", cn, cur, lck, 1));
            AdoPropertiesObject constFp = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsConst, "Fields")), "Item", 0)), "Properties"));
            Assert.Equal(expectedCount, IntVal(Get(constFp, "Count")));
            AssertNullVal(Get(As<AdoPropertyObject>(Get(constFp, "Item", "BASECOLUMNNAME")), "Value"));
            AssertNullVal(Get(As<AdoPropertyObject>(Get(constFp, "Item", "BASETABLENAME")), "Value"));
            OkVoid(Method(rsConst, "Close"));

            // Same-table multi-column expression: BASECOLUMNNAME=NULL; Server keeps BASETABLENAME="Customers", Client sets NULL.
            AdoRecordsetObject rsMulti = CreateAdoRecordset();
            OkVoid(Put(rsMulti, "CursorLocation", loc));
            OkVoid(Method(rsMulti, "Open", "SELECT CustName & CStr(Balance) AS Combined FROM Customers", cn, cur, lck, 1));
            AdoPropertiesObject multiFp = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsMulti, "Fields")), "Item", 0)), "Properties"));
            AssertNullVal(Get(As<AdoPropertyObject>(Get(multiFp, "Item", "BASECOLUMNNAME")), "Value"));
            if (loc == 2)
            {
                Assert.Equal("Customers", Str(Get(As<AdoPropertyObject>(Get(multiFp, "Item", "BASETABLENAME")), "Value")));
            }
            else
            {
                AssertNullVal(Get(As<AdoPropertyObject>(Get(multiFp, "Item", "BASETABLENAME")), "Value"));
            }
            OkVoid(Method(rsMulti, "Close"));

            // Single-column PK expression: propagates BASECOLUMNNAME/BASETABLENAME with ISAUTOINCREMENT=False (and KEYCOLUMN=True on client).
            AdoRecordsetObject rsPkExpr = CreateAdoRecordset();
            OkVoid(Put(rsPkExpr, "CursorLocation", loc));
            OkVoid(Method(rsPkExpr, "Open", "SELECT CustomerID + 1 AS NextId FROM Customers", cn, cur, lck, 1));
            AdoPropertiesObject pkExprFp = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsPkExpr, "Fields")), "Item", 0)), "Properties"));
            Assert.Equal("CustomerID", Str(Get(As<AdoPropertyObject>(Get(pkExprFp, "Item", "BASECOLUMNNAME")), "Value")));
            Assert.Equal("Customers", Str(Get(As<AdoPropertyObject>(Get(pkExprFp, "Item", "BASETABLENAME")), "Value")));
            Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(pkExprFp, "Item", "ISAUTOINCREMENT")), "Value")));
            if (loc == 3)
            {
                Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(pkExprFp, "Item", "KEYCOLUMN")), "Value")));
            }
            OkVoid(Method(rsPkExpr, "Close"));

            // DISTINCT and INNER JOIN expose base-table origin on both server and client.
            foreach (string shapeSql in new[]
            {
                "SELECT DISTINCT CustomerID FROM Customers",
                "SELECT a.CustomerID, b.CustName FROM Customers AS a INNER JOIN Customers AS b ON a.CustomerID = b.CustomerID",
            })
            {
                AdoRecordsetObject rsShape = CreateAdoRecordset();
                OkVoid(Put(rsShape, "CursorLocation", loc));
                OkVoid(Method(rsShape, "Open", shapeSql, cn, cur, lck, 1));
                AdoPropertiesObject shapeFp = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsShape, "Fields")), "Item", 0)), "Properties"));
                Assert.Equal(expectedCount, IntVal(Get(shapeFp, "Count")));
                Assert.Equal("CustomerID", Str(Get(As<AdoPropertyObject>(Get(shapeFp, "Item", "BASECOLUMNNAME")), "Value")));
                Assert.Equal("Customers", Str(Get(As<AdoPropertyObject>(Get(shapeFp, "Item", "BASETABLENAME")), "Value")));
                OkVoid(Method(rsShape, "Close"));
            }
        }

        // 3) Out-of-range ordinal on Server Keyset Field.Properties and unknown BSTR miss on Server ForwardOnly Recordset.Properties
        //    both fail 0x800A0CC1 (IErrorInfo absent) (evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-accdb f1639a74eb.a1).
        AdoRecordsetObject rsSrv = CreateAdoRecordset();
        OkVoid(Put(rsSrv, "CursorLocation", 2));
        OkVoid(Method(rsSrv, "Open", "SELECT CustomerID FROM Customers", cn, 1, 3, 1));
        AdoPropertiesObject srvFp = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsSrv, "Fields")), "Item", 0)), "Properties"));
        AssertItemNotFound(Fail(Get(srvFp, "Item", 5)), "ADODB.Properties");
        OkVoid(Method(rsSrv, "Close"));

        AdoRecordsetObject rsFwd = CreateAdoRecordset();
        OkVoid(Put(rsFwd, "CursorLocation", 2));
        OkVoid(Method(rsFwd, "Open", "SELECT CustomerID FROM Customers", cn, 0, 1, 1));
        AdoPropertiesObject fwdRp = As<AdoPropertiesObject>(Get(rsFwd, "Properties"));
        AssertItemNotFound(Fail(Get(fwdRp, "Item", "NoSuchProp")), "ADODB.Properties");
        OkVoid(Method(rsFwd, "Close"));

        // 4) Composite PK and non-PK unique index tables report exact per-base-table KEYCOLUMN
        //    (evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-accdb f1639a74eb.a1).
        OkVoid(Method(cn, "Execute", "CREATE TABLE CompPk (A LONG, B LONG, CONSTRAINT PK_Comp PRIMARY KEY (A, B))", Missing, 129));
        OkVoid(Method(cn, "Execute", "CREATE TABLE UniqNonPk (ID COUNTER PRIMARY KEY, Code TEXT(20) CONSTRAINT UQ_Code UNIQUE)", Missing, 129));
        {
            AdoRecordsetObject rsComp = CreateAdoRecordset();
            OkVoid(Put(rsComp, "CursorLocation", 3));
            OkVoid(Method(rsComp, "Open", "SELECT A, B FROM CompPk", cn, 3, 3, 1));
            AdoFieldsObject compFields = As<AdoFieldsObject>(Get(rsComp, "Fields"));
            Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(compFields, "Item", 0)), "Properties")), "Item", "KEYCOLUMN")), "Value")));
            Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(compFields, "Item", 1)), "Properties")), "Item", "KEYCOLUMN")), "Value")));
            OkVoid(Method(rsComp, "Close"));

            AdoRecordsetObject rsUniq = CreateAdoRecordset();
            OkVoid(Put(rsUniq, "CursorLocation", 3));
            OkVoid(Method(rsUniq, "Open", "SELECT ID, Code FROM UniqNonPk", cn, 3, 3, 1));
            AdoFieldsObject uniqFields = As<AdoFieldsObject>(Get(rsUniq, "Fields"));
            // When both PK (ID) and non-PK UNIQUE (Code) are projected, PK wins.
            Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(uniqFields, "Item", 0)), "Properties")), "Item", "KEYCOLUMN")), "Value")));
            Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(uniqFields, "Item", 1)), "Properties")), "Item", "KEYCOLUMN")), "Value")));
            OkVoid(Method(rsUniq, "Close"));
        }

        OkVoid(Method(cn, "Close"));
    }

    private void AssertBoolProperty(AdoPropertiesObject props, string name, int expectedType, int expectedAttr, bool expectedValue)
    {
        AdoPropertyObject p = As<AdoPropertyObject>(Get(props, "Item", name));
        Assert.Equal(expectedType, IntVal(Get(p, "Type")));
        Assert.Equal(expectedAttr, IntVal(Get(p, "Attributes")));
        Assert.Equal(expectedValue, BoolVal(Get(p, "Value")));
    }

    private void AssertFieldPropString(AdoPropertiesObject fp, int ordinal, string expectedName, int expectedType, int expectedAttr, string expectedValue)
    {
        AdoPropertyObject p = As<AdoPropertyObject>(Get(fp, "Item", ordinal));
        Assert.Equal(expectedName, Str(Get(p, "Name")));
        Assert.Equal(expectedType, IntVal(Get(p, "Type")));
        Assert.Equal(expectedAttr, IntVal(Get(p, "Attributes")));
        Assert.Equal(expectedValue, Str(Get(p, "Value")));
    }

    private void AssertFieldPropBool(AdoPropertiesObject fp, int ordinal, string expectedName, int expectedType, int expectedAttr, bool expectedValue)
    {
        AdoPropertyObject p = As<AdoPropertyObject>(Get(fp, "Item", ordinal));
        Assert.Equal(expectedName, Str(Get(p, "Name")));
        Assert.Equal(expectedType, IntVal(Get(p, "Type")));
        Assert.Equal(expectedAttr, IntVal(Get(p, "Attributes")));
        Assert.Equal(expectedValue, BoolVal(Get(p, "Value")));
    }

    private void AssertFieldPropInt(AdoPropertiesObject fp, int ordinal, string expectedName, int expectedType, int expectedAttr, int expectedValue)
    {
        AdoPropertyObject p = As<AdoPropertyObject>(Get(fp, "Item", ordinal));
        Assert.Equal(expectedName, Str(Get(p, "Name")));
        Assert.Equal(expectedType, IntVal(Get(p, "Type")));
        Assert.Equal(expectedAttr, IntVal(Get(p, "Attributes")));
        Assert.Equal(expectedValue, IntVal(Get(p, "Value")));
    }

    private void AssertFieldPropNull(AdoPropertiesObject fp, int ordinal, string expectedName, int expectedType, int expectedAttr)
    {
        AdoPropertyObject p = As<AdoPropertyObject>(Get(fp, "Item", ordinal));
        Assert.Equal(expectedName, Str(Get(p, "Name")));
        Assert.Equal(expectedType, IntVal(Get(p, "Type")));
        Assert.Equal(expectedAttr, IntVal(Get(p, "Attributes")));
        AssertNullVal(Get(p, "Value"));
    }

    private static void AssertItemNotFound(Failure f, string expectedSource)
    {
        Assert.Equal(unchecked((int)0x800A0CC1), f.Scode);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(ItemNotFoundDescription, f.Description);
        Assert.Equal(ItemNotFoundHelpContext, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }
}
