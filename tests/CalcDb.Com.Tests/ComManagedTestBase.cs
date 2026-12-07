using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Shared managed COM dispatch, lifecycle, fixture, and assertion base for in-process DAO/ADO
/// COM tests (Carbon REFACTOR-006), avoiding per-test-class COM dispatch boilerplate.
/// </summary>
public abstract unsafe class ComManagedTestBase : IDisposable
{
    protected const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    protected const string AceProvider = "Microsoft.ACE.OLEDB.12.0";
    protected const string AceErrorSource = "Microsoft Access Database Engine";
    protected const int DbVersion40 = 64;
    protected const int DbVersion120 = 128;
    protected const int DbOpenTable = 1;
    protected const int DbOpenDynaset = 2;
    protected const int DbOpenSnapshot = 4;

    private static int s_nextHost = 0x0A65_0000;

    protected HostBinding DaoBinding { get; } = new(unchecked((uint)Interlocked.Increment(ref s_nextHost)), Standalone: true, 0, 0, 0, 0, 0);
    protected HostBinding AdoBinding { get; } = new(unchecked((uint)Interlocked.Increment(ref s_nextHost)), Standalone: true, 0, 0, 0, 0, 0);

    private readonly List<string> _tempDirs = [];
    private readonly List<string> _tempFiles = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _connections = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _engine;

    protected sealed class MissingMarker { public static readonly MissingMarker Instance = new(); }
    protected sealed class EmptyMarker { public static readonly EmptyMarker Instance = new(); }
    protected sealed class DbNullMarker { public static readonly DbNullMarker Instance = new(); }

    protected static MissingMarker Missing() => MissingMarker.Instance;
    protected static EmptyMarker Empty() => EmptyMarker.Instance;
    protected static DbNullMarker DbNull() => DbNullMarker.Instance;

