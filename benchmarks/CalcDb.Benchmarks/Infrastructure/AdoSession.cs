using System.Runtime.InteropServices;
using CalcDb.Com;
using CalcDb.Com.Activation;
using CalcDb.Com.Host;

namespace CalcDb.Benchmarks.Infrastructure;

/// <summary>
/// Owns one STA ADODB.Connection + ADODB.Recordset session over ACE (<c>msado15.dll</c> + <c>Microsoft.ACE.OLEDB.12.0</c>),
/// managed CalcDb (<c>ActivationProfile.OwnConnection</c>/<c>OwnRecordset</c>), or published NativeAOT <c>CalcDb.dll</c>.
/// </summary>
public sealed unsafe partial class AdoSession : IDisposable
{
    private const ushort VtEmpty = 0, VtNull = 1, VtI2 = 2, VtI4 = 3, VtR4 = 4, VtR8 = 5, VtCy = 6, VtDate = 7, VtBstr = 8, VtDispatch = 9, VtBool = 11, VtDecimal = 14, VtUI1 = 17, VtArray = 0x2000;
    private const ushort DispatchMethod = 1;

    private static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid IidClassFactory = new("00000001-0000-0000-C000-000000000046");
    private static readonly Guid OwnConnectionClsid = new("B29F5595-8BF1-4AA8-9397-1F2F10F3A101");
    private static readonly Guid OwnRecordsetClsid = new("892D19AC-84CA-4F73-8A3E-00B7C066245A");

    private static nint s_nativeModule;

    private readonly int _ownerThreadId;
    private nint _conn;
    private nint _rs;
    private int _openId, _getRowsId, _moveFirstId, _getStringId, _closeId;
    private string? _workDir;
    private string? _workDbPath;
    private bool _connOpen;
    private bool _disposed;

    public EngineKind EngineKind { get; }
    public string EngineModule { get; }

