using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoParameterObject = CalcDb.Com.Ado.ParameterObject;
using AdoParametersObject = CalcDb.Com.Ado.ParametersObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 138 Track 1 (<c>R-ADO-1</c>, <c>BUG-HRV-114</c>, <c>BUG-HRV-116</c>, <c>BUG-SMP-079</c>):
/// replays every call and assertion of
/// <c>evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb/r-q82-ready-gate.ado-aggregate-metadata-and-advarchar-param-accdb.8045641c6c.a1.json</c>
/// and
/// <c>evidence/r-q82-ready-gate/ado-filter-affected-records-after-updatebatch-accdb/r-q82-ready-gate.ado-filter-affected-records-after-updatebatch-accdb.11045743cd.a1.json</c>,
/// plus boundary and refusal checks for unrecorded aggregate types, string parameter shapes, and cancelled-delete
/// <c>adFilterAffectedRecords</c>.
/// </summary>
public sealed unsafe class Wave138AdoAggVarCharAffectedTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int HResultParamImproperlyDefined = unchecked((int)0x800A0E7C);
    private const int HResultParamNotOptional = unchecked((int)0x80040E10);
    private const string ParamImproperlyDefinedDescription = "Parameter object is improperly defined. Inconsistent or incomplete information was provided.";
    private const int ParamImproperlyDefinedHelpContext = 1240657;
    private const string MissingParamDescription = "No value given for one or more required parameters.";

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w138-ado-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1380, Standalone: true, 0, 0, 0, 0, 0));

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

    private AdoCommandObject CreateAdoCommand()
    {
        nint ptr;
        Assert.Equal(0, AdoCommandObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoCommandObject obj = ComObject.Recover<AdoCommandObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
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

    private CallResult PutRef(DispatchObject target, string name, ComObject value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPutRef), [Arg(value)]);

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

    private static int Int32Val(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I4, v.Type);
        int val = unchecked((int)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static byte ByteVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.UI1, v.Type);
        byte val = unchecked((byte)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static bool BoolVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bool, v.Type);
        bool val = unchecked((short)v.Int64) != 0;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static double DoubleVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.R8, v.Type);
        double val = v.Double;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static decimal CurrencyVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Currency, v.Type);
        decimal val = decimal.FromOACurrency(v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private ConnectionObject OpenAceConnection(string path)
    {
        ConnectionObject cn = CreateAdoConnection();
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", path));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private string CreateMetricsDatabase(string fileName)
    {
        string path = Path.Combine(_dir, fileName);
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        OkVoid(Method(db, "Execute",
            "CREATE TABLE Metrics (ID LONG CONSTRAINT PK_Metrics PRIMARY KEY, Grp TEXT(10), DblVal DOUBLE, CurVal CURRENCY, LngVal LONG, NameCol TEXT(20))",
            DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Metrics (ID, Grp, DblVal, CurVal, LngVal, NameCol) VALUES (1, 'A', 10.5, 100.25, 10, 'Alpha')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Metrics (ID, Grp, DblVal, CurVal, LngVal, NameCol) VALUES (2, 'A', 20.5, 200.75, 20, 'Beta')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Metrics (ID, Grp, DblVal, CurVal, LngVal, NameCol) VALUES (3, 'B', 30.0, 300.50, 30, 'Alpha')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Metrics (ID, Grp, DblVal, CurVal, LngVal, NameCol) VALUES (4, 'B', 50.0, 400.00, 40, 'Gamma')", DbFailOnError));
        OkVoid(Method(db, "Close"));
        return path;
    }

    private string CreateCustomersDatabase(string fileName)
    {
        string path = Path.Combine(_dir, fileName);
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        OkVoid(Method(db, "Execute",
            "CREATE TABLE Customers (ID LONG CONSTRAINT PK_Customers PRIMARY KEY, Name TEXT(30), City TEXT(30))",
            DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Customers (ID, Name, City) VALUES (1, 'Alice', 'Paris')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Customers (ID, Name, City) VALUES (2, 'Bob', 'London')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Customers (ID, Name, City) VALUES (3, 'Carol', 'Berlin')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Customers (ID, Name, City) VALUES (4, 'Dave', 'Madrid')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Customers (ID, Name, City) VALUES (5, 'Eve', 'Vienna')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Customers (ID, Name, City) VALUES (6, 'Frank', 'Lisbon')", DbFailOnError));
        OkVoid(Method(db, "Close"));
        return path;
    }

    private void AssertFieldMeta(
        AdoFieldObject f,
        string expectedName,
        int expectedType,
        int expectedDefinedSize,
        byte expectedPrecision,
        byte expectedNumericScale,
        int expectedAttributes)
    {
        Assert.Equal(expectedName, Str(Get(f, "Name")));
        Assert.Equal(expectedType, Int32Val(Get(f, "Type")));
        Assert.Equal(expectedDefinedSize, Int32Val(Get(f, "DefinedSize")));
        Assert.Equal(expectedPrecision, ByteVal(Get(f, "Precision")));
        Assert.Equal(expectedNumericScale, ByteVal(Get(f, "NumericScale")));
        Assert.Equal(expectedAttributes, Int32Val(Get(f, "Attributes")));
    }

    [Fact]
    public void Rq82_BugHrv114_and_BugHrv116_full_replay_8045641c6c_a1()
    {
        string path = CreateMetricsDatabase("q82-ado-agg-param.accdb");
        ConnectionObject cn = OpenAceConnection(path);

        const string ungroupedSql =
            "SELECT Min(DblVal) AS MnD, Max(DblVal) AS MxD, StDev(DblVal) AS SdD, Var(DblVal) AS VrD, StDevP(DblVal) AS SdpD, VarP(DblVal) AS VrpD, Min(CurVal) AS MnC, Max(LngVal) AS MxL FROM Metrics";
        const string groupedSql =
            "SELECT Grp, Min(DblVal) AS MnD, Max(DblVal) AS MxD, StDev(DblVal) AS SdD, Var(DblVal) AS VrD FROM Metrics GROUP BY Grp ORDER BY Grp";

        // Part A1: Ungrouped aggregates on Server Keyset (2, 1, 3) (calls 20-27) and Client Static (3, 3, 1) (calls 28-35).
        foreach ((int cursorLocation, int cursorType, int lockType) in new[] { (2, 1, 3), (3, 3, 1) })
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", cursorLocation));
            OkVoid(Method(rs, "Open", ungroupedSql, cn, cursorType, lockType, 1));
            AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs, "Fields"));
            Assert.Equal(8, Int32Val(Get(fs, "Count")));

            AdoFieldObject f0 = As<AdoFieldObject>(Get(fs, "Item", 0));
            AssertFieldMeta(f0, "MnD", 5, 8, 15, 255, 122);
            Assert.Equal(10.5, DoubleVal(Get(f0, "Value")), 12);

            AdoFieldObject f1 = As<AdoFieldObject>(Get(fs, "Item", 1));
            AssertFieldMeta(f1, "MxD", 5, 8, 15, 255, 122);
            Assert.Equal(50.0, DoubleVal(Get(f1, "Value")), 12);

            AdoFieldObject f2 = As<AdoFieldObject>(Get(fs, "Item", 2));
            AssertFieldMeta(f2, "SdD", 5, 8, 15, 255, 114);
            Assert.Equal(16.83498341747525, DoubleVal(Get(f2, "Value")), 12);

            AdoFieldObject f3 = As<AdoFieldObject>(Get(fs, "Item", 3));
            AssertFieldMeta(f3, "VrD", 5, 8, 15, 255, 114);
            Assert.Equal(283.4166666666667, DoubleVal(Get(f3, "Value")), 12);

            AdoFieldObject f4 = As<AdoFieldObject>(Get(fs, "Item", 4));
            AssertFieldMeta(f4, "SdpD", 5, 8, 15, 255, 114);
            Assert.Equal(14.579523311823333, DoubleVal(Get(f4, "Value")), 12);

            AdoFieldObject f5 = As<AdoFieldObject>(Get(fs, "Item", 5));
            AssertFieldMeta(f5, "VrpD", 5, 8, 15, 255, 114);
            Assert.Equal(212.5625, DoubleVal(Get(f5, "Value")), 12);

            AdoFieldObject f6 = As<AdoFieldObject>(Get(fs, "Item", 6));
            AssertFieldMeta(f6, "MnC", 6, 8, 19, 255, 122);
            Assert.Equal(100.25m, CurrencyVal(Get(f6, "Value")));

            AdoFieldObject f7 = As<AdoFieldObject>(Get(fs, "Item", 7));
            AssertFieldMeta(f7, "MxL", 3, 4, 10, 255, 122);
            Assert.Equal(40, Int32Val(Get(f7, "Value")));

            OkVoid(Method(rs, "Close"));
        }

        // Part A2: Grouped aggregates on Server Keyset (2, 1, 3) (calls 36-44) and Client Static (3, 3, 1) (calls 45-53).
        foreach ((int cursorLocation, int cursorType, int lockType) in new[] { (2, 1, 3), (3, 3, 1) })
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", cursorLocation));
            OkVoid(Method(rs, "Open", groupedSql, cn, cursorType, lockType, 1));
            AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs, "Fields"));
            Assert.Equal(5, Int32Val(Get(fs, "Count")));

            AssertFieldMeta(As<AdoFieldObject>(Get(fs, "Item", 0)), "Grp", 202, 10, 255, 255, 106);
            AssertFieldMeta(As<AdoFieldObject>(Get(fs, "Item", 1)), "MnD", 5, 8, 15, 255, 122);
            AssertFieldMeta(As<AdoFieldObject>(Get(fs, "Item", 2)), "MxD", 5, 8, 15, 255, 122);
            AssertFieldMeta(As<AdoFieldObject>(Get(fs, "Item", 3)), "SdD", 5, 8, 15, 255, 114);
            AssertFieldMeta(As<AdoFieldObject>(Get(fs, "Item", 4)), "VrD", 5, 8, 15, 255, 114);

            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal("A", Str(Get(As<AdoFieldObject>(Get(fs, "Item", 0)), "Value")));
            Assert.Equal(10.5, DoubleVal(Get(As<AdoFieldObject>(Get(fs, "Item", 1)), "Value")), 12);
            Assert.Equal(20.5, DoubleVal(Get(As<AdoFieldObject>(Get(fs, "Item", 2)), "Value")), 12);
            Assert.Equal(7.0710678118654755, DoubleVal(Get(As<AdoFieldObject>(Get(fs, "Item", 3)), "Value")), 12);
            Assert.Equal(50.0, DoubleVal(Get(As<AdoFieldObject>(Get(fs, "Item", 4)), "Value")), 12);
            OkVoid(Method(rs, "MoveNext"));

            Assert.False(BoolVal(Get(rs, "EOF")));
            Assert.Equal("B", Str(Get(As<AdoFieldObject>(Get(fs, "Item", 0)), "Value")));
            Assert.Equal(30.0, DoubleVal(Get(As<AdoFieldObject>(Get(fs, "Item", 1)), "Value")), 12);
            Assert.Equal(50.0, DoubleVal(Get(As<AdoFieldObject>(Get(fs, "Item", 2)), "Value")), 12);
            Assert.Equal(14.142135623730951, DoubleVal(Get(As<AdoFieldObject>(Get(fs, "Item", 3)), "Value")), 12);
            Assert.Equal(200.0, DoubleVal(Get(As<AdoFieldObject>(Get(fs, "Item", 4)), "Value")), 12);
            OkVoid(Method(rs, "MoveNext"));

            Assert.True(BoolVal(Get(rs, "EOF")));
            OkVoid(Method(rs, "Close"));
        }

        // Part B: CreateParameter + Parameters.Append + Command.Execute across adVarChar(200), adVarWChar(202),
        // adChar(129), adWChar(130) at Size=20, and adVarChar(200) at Size=-1 (calls 54-123).
        const string paramSql = "SELECT ID, NameCol FROM Metrics WHERE NameCol = ? ORDER BY ID";
        foreach ((int paramType, int size) in new[] { (200, 20), (202, 20), (129, 20), (130, 20), (200, -1) })
        {
            AdoCommandObject cmd = CreateAdoCommand();
            OkVoid(PutRef(cmd, "ActiveConnection", cn));
            OkVoid(Put(cmd, "CommandText", paramSql));
            OkVoid(Put(cmd, "CommandType", 1));
            AdoParameterObject p = As<AdoParameterObject>(Method(cmd, "CreateParameter", "p1", paramType, 1, size, "Alpha"));
            AdoParametersObject ps = As<AdoParametersObject>(Get(cmd, "Parameters"));
            OkVoid(Method(ps, "Append", p));
            AdoRecordsetObject r = As<AdoRecordsetObject>(Method(cmd, "Execute"));

            Assert.False(BoolVal(Get(r, "EOF")));
            AdoFieldsObject rfs = As<AdoFieldsObject>(Get(r, "Fields"));
            Assert.Equal(2, Int32Val(Get(rfs, "Count")));
            Assert.Equal(1, Int32Val(Get(As<AdoFieldObject>(Get(rfs, "Item", 0)), "Value")));
            Assert.Equal("Alpha", Str(Get(As<AdoFieldObject>(Get(rfs, "Item", 1)), "Value")));
            OkVoid(Method(r, "MoveNext"));

            Assert.False(BoolVal(Get(r, "EOF")));
            Assert.Equal(3, Int32Val(Get(As<AdoFieldObject>(Get(rfs, "Item", 0)), "Value")));
            Assert.Equal("Alpha", Str(Get(As<AdoFieldObject>(Get(rfs, "Item", 1)), "Value")));
            OkVoid(Method(r, "MoveNext"));

            Assert.True(BoolVal(Get(r, "EOF")));
            OkVoid(Method(r, "Close"));
        }

        // Part B negative: adVarChar(200) with Size=0 fails Append with 0x800A0E7C (ADODB.Parameters),
        // does not append the parameter, and subsequent Execute fails 0x80040E10 (calls 124-134).
        {
            AdoCommandObject cmd = CreateAdoCommand();
            OkVoid(PutRef(cmd, "ActiveConnection", cn));
            OkVoid(Put(cmd, "CommandText", paramSql));
            OkVoid(Put(cmd, "CommandType", 1));
            AdoParameterObject p = As<AdoParameterObject>(Method(cmd, "CreateParameter", "p1", 200, 1, 0, "Alpha"));
            AdoParametersObject ps = As<AdoParametersObject>(Get(cmd, "Parameters"));

            Failure appendFail = Fail(Method(ps, "Append", p));
            Assert.Equal(HResultParamImproperlyDefined, appendFail.Scode);
            Assert.Equal("ADODB.Parameters", appendFail.Source);
            Assert.Equal(ParamImproperlyDefinedDescription, appendFail.Description);
            Assert.Equal(ParamImproperlyDefinedHelpContext, appendFail.HelpContext);
            Assert.Equal(AdoTypes.Parameters.Iid, appendFail.ErrorInfoIid);
            Assert.Equal(0, Int32Val(Get(ps, "Count")));

            Failure execFail = Fail(Method(cmd, "Execute"));
            Assert.Equal(HResultParamNotOptional, execFail.Scode);
            Assert.Equal("Microsoft Access Database Engine", execFail.Source);
            Assert.Equal(MissingParamDescription, execFail.Description);
            Assert.Equal(5000000, execFail.HelpContext);
            Assert.Equal(AdoObject.IidCommand, execFail.ErrorInfoIid);
        }

        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void Rq82_BugSmp079_full_replay_11045743cd_a1()
    {
        string path = CreateCustomersDatabase("q82-ado-filter-affected.accdb");
        ConnectionObject cn = OpenAceConnection(path);

        AdoRecordsetObject rs = CreateAdoRecordset();
        OkVoid(Put(rs, "CursorLocation", 3));
        OkVoid(Method(rs, "Open", "SELECT ID, Name, City FROM Customers ORDER BY ID", cn, 3, 4, 1));
        AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldObject fId = As<AdoFieldObject>(Get(fs, "Item", "ID"));
        AdoFieldObject fName = As<AdoFieldObject>(Get(fs, "Item", "Name"));
        AdoFieldObject fCity = As<AdoFieldObject>(Get(fs, "Item", "City"));

        // Phase 1 (calls 33-54): modify ID=1 & ID=3 -> Filter=1 -> iterate to EOF -> UpdateBatch(2) -> Filter=2.
        Assert.Equal(1, Int32Val(Get(fId, "Value")));
        OkVoid(Put(fCity, "Value", "Nice"));
        OkVoid(Method(rs, "Update"));
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(3, Int32Val(Get(fId, "Value")));
        OkVoid(Put(fCity, "Value", "Bordeaux"));
        OkVoid(Method(rs, "Update"));

        OkVoid(Put(rs, "Filter", 1)); // adFilterPendingRecords
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.False(BoolVal(Get(rs, "EOF")));

        Assert.Equal(2, Int32Val(Get(rs, "Status")));
        Assert.Equal(1, Int32Val(Get(fId, "Value")));
        Assert.Equal("Alice", Str(Get(fName, "Value")));
        Assert.Equal("Nice", Str(Get(fCity, "Value")));
        OkVoid(Method(rs, "MoveNext"));

        Assert.False(BoolVal(Get(rs, "EOF")));
        Assert.Equal(2, Int32Val(Get(rs, "Status")));
        Assert.Equal(3, Int32Val(Get(fId, "Value")));
        Assert.Equal("Carol", Str(Get(fName, "Value")));
        Assert.Equal("Bordeaux", Str(Get(fCity, "Value")));
        OkVoid(Method(rs, "MoveNext"));
        Assert.True(BoolVal(Get(rs, "EOF")));

        // UpdateBatch(2) while still on Filter=1 keeps RecordCount=2, BOF=False, EOF=True (calls 46-49).
        OkVoid(Method(rs, "UpdateBatch", 2));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.True(BoolVal(Get(rs, "EOF")));

        // Filter=2 (adFilterAffectedRecords) surfaces ID=1 and ID=3 with Status=8 (calls 50-54).
        OkVoid(Put(rs, "Filter", 2));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.False(BoolVal(Get(rs, "EOF")));

        Assert.Equal(8, Int32Val(Get(rs, "Status")));
        Assert.Equal(1, Int32Val(Get(fId, "Value")));
        Assert.Equal("Alice", Str(Get(fName, "Value")));
        Assert.Equal("Nice", Str(Get(fCity, "Value")));
        OkVoid(Method(rs, "MoveNext"));

        Assert.False(BoolVal(Get(rs, "EOF")));
        Assert.Equal(8, Int32Val(Get(rs, "Status")));
        Assert.Equal(3, Int32Val(Get(fId, "Value")));
        Assert.Equal("Carol", Str(Get(fName, "Value")));
        Assert.Equal("Bordeaux", Str(Get(fCity, "Value")));
        OkVoid(Method(rs, "MoveNext"));
        Assert.True(BoolVal(Get(rs, "EOF")));

        // Phase 2 (calls 55-73): Filter=0 -> modify ID=2 + AddNew ID=7 -> UpdateBatch(3) -> Filter=2.
        OkVoid(Put(rs, "Filter", 0));
        Assert.Equal(6, Int32Val(Get(rs, "RecordCount")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.False(BoolVal(Get(rs, "EOF")));
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Val(Get(fId, "Value")));
        OkVoid(Put(fCity, "Value", "Lyon"));
        OkVoid(Method(rs, "Update"));

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fId, "Value", 7));
        OkVoid(Put(fName, "Value", "Grace"));
        OkVoid(Put(fCity, "Value", "Paris"));
        OkVoid(Method(rs, "Update"));

        OkVoid(Method(rs, "UpdateBatch", 3));
        OkVoid(Put(rs, "Filter", 2));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.False(BoolVal(Get(rs, "EOF")));

        Assert.Equal(8, Int32Val(Get(rs, "Status")));
        Assert.Equal(2, Int32Val(Get(fId, "Value")));
        Assert.Equal("Bob", Str(Get(fName, "Value")));
        Assert.Equal("Lyon", Str(Get(fCity, "Value")));
        OkVoid(Method(rs, "MoveNext"));

        Assert.False(BoolVal(Get(rs, "EOF")));
        Assert.Equal(8, Int32Val(Get(rs, "Status")));
        Assert.Equal(7, Int32Val(Get(fId, "Value")));
        Assert.Equal("Grace", Str(Get(fName, "Value")));
        Assert.Equal("Paris", Str(Get(fCity, "Value")));
        OkVoid(Method(rs, "MoveNext"));
        Assert.True(BoolVal(Get(rs, "EOF")));

        // Phase 3 (calls 74-86): Filter=0 -> modify ID=4 ("Rome") -> CancelBatch(3) -> Filter=2 shows ID=4 restored ("Madrid", Status=8).
        OkVoid(Put(rs, "Filter", 0));
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(4, Int32Val(Get(fId, "Value")));
        OkVoid(Put(fCity, "Value", "Rome"));
        OkVoid(Method(rs, "Update"));

        OkVoid(Method(rs, "CancelBatch", 3));
        OkVoid(Put(rs, "Filter", 2));
        Assert.Equal(1, Int32Val(Get(rs, "RecordCount")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.False(BoolVal(Get(rs, "EOF")));

        Assert.Equal(8, Int32Val(Get(rs, "Status")));
        Assert.Equal(4, Int32Val(Get(fId, "Value")));
        Assert.Equal("Dave", Str(Get(fName, "Value")));
        Assert.Equal("Madrid", Str(Get(fCity, "Value")));
        OkVoid(Method(rs, "MoveNext"));
        Assert.True(BoolVal(Get(rs, "EOF")));

        OkVoid(Method(rs, "Close"));
        OkVoid(Method(cn, "Close"));

        // Verify persisted database rows on a fresh read-only connection.
        ConnectionObject cnCheck = OpenAceConnection(path);
        AdoRecordsetObject rsCheck = CreateAdoRecordset();
        OkVoid(Put(rsCheck, "CursorLocation", 3));
        OkVoid(Method(rsCheck, "Open", "SELECT ID, Name, City FROM Customers ORDER BY ID", cnCheck, 3, 1, 1));
        AdoFieldsObject chkFields = As<AdoFieldsObject>(Get(rsCheck, "Fields"));
        Assert.Equal(7, Int32Val(Get(rsCheck, "RecordCount")));
        (int Id, string Name, string City)[] expected =
        [
            (1, "Alice", "Nice"),
            (2, "Bob", "Lyon"),
            (3, "Carol", "Bordeaux"),
            (4, "Dave", "Madrid"),
            (5, "Eve", "Vienna"),
            (6, "Frank", "Lisbon"),
            (7, "Grace", "Paris"),
        ];
        foreach ((int id, string name, string city) in expected)
        {
            Assert.False(BoolVal(Get(rsCheck, "EOF")));
            Assert.Equal(id, Int32Val(Get(As<AdoFieldObject>(Get(chkFields, "Item", 0)), "Value")));
            Assert.Equal(name, Str(Get(As<AdoFieldObject>(Get(chkFields, "Item", 1)), "Value")));
            Assert.Equal(city, Str(Get(As<AdoFieldObject>(Get(chkFields, "Item", 2)), "Value")));
            OkVoid(Method(rsCheck, "MoveNext"));
        }
        Assert.True(BoolVal(Get(rsCheck, "EOF")));
        OkVoid(Method(rsCheck, "Close"));
        OkVoid(Method(cnCheck, "Close"));
    }

    [Fact]
    public void Unrecorded_aggregate_metadata_string_param_edges_and_affected_filter_boundaries_refuse_honestly()
    {
        string metricsPath = CreateMetricsDatabase("q82-boundaries.accdb");
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", metricsPath));
        OkVoid(Method(db, "Execute", "CREATE TABLE Extra (ID LONG PRIMARY KEY, ShortVal SHORT, CurVal CURRENCY)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Extra VALUES (1, 12, 10.5)", DbFailOnError));
        OkVoid(Method(db, "Close"));

        ConnectionObject cn = OpenAceConnection(metricsPath);

        // 1. Unrecorded aggregate/type pairs remain refused by name (NotModelled.AdoAggregateFieldMetadata),
        // including Max(Currency) which is not probed in 8045641c6c.a1.
        foreach (string sql in new[]
        {
            "SELECT Min(ShortVal) AS MnS FROM Extra",
            "SELECT Max(CurVal) AS MxC FROM Metrics",
            "SELECT First(DblVal) AS FstD FROM Metrics",
            "SELECT Avg(CurVal) AS AvgC FROM Extra",
        })
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", 2));
            OkVoid(Method(rs, "Open", sql, cn, 1, 3, 1));
            AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs, "Fields"));
            AdoFieldObject f = As<AdoFieldObject>(Get(fs, "Item", 0));
            Failure metaFail = Fail(Get(f, "Type"));
            Assert.Equal(HResults.E_NOTIMPL, metaFail.Scode);
            Assert.StartsWith("NotModelled.AdoAggregateFieldMetadata", metaFail.Description, StringComparison.Ordinal);
            OkVoid(Method(rs, "Close"));
        }

        // 2. Unrecorded string parameter shapes refuse honestly (and oversize adVarChar fails 0x800A0D5D).
        {
            AdoCommandObject cmd = CreateAdoCommand();
            OkVoid(PutRef(cmd, "ActiveConnection", cn));
            OkVoid(Put(cmd, "CommandText", "SELECT ID FROM Metrics WHERE NameCol = ?"));
            OkVoid(Put(cmd, "CommandType", 1));
            AdoParametersObject ps = As<AdoParametersObject>(Get(cmd, "Parameters"));

            // adLongVarChar (201) not recorded -> E_NOTIMPL on CreateParameter with value.
            Failure f201 = Fail(Method(cmd, "CreateParameter", "p201", 201, 1, 20, "Alpha"));
            Assert.Equal(HResults.E_NOTIMPL, f201.Scode);

            // Oversize adChar(129)/adWChar(130)/adVarChar(200) against positive Size is not recorded -> E_NOTIMPL.
            foreach (int t in new[] { 129, 130, 200 })
            {
                Failure fOver = Fail(Method(cmd, "CreateParameter", "pOver", t, 1, 3, "Alpha"));
                Assert.Equal(HResults.E_NOTIMPL, fOver.Scode);
            }

            // adChar (129) / adWChar (130) with Size=0 or Size=-1, and adVarChar (200) with Size=-2 -> E_NOTIMPL on Append.
            foreach ((int t, int sz) in new[] { (129, 0), (130, 0), (129, -1), (130, -1), (200, -2) })
            {
                AdoParameterObject p = As<AdoParameterObject>(Method(cmd, "CreateParameter", "p", t, 1, sz, "Alpha"));
                Failure appFail = Fail(Method(ps, "Append", p));
                Assert.Equal(HResults.E_NOTIMPL, appFail.Scode);
            }
        }

        OkVoid(Method(cn, "Close"));

        // 3. adFilterAffectedRecords boundaries: empty before batch, CancelUpdate does not populate,
        // CancelBatch(1) populates for modified rows while CancelBatch(2) stays refused, and Delete -> CancelBatch -> Filter=2 refuses by name.
        string custPath = CreateCustomersDatabase("q82-affected-boundaries.accdb");
        ConnectionObject cnC = OpenAceConnection(custPath);
        AdoRecordsetObject rsC = CreateAdoRecordset();
        OkVoid(Put(rsC, "CursorLocation", 3));
        OkVoid(Method(rsC, "Open", "SELECT ID, Name, City FROM Customers ORDER BY ID", cnC, 3, 4, 1));
        AdoFieldsObject fsC = As<AdoFieldsObject>(Get(rsC, "Fields"));
        AdoFieldObject fIdC = As<AdoFieldObject>(Get(fsC, "Item", "ID"));
        AdoFieldObject fCityC = As<AdoFieldObject>(Get(fsC, "Item", "City"));

        // Empty before any UpdateBatch/CancelBatch.
        OkVoid(Put(rsC, "Filter", 2));
        Assert.Equal(0, Int32Val(Get(rsC, "RecordCount")));
        Assert.True(BoolVal(Get(rsC, "BOF")));
        Assert.True(BoolVal(Get(rsC, "EOF")));
        OkVoid(Put(rsC, "Filter", 0));

        // CancelUpdate does not populate Filter=2.
        OkVoid(Put(fCityC, "Value", "TempCity"));
        OkVoid(Method(rsC, "CancelUpdate"));
        OkVoid(Put(rsC, "Filter", 2));
        Assert.Equal(0, Int32Val(Get(rsC, "RecordCount")));
        OkVoid(Put(rsC, "Filter", 0));

        // CancelBatch(1) on a Modified row followed immediately by Filter=2 surfaces the reverted row
        // (evidence/r-q93-ready-gate/ado-batch-edits-kept-pages-discriminator-accdb 1c60aa37fc.a1 calls 68-72);
        // CancelBatch(2) followed immediately by Filter=2 stays refused by name.
        OkVoid(Put(fCityC, "Value", "Changed1"));
        OkVoid(Method(rsC, "Update"));
        OkVoid(Method(rsC, "CancelBatch", 1));
        OkVoid(Put(rsC, "Filter", 2));
        Assert.Equal(1, Int32Val(Get(rsC, "RecordCount")));
        Assert.Equal(8, Int32Val(Get(rsC, "Status")));
        OkVoid(Put(rsC, "Filter", 0));

        OkVoid(Put(fCityC, "Value", "ChangedA"));
        OkVoid(Method(rsC, "Update"));
        OkVoid(Method(rsC, "MoveNext"));
        OkVoid(Put(fCityC, "Value", "ChangedB"));
        OkVoid(Method(rsC, "Update"));
        OkVoid(Put(rsC, "Filter", 1));
        OkVoid(Method(rsC, "CancelBatch", 2));
        Failure cb2Fail = Fail(Put(rsC, "Filter", 2));
        Assert.Equal(HResults.E_NOTIMPL, cb2Fail.Scode);
        Assert.StartsWith("NotModelled.AdoFilterAffectedCancelBatchScope", cb2Fail.Description, StringComparison.Ordinal);
        OkVoid(Put(rsC, "Filter", 0));

        // AddNew -> CancelBatch(3) -> Filter=2 refuses honestly by name, and Filter=0 resets it.
        OkVoid(Method(rsC, "AddNew"));
        OkVoid(Put(fIdC, "Value", 99));
        OkVoid(Put(fCityC, "Value", "Tmp"));
        OkVoid(Method(rsC, "Update"));
        OkVoid(Method(rsC, "CancelBatch", 3));
        Failure newAffFail = Fail(Put(rsC, "Filter", 2));
        Assert.Equal(HResults.E_NOTIMPL, newAffFail.Scode);
        Assert.StartsWith("NotModelled.AdoFilterAffectedCancelledNew", newAffFail.Description, StringComparison.Ordinal);
        OkVoid(Put(rsC, "Filter", 0));

        // Delete -> CancelBatch(3) -> Filter=2 refuses honestly by name, and Filter=0 resets it.
        OkVoid(Method(rsC, "Delete"));
        OkVoid(Method(rsC, "CancelBatch", 3));
        Failure delAffFail = Fail(Put(rsC, "Filter", 2));
        Assert.Equal(HResults.E_NOTIMPL, delAffFail.Scode);
        Assert.StartsWith("NotModelled.AdoFilterAffectedCancelledDelete", delAffFail.Description, StringComparison.Ordinal);

        OkVoid(Put(rsC, "Filter", 0));
        OkVoid(Put(rsC, "Filter", 2));
        Assert.Equal(0, Int32Val(Get(rsC, "RecordCount")));

        OkVoid(Method(rsC, "Close"));
        OkVoid(Method(cnC, "Close"));
    }
}