    public virtual void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _connections.Count - 1; i >= 0; i--)
        {
            CallResult stateRes = Get(_connections[i], "State");
            if (stateRes.Failure is null)
            {
                int state = Int32Value(stateRes);
                if (state != 0)
                {
                    _ = Method(_connections[i], "Close");
                }
            }
        }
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
            else if (v->Vt == (ushort)(VarType.Array | VarType.UI1) && v->Pointer != 0)
            {
                _ = SafeArrayDestroy(v->Pointer);
            }
            else if ((v->Vt & (ushort)VarType.ByRef) != 0 && v->Pointer != 0)
            {
                if (v->Vt == (ushort)(VarType.ByRef | VarType.Bstr))
                {
                    nint bstr = *(nint*)v->Pointer;
                    if (bstr != 0)
                    {
                        Marshal.FreeBSTR(bstr);
                    }
                }
                NativeMemory.Free((void*)v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        foreach (string file in _tempFiles)
        {
            try { File.Delete(file); } catch { }
        }
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch { }
        }
        GC.SuppressFinalize(this);
    }

    protected string CreateTempDir(string prefix = "calcdb-w65-")
    {
        string dir = Directory.CreateTempSubdirectory(prefix).FullName;
        _tempDirs.Add(dir);
        return dir;
    }

    protected string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w65-{Guid.NewGuid():N}{extension}");
        _tempFiles.Add(path);
        return path;
    }

    protected string CopyFixture(string sha256, string extension)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string path = TempPath(extension);
        File.WriteAllBytes(path, store.ReadAll(sha256));
        return path;
    }

    internal DBEngineObject CreateDaoEngine(bool fresh = false)
    {
        if (!fresh && _engine is not null)
        {
            return _engine;
        }
        var state = new EngineState(fresh
            ? new HostBinding(unchecked((uint)Interlocked.Increment(ref s_nextHost)), Standalone: true, 0, 0, 0, 0, 0)
            : DaoBinding);
        nint engPtr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(state.Binding, 0, NativeRoute.IidIDispatch, &engPtr));
        _held.Add(engPtr);
        DBEngineObject eng = ComObject.Recover<DBEngineObject>(engPtr);
        if (!fresh)
        {
            _engine = eng;
        }
        return eng;
    }

    internal DatabaseObject OpenDaoPath(string path, bool exclusive = false, bool readOnly = false, DBEngineObject? engine = null)
    {
        DBEngineObject eng = engine ?? CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, exclusive, readOnly)));
        _databases.Add(db);
        return db;
    }

    internal DatabaseObject CreateDaoDatabase(string path, int options = DbVersion120, string locale = DbLangGeneral, DBEngineObject? engine = null)
    {
        DBEngineObject eng = engine ?? CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, locale, options)));
        _databases.Add(db);
        return db;
    }

    internal AdoConnectionObject CreateAdoConnection()
    {
        var binding = new HostBinding(unchecked((uint)Interlocked.Increment(ref s_nextHost)), Standalone: true, 0, 0, 0, 0, 0);
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        _connections.Add(cn);
        return cn;
    }

    internal AdoConnectionObject OpenAceConnection(string path, int? mode = null)
    {
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        if (mode is { } m)
        {
            Ok(Put(cn, "Mode", m));
        }
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Item(props, "Data Source");
        Ok(Put(ds, "Value", path));
        Ok(Method(cn, "Open"));
        return cn;
    }

    internal AdoCommandObject CreateAdoCommand()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoCommandObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoCommandObject>(ptr);
    }

    internal AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }

    protected DispatchObject Item(DispatchObject collection, object key) =>
        Recover<DispatchObject>(Ok(Get(collection, "Item", key)));

    protected CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    protected CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    protected CallResult Put(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyPut, args);

    protected CallResult PutRef(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyPutRef, args);

    protected CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is not null)
            {
                cells[i] = AllocArg(args[i]);
            }
        }
        return target.Run(decl, cells);
    }

    protected nint AllocArg(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
            case EmptyMarker:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case DbNullMarker:
                cell->Vt = (ushort)VarType.Null;
                break;
            case MissingMarker:
                cell->Vt = (ushort)VarType.Error;
                cell->Int64 = unchecked((int)0x80020004);
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case short s:
                cell->Vt = (ushort)VarType.I2;
                cell->Int64 = s;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case long l:
                cell->Vt = (ushort)VarType.I8;
                cell->Int64 = l;
                break;
            case double d:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = d;
                break;
            case byte[] bytes:
                cell->Vt = (ushort)(VarType.Array | VarType.UI1);
                cell->Pointer = AllocSafeArrayBytes(bytes);
                break;
            case ComObject obj:
                cell->Vt = (ushort)VarType.Dispatch;
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                cell->Pointer = disp;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    protected T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    protected static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    protected static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    protected static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    protected static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    protected static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    protected static double DoubleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R8, (VarType)v.Vt);
        double val = v.Double;
        result.ReleaseUntaken();
        return val;
    }

    protected static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = unchecked((short)v.Int64) != 0;
        result.ReleaseUntaken();
        return val;
    }

    protected static bool IsNullValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        bool isNull = (VarType)v.Vt == VarType.Null;
        result.ReleaseUntaken();
        return isNull;
    }

    protected static object? VariantScalar(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        object? value = (VarType)v.Vt switch
        {
            VarType.Empty => null,
            VarType.Null => DBNull.Value,
            VarType.I2 => unchecked((short)v.Int64),
            VarType.I4 => unchecked((int)v.Int64),
            VarType.UI4 => unchecked((uint)v.Int64),
            VarType.I8 => v.Int64,
            VarType.R8 => v.Double,
            VarType.Date => DateTime.FromOADate(v.Double),
            VarType.Decimal => OwnedVariant.ReadDecimal(v),
            VarType.Bool => unchecked((short)v.Int64) != 0,
            VarType.Bstr => v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer),
            VarType.Array | VarType.UI1 => v.Pointer,
            _ => throw new NotSupportedException($"Variant Vt={v.Vt}"),
        };
        result.ReleaseUntaken();
        return value;
    }

    protected List<string> EnumerateNames(DispatchObject collection)
    {
        List<string> names = [];
        foreach (DispatchObject obj in EnumerateDispatches(collection))
        {
            names.Add(TextValue(Ok(Get(obj, "Name"))));
        }
        return names;
    }

    protected List<DispatchObject> EnumerateDispatches(DispatchObject collection)
    {
        MemberDecl decl = collection.Declaration.Member("_NewEnum", InvokeKind.Method);
        CallResult res = Ok(collection.Run(decl, []));
        NativeVariant v = res.HasScalar ? res.Scalar : *res.Value!.Pointer;
        Assert.True((VarType)v.Vt is VarType.Dispatch or VarType.Unknown);
        Guid iidEnum = new("00020404-0000-0000-C000-000000000046");
        nint enumPtr = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)v.Pointer)[0])(v.Pointer, &iidEnum, &enumPtr);
        res.ReleaseUntaken();
        Assert.Equal(HResults.S_OK, hr);
        Assert.NotEqual((nint)0, enumPtr);
        try
        {
            List<DispatchObject> items = [];
            while (true)
            {
                NativeVariant item = default;
                uint fetched = 0;
                int nextHr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)enumPtr)[3])(enumPtr, 1, &item, &fetched);
                Assert.True(nextHr is HResults.S_OK or HResults.S_FALSE, $"IEnumVARIANT.Next failed: 0x{nextHr:X8}");
                if (fetched == 0)
                {
                    break;
                }
                Assert.Equal((ushort)VarType.Dispatch, item.Vt);
                items.Add(ComObject.Recover<DispatchObject>(item.Pointer));
                _held.Add(item.Pointer);
            }
            return items;
        }
        finally
        {
            Marshal.Release(enumPtr);
        }
    }

    protected static void AssertDaoError(CallResult result, int number)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(number, f.Number);
    }

    internal List<Dictionary<string, object?>> ReadAdoRows(AdoRecordsetObject rs)
    {
        List<Dictionary<string, object?>> rows = [];
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        int count = Int32Value(Ok(Get(fields, "Count")));
        List<(string Name, DispatchObject Field)> cols = new(count);
        for (int i = 0; i < count; i++)
        {
            DispatchObject f = Item(fields, i);
            cols.Add((TextValue(Ok(Get(f, "Name"))), f));
        }
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach ((string name, DispatchObject field) in cols)
            {
                row[name] = VariantScalar(Ok(Get(field, "Value")));
            }
            rows.Add(row);
            Ok(Method(rs, "MoveNext"));
        }
        return rows;
    }

    private static nint AllocSafeArrayBytes(byte[] bytes)
    {
        nint psa = SafeArrayCreateVector((ushort)VarType.UI1, 0, (uint)bytes.Length);
        Assert.NotEqual((nint)0, psa);
        if (bytes.Length > 0)
        {
            void* data = null;
            Assert.Equal(HResults.S_OK, SafeArrayAccessData(psa, &data));
            try
            {
                bytes.AsSpan().CopyTo(new Span<byte>(data, bytes.Length));
            }
            finally
            {
                _ = SafeArrayUnaccessData(psa);
            }
        }
        return psa;
    }

    [DllImport("oleaut32.dll", EntryPoint = "SafeArrayCreateVector")]
    private static extern nint SafeArrayCreateVector(ushort vt, int lLbound, uint cElements);

    [DllImport("oleaut32.dll", EntryPoint = "SafeArrayAccessData")]
    private static extern int SafeArrayAccessData(nint psa, void** ppvData);

    [DllImport("oleaut32.dll", EntryPoint = "SafeArrayUnaccessData")]
    private static extern int SafeArrayUnaccessData(nint psa);

    [DllImport("oleaut32.dll", EntryPoint = "SafeArrayDestroy")]
    private static extern int SafeArrayDestroy(nint psa);
}