    public AdoSession(EngineKind engineKind)
    {
        DaoEngineFactory.EnsureSta();
        _ownerThreadId = Environment.CurrentManagedThreadId;
        EngineKind = engineKind;

        try
        {
            _conn = CreateAdoObject(engineKind, isConnection: true);
            _rs = CreateAdoObject(engineKind, isConnection: false);
            EngineModule = ModuleOfObject(_conn) ?? "(managed-jit)";
            string rsModule = ModuleOfObject(_rs) ?? "(managed-jit)";

            VerifyModuleProvenance(engineKind, "ADODB.Connection", EngineModule);
            VerifyModuleProvenance(engineKind, "ADODB.Recordset", rsModule);

            Check(GetId(_rs, "Open", out _openId), "ADODB.Recordset.Open");
            Check(GetId(_rs, "GetRows", out _getRowsId), "ADODB.Recordset.GetRows");
            Check(GetId(_rs, "MoveFirst", out _moveFirstId), "ADODB.Recordset.MoveFirst");
            Check(GetId(_rs, "GetString", out _getStringId), "ADODB.Recordset.GetString");
            Check(GetId(_rs, "Close", out _closeId), "ADODB.Recordset.Close");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void VerifyModuleProvenance(EngineKind kind, string progId, string moduleName)
    {
        if (kind == EngineKind.Ace && !moduleName.EndsWith("msado15.dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Expected msado15.dll for ACE {progId}, got '{moduleName}'.");
        }
        if (kind == EngineKind.NativeAot && !moduleName.EndsWith("CalcDb.dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Expected CalcDb.dll for NativeAOT {progId}, got '{moduleName}'.");
        }
    }

    public void OpenFixtureCopy(string fixturePath, bool readOnly = true)
    {
        AssertOwnerThread();
        CloseConnectionAndDeleteCopy();

        string dir = Path.Combine(Path.GetTempPath(), "CalcDb.Benchmarks.Ado", $"p{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir, "work.accdb");
        File.Copy(fixturePath, dest, overwrite: true);
        _workDir = dir;
        _workDbPath = dest;

        string mode = readOnly ? "Mode=Read;" : "";
        string connStr = $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={dest};{mode}";
        nint bstr = SysAllocString(connStr);
        Variant r = default;
        try
        {
            Check(GetId(_conn, "Open", out int connOpenId), "ADODB.Connection.Open");
            Span<Variant> args = stackalloc Variant[1];
            args[0] = new Variant { Vt = VtBstr, Pointer = bstr };
            Check(Invoke(_conn, connOpenId, DispatchMethod, args, &r), "ADODB.Connection.Open");
            _connOpen = true;
        }
        finally
        {
            SysFreeString(bstr);
            _ = VariantClear(&r);
        }
    }

    public long RunGetRows(string sql)
    {
        AssertOwnerThread();
        nint sqlBstr = SysAllocString(sql);
        Variant rowsVar = default, dummy = default;
        bool opened = false;
        try
        {
            OpenRecordset(sqlBstr);
            opened = true;
            Check(Invoke(_rs, _getRowsId, DispatchMethod, [], &rowsVar), "ADODB.Recordset.GetRows");
            long digest = DigestSafeArray(&rowsVar);
            Check(Invoke(_rs, _closeId, DispatchMethod, [], &dummy), "ADODB.Recordset.Close");
            opened = false;
            return digest;
        }
        finally
        {
            if (opened)
            {
                _ = Invoke(_rs, _closeId, DispatchMethod, [], &dummy);
            }
            _ = VariantClear(&rowsVar);
            _ = VariantClear(&dummy);
            SysFreeString(sqlBstr);
        }
    }

    public long RunGetString(string sql)
    {
        AssertOwnerThread();
        nint sqlBstr = SysAllocString(sql);
        Variant strVar = default, dummy = default;
        bool opened = false;
        try
        {
            OpenRecordset(sqlBstr);
            opened = true;
            Check(Invoke(_rs, _getStringId, DispatchMethod, [], &strVar), "ADODB.Recordset.GetString");
            long digest = DigestBstr(&strVar);
            Check(Invoke(_rs, _closeId, DispatchMethod, [], &dummy), "ADODB.Recordset.Close");
            opened = false;
            return digest;
        }
        finally
        {
            if (opened)
            {
                _ = Invoke(_rs, _closeId, DispatchMethod, [], &dummy);
            }
            _ = VariantClear(&strVar);
            _ = VariantClear(&dummy);
            SysFreeString(sqlBstr);
        }
    }

    public long RunGetRowsAndGetString(string sql)
    {
        AssertOwnerThread();
        nint sqlBstr = SysAllocString(sql);
        Variant rowsVar = default, strVar = default, dummy = default;
        bool opened = false;
        try
        {
            OpenRecordset(sqlBstr);
            opened = true;
            Check(Invoke(_rs, _getRowsId, DispatchMethod, [], &rowsVar), "ADODB.Recordset.GetRows");
            long digest = DigestSafeArray(&rowsVar);
            _ = VariantClear(&rowsVar);

            Check(Invoke(_rs, _moveFirstId, DispatchMethod, [], &dummy), "ADODB.Recordset.MoveFirst");
            _ = VariantClear(&dummy);

            Check(Invoke(_rs, _getStringId, DispatchMethod, [], &strVar), "ADODB.Recordset.GetString");
            digest ^= DigestBstr(&strVar);

            Check(Invoke(_rs, _closeId, DispatchMethod, [], &dummy), "ADODB.Recordset.Close");
            opened = false;
            return digest;
        }
        finally
        {
            if (opened)
            {
                _ = Invoke(_rs, _closeId, DispatchMethod, [], &dummy);
            }
            _ = VariantClear(&rowsVar);
            _ = VariantClear(&strVar);
            _ = VariantClear(&dummy);
            SysFreeString(sqlBstr);
        }
    }

    private void OpenRecordset(nint sqlBstr)
    {
        Variant dummy = default;
        try
        {
            Span<Variant> args = stackalloc Variant[5];
            args[0] = new Variant { Vt = VtBstr, Pointer = sqlBstr };
            args[1] = new Variant { Vt = VtDispatch, Pointer = _conn };
            args[2] = new Variant { Vt = VtI4, Int64 = 3 }; // adOpenStatic
            args[3] = new Variant { Vt = VtI4, Int64 = 1 }; // adLockReadOnly
            args[4] = new Variant { Vt = VtI4, Int64 = 1 }; // adCmdText
            Check(Invoke(_rs, _openId, DispatchMethod, args, &dummy), "ADODB.Recordset.Open");
        }
        finally
        {
            _ = VariantClear(&dummy);
        }
    }

    private static long DigestBstr(Variant* v)
    {
        if (v->Vt != VtBstr || v->Pointer == 0)
        {
            return 0;
        }
        uint len = SysStringLen(v->Pointer);
        uint hash = 2166136261u;
        char* p = (char*)v->Pointer;
        for (uint i = 0; i < len; i++)
        {
            hash = (hash ^ p[i]) * 16777619u;
        }
        return (long)len ^ ((long)hash << 16);
    }

    private static long DigestSafeArray(Variant* v)
    {
        if ((v->Vt & VtArray) == 0 || v->Pointer == 0)
        {
            return 0;
        }
        nint psa = v->Pointer;
        Check(SafeArrayGetLBound(psa, 1, out int colL), "SafeArrayGetLBound(1)");
        Check(SafeArrayGetUBound(psa, 1, out int colU), "SafeArrayGetUBound(1)");
        Check(SafeArrayGetLBound(psa, 2, out int rowL), "SafeArrayGetLBound(2)");
        Check(SafeArrayGetUBound(psa, 2, out int rowU), "SafeArrayGetUBound(2)");
        int cols = colU - colL + 1;
        int rows = rowU - rowL + 1;
        if (cols <= 0 || rows <= 0)
        {
            return 0;
        }
        Check(SafeArrayAccessData(psa, out nint pv), "SafeArrayAccessData");
        try
        {
            Variant* cells = (Variant*)pv;
            long sink = (long)rows << 32 | (uint)cols;
            int total = rows * cols;
            for (int i = 0; i < total; i++)
            {
                Variant* c = &cells[i];
                sink ^= c->Vt switch
                {
                    VtEmpty or VtNull => 0x5A5A5A5AL,
                    VtI2 => (short)c->Int64,
                    VtI4 => (int)c->Int64,
                    VtUI1 => (byte)c->Int64,
                    VtBool => (short)c->Int64 != 0 ? 1L : 0L,
                    VtR4 => (long)Math.Round(BitConverter.Int32BitsToSingle((int)c->Int64) * 100.0),
                    VtR8 => (long)Math.Round(BitConverter.Int64BitsToDouble(c->Int64) * 100.0),
                    VtCy => c->Int64,
                    VtDate => (long)Math.Round(BitConverter.Int64BitsToDouble(c->Int64) * 86400.0),
                    VtBstr => SysStringLen(c->Pointer),
                    VtDecimal => ConvertDecimalToCy(c),
                    _ => 0L,
                };
            }
            return sink;
        }
        finally
        {
            _ = SafeArrayUnaccessData(psa);
        }
    }

    private static long ConvertDecimalToCy(Variant* c)
    {
        Variant cy = default;
        return VariantChangeType(&cy, c, 0, VtCy) >= 0 ? cy.Int64 : 0;
    }

    private void AssertOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            throw new InvalidOperationException($"AdoSession accessed from thread {Environment.CurrentManagedThreadId}, expected STA thread {_ownerThreadId}.");
        }
    }

    private void CloseConnectionAndDeleteCopy()
    {
        if (_connOpen && _conn != 0)
        {
            _connOpen = false;
            Variant dummy = default;
            try
            {
                if (GetId(_conn, "Close", out int closeId) >= 0)
                {
                    _ = Invoke(_conn, closeId, DispatchMethod, [], &dummy);
                }
            }
            finally
            {
                _ = VariantClear(&dummy);
            }
        }
        string? dir = _workDir;
        _workDir = null;
        _workDbPath = null;
        if (dir is not null && Directory.Exists(dir))
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CloseConnectionAndDeleteCopy();
        if (_rs != 0) { Release(_rs); _rs = 0; }
        if (_conn != 0) { Release(_conn); _conn = 0; }
    }

    private static nint CreateAdoObject(EngineKind kind, bool isConnection)
    {
        if (kind == EngineKind.Ace)
        {
            string progId = isConnection ? "ADODB.Connection" : "ADODB.Recordset";
            Check(CLSIDFromProgID(progId, out Guid clsid), "CLSIDFromProgID " + progId);
            Check(CoCreateInstance(clsid, 0, 1, IidIDispatch, out nint ptr), "CoCreateInstance " + progId);
            return ptr;
        }
        if (kind == EngineKind.CalcDb)
        {
            ComLibraries.EnsureRegistered();
            nint ptr = 0;
            ClassDescriptor desc = isConnection ? ActivationProfile.OwnConnection : ActivationProfile.OwnRecordset;
            Check(desc.Create(HostAnchor.Standalone, 0, IidIDispatch, &ptr), "Managed " + desc.ProgId);
            return ptr;
        }

        string dir = Environment.GetEnvironmentVariable(DaoEngineFactory.NativeDirEnvVar)
            ?? throw new InvalidOperationException($"{DaoEngineFactory.NativeDirEnvVar} is not set.");
        string dllPath = Path.Combine(Path.GetFullPath(dir), "CalcDb.dll");
        if (s_nativeModule == 0)
        {
            s_nativeModule = NativeLibrary.Load(dllPath);
        }
        var getClassObj = (delegate* unmanaged[Stdcall]<Guid*, Guid*, nint*, int>)NativeLibrary.GetExport(s_nativeModule, "DllGetClassObject");
        Guid targetClsid = isConnection ? OwnConnectionClsid : OwnRecordsetClsid;
        Guid cfIid = IidClassFactory;
        nint factory = 0, obj = 0;
        try
        {
            Check(getClassObj(&targetClsid, &cfIid, &factory), "DllGetClassObject ADO");
            Guid dispIid = IidIDispatch;
            var createInstance = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)factory)[3];
            Check(createInstance(factory, 0, &dispIid, &obj), "IClassFactory.CreateInstance ADO");
            return obj;
        }
        finally
        {
            if (factory != 0) Release(factory);
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            throw new InvalidOperationException($"{what} failed with 0x{(uint)hr:X8}");
        }
    }

    private static uint Release(nint p) => ((delegate* unmanaged<nint, uint>)(*(nint**)p)[2])(p);

    private static int GetId(nint dispatch, string name, out int dispId)
    {
        int id = 0;
        int hr;
        fixed (char* n = name)
        {
            char* names = n;
            Guid nullIid = Guid.Empty;
            hr = ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)(*(nint**)dispatch)[5])(dispatch, &nullIid, &names, 1, 1033, &id);
        }
        dispId = id;
        return hr;
    }

    private static int Invoke(nint dispatch, int dispId, ushort flags, ReadOnlySpan<Variant> args, Variant* result)
    {
        Variant* rev = stackalloc Variant[Math.Max(args.Length, 1)];
        for (int i = 0; i < args.Length; i++)
        {
            rev[args.Length - 1 - i] = args[i];
        }
        var p = new DispParams { Args = args.Length == 0 ? null : rev, ArgCount = (uint)args.Length };
        ExcepInfo info = default;
        uint argError = 0;
        Guid nullIid = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, Variant*, ExcepInfo*, uint*, int>)(*(nint**)dispatch)[6])(dispatch, dispId, &nullIid, 1033, flags, &p, result, &info, &argError);
        if (info.Source != 0) SysFreeString(info.Source);
        if (info.Description != 0) SysFreeString(info.Description);
        if (info.HelpFile != 0) SysFreeString(info.HelpFile);
        return hr;
    }

    private static string? ModuleOfObject(nint unknown)
    {
        nint entry = (*(nint**)unknown)[0];
        if (!GetModuleHandleExW(6, entry, out nint module))
        {
            return null;
        }
        char* buffer = stackalloc char[1024];
        uint len = GetModuleFileNameW(module, buffer, 1024);
        return len == 0 ? null : new string(buffer, 0, (int)len);
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public long Int64;
        [FieldOffset(8)] public nint Pointer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispParams
    {
        public Variant* Args;
        public int* NamedArgs;
        public uint ArgCount;
        public uint NamedArgCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExcepInfo
    {
        public ushort Code;
        public ushort Reserved;
        public nint Source;
        public nint Description;
        public nint HelpFile;
        public uint HelpContext;
        public nint Reserved2;
        public nint Deferred;
        public int Scode;
    }

    [LibraryImport("ole32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CLSIDFromProgID(string progId, out Guid clsid);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);

    [LibraryImport("oleaut32.dll")]
    private static partial int VariantClear(Variant* v);

    [LibraryImport("oleaut32.dll")]
    private static partial int VariantChangeType(Variant* dest, Variant* src, ushort flags, ushort vt);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SysAllocString(string text);

    [LibraryImport("oleaut32.dll")]
    private static partial uint SysStringLen(nint bstr);

    [LibraryImport("oleaut32.dll")]
    private static partial void SysFreeString(nint bstr);

    [LibraryImport("oleaut32.dll")]
    private static partial int SafeArrayGetLBound(nint psa, uint dim, out int lBound);

    [LibraryImport("oleaut32.dll")]
    private static partial int SafeArrayGetUBound(nint psa, uint dim, out int uBound);

    [LibraryImport("oleaut32.dll")]
    private static partial int SafeArrayAccessData(nint psa, out nint pvData);

    [LibraryImport("oleaut32.dll")]
    private static partial int SafeArrayUnaccessData(nint psa);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleExW(uint flags, nint address, out nint module);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetModuleFileNameW(nint module, char* buffer, uint size);
}
