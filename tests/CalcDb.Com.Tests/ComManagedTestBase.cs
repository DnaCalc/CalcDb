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
                Method(_databases[i], "Close").ReleaseUntaken();
            }
        }
        _databases.Clear();
        for (int i = _connections.Count - 1; i >= 0; i--)
        {
            CallResult stateRes = Get(_connections[i], "State");
            if (stateRes.Failure is null)
            {
                int state = Int32Value(stateRes);
                if (state != 0)
                {
                    Method(_connections[i], "Close").ReleaseUntaken();
                }
            }
        }
        _connections.Clear();
        for (int i = _cells.Count - 1; i >= 0; i--)
        {
            nint cell = _cells[i];
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if (v->Vt == (ushort)(VarType.Array | VarType.UI1) && v->Pointer != 0)
            {
                _ = SafeArrayDestroy(v->Pointer);
            }
            else if ((VarType)v->Vt is VarType.Dispatch or VarType.Unknown && v->Pointer != 0)
            {
                Marshal.Release(v->Pointer);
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
        _cells.Clear();
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        _held.Clear();
        _engine = null;
        foreach (string file in _tempFiles)
        {
            try { File.Delete(file); } catch { }
        }
        _tempFiles.Clear();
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
        _tempDirs.Clear();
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
        if (result.HasScalar)
        {
            try
            {
                Assert.True((VarType)result.Scalar.Vt == VarType.Dispatch && result.Scalar.Pointer != 0, result.Failure?.Description);
                nint ptr = result.Scalar.Pointer;
                T obj = ComObject.Recover<T>(ptr);
                _held.Add(ptr);
                return obj;
            }
            catch
            {
                result.ReleaseUntaken();
                throw;
            }
        }
        Assert.True(result.Value is not null, result.Failure?.Description ?? "Expected VT_DISPATCH result.");
        using OwnedVariant owned = result.Value!;
        Assert.True(owned.Type == VarType.Dispatch && owned.Pointer->Pointer != 0, result.Failure?.Description);
        NativeVariant transferred = default;
        owned.TransferTo(&transferred);
        try
        {
            T obj = ComObject.Recover<T>(transferred.Pointer);
            _held.Add(transferred.Pointer);
            return obj;
        }
        catch
        {
            Marshal.Release(transferred.Pointer);
            throw;
        }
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
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.Bstr, (VarType)v.Vt);
            return v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer);
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    protected static int Int32Value(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.I4, (VarType)v.Vt);
            return unchecked((int)v.Int64);
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    protected static short Int16Value(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.I2, (VarType)v.Vt);
            return unchecked((short)v.Int64);
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    protected static double DoubleValue(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.R8, (VarType)v.Vt);
            return v.Double;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    protected static bool BoolValue(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.Bool, (VarType)v.Vt);
            return unchecked((short)v.Int64) != 0;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    protected static bool IsNullValue(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            return (VarType)v.Vt == VarType.Null;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    protected static object? VariantScalar(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            return (VarType)v.Vt switch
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
                VarType.Array | VarType.UI1 => CopyByteArray(v.Pointer),
                _ => throw new NotSupportedException($"Variant Vt={v.Vt}"),
            };
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static byte[] CopyByteArray(nint psa)
    {
        if (psa == 0)
        {
            return [];
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        if (shape.Length != 1)
        {
            throw new NotSupportedException($"Expected 1D VT_ARRAY|VT_UI1, got {shape.Length}D.");
        }
        return shape[0].Count == 0
            ? []
            : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), shape[0].Count).ToArray();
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
        nint enumPtr = 0;
        int hr;
        try
        {
            NativeVariant v = res.HasScalar ? res.Scalar : *res.Value!.Pointer;
            Assert.True((VarType)v.Vt is VarType.Dispatch or VarType.Unknown);
            Guid iidEnum = new("00020404-0000-0000-C000-000000000046");
            hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)v.Pointer)[0])(v.Pointer, &iidEnum, &enumPtr);
        }
        finally
        {
            res.ReleaseUntaken();
        }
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
