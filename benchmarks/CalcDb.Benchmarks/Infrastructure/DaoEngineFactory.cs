using System.Runtime.InteropServices;
using CalcDb.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Host;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Infrastructure;

public enum EngineKind
{
    Ace,
    CalcDb,
    NativeAot,
}

public static unsafe partial class DaoEngineFactory
{
    public const string EngineEnvVar = "CALCDB_BENCH_ENGINE";
    public const string NativeDirEnvVar = "CALCDB_BENCH_NATIVE_DIR";

    private static readonly Guid IidDBEngine = new("00000021-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidClassFactory = new("00000001-0000-0000-C000-000000000046");
    private static readonly Guid OwnDBEngineClsid = new("D44A3A3E-4FD9-4426-A7B7-8351E8421EBF");

    private static nint s_nativeModule;

    public static EngineKind CurrentEngineFromEnv()
    {
        string? raw = Environment.GetEnvironmentVariable(EngineEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return EngineKind.CalcDb;
        }
        return raw.Trim() switch
        {
            "Ace" or "ACE" or "ace" => EngineKind.Ace,
            "CalcDb" or "calcdb" => EngineKind.CalcDb,
            "NativeAot" or "nativeaot" => EngineKind.NativeAot,
            _ => throw new InvalidOperationException($"Unknown {EngineEnvVar}='{raw}'."),
        };
    }

    public static void EnsureSta()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("DAO benchmarks require Windows x64.");
        }
        ApartmentState state = Thread.CurrentThread.GetApartmentState();
        if (state != ApartmentState.STA)
        {
            throw new InvalidOperationException($"DAO benchmarks require STA apartment, but current thread is {state}.");
        }
    }

    public static Pia._DBEngine Create(EngineKind kind, out string moduleName)
    {
        EnsureSta();
        Pia._DBEngine engine = kind switch
        {
            EngineKind.Ace => CreateAce(),
            EngineKind.CalcDb => CreateManagedCalcDb(),
            EngineKind.NativeAot => CreateNativeAotCalcDb(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        nint unk = Marshal.GetIUnknownForObject(engine);
        try
        {
            moduleName = ModuleOfObject(unk) ?? "(managed-jit)";
        }
        finally
        {
            Marshal.Release(unk);
        }

        if (kind == EngineKind.Ace && !moduleName.EndsWith("ACEDAO.DLL", StringComparison.OrdinalIgnoreCase))
        {
            DaoRelease.Release(ref engine!);
            throw new InvalidOperationException($"Expected ACEDAO.DLL for ACE engine, but got '{moduleName}'.");
        }
        if (kind == EngineKind.NativeAot && !moduleName.EndsWith("CalcDb.dll", StringComparison.OrdinalIgnoreCase))
        {
            DaoRelease.Release(ref engine!);
            throw new InvalidOperationException($"Expected CalcDb.dll for NativeAot engine, but got '{moduleName}'.");
        }

        return engine;
    }

    private static Pia._DBEngine CreateAce()
    {
        Type? t = Type.GetTypeFromProgID("DAO.DBEngine.120", throwOnError: true);
        object obj = Activator.CreateInstance(t!) ?? throw new InvalidOperationException("Failed to create DAO.DBEngine.120.");
        if (obj is Pia._DBEngine eng)
        {
            return eng;
        }
        Marshal.FinalReleaseComObject(obj);
        throw new InvalidOperationException("DAO.DBEngine.120 did not cast to _DBEngine.");
    }

    private static Pia._DBEngine CreateManagedCalcDb()
    {
        ComLibraries.EnsureRegistered();
        nint ptr = 0;
        try
        {
            int hr = DBEngineObject.Create(HostAnchor.Standalone, 0, IidDBEngine, &ptr);
            Marshal.ThrowExceptionForHR(hr);
            if (ptr == 0)
            {
                throw new InvalidOperationException("Managed DBEngineObject.Create returned null.");
            }
            object rcw = Marshal.GetObjectForIUnknown(ptr);
            try
            {
                return (Pia._DBEngine)rcw;
            }
            catch
            {
                Marshal.FinalReleaseComObject(rcw);
                throw;
            }
        }
        finally
        {
            if (ptr != 0)
            {
                Marshal.Release(ptr);
            }
        }
    }

    private static Pia._DBEngine CreateNativeAotCalcDb()
    {
        string dir = Environment.GetEnvironmentVariable(NativeDirEnvVar)
            ?? throw new InvalidOperationException($"{NativeDirEnvVar} is not set.");
        string dllPath = Path.Combine(Path.GetFullPath(dir), "CalcDb.dll");
        if (!File.Exists(dllPath))
        {
            throw new FileNotFoundException($"NativeAOT CalcDb.dll not found at '{dllPath}'.", dllPath);
        }

        if (s_nativeModule == 0)
        {
            s_nativeModule = NativeLibrary.Load(dllPath);
        }

        nint getClassObjPtr = NativeLibrary.GetExport(s_nativeModule, "DllGetClassObject");
        var getClassObj = (delegate* unmanaged[Stdcall]<Guid*, Guid*, nint*, int>)getClassObjPtr;

        Guid clsid = OwnDBEngineClsid;
        Guid cfIid = IidClassFactory;
        nint factory = 0;
        nint enginePtr = 0;
        try
        {
            Marshal.ThrowExceptionForHR(getClassObj(&clsid, &cfIid, &factory));
            if (factory == 0)
            {
                throw new InvalidOperationException("DllGetClassObject returned null factory.");
            }
            Guid dbEngineIid = IidDBEngine;
            var createInstance = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)factory)[3];
            Marshal.ThrowExceptionForHR(createInstance(factory, 0, &dbEngineIid, &enginePtr));
            if (enginePtr == 0)
            {
                throw new InvalidOperationException("IClassFactory.CreateInstance returned null _DBEngine.");
            }
            object rcw = Marshal.GetObjectForIUnknown(enginePtr);
            try
            {
                return (Pia._DBEngine)rcw;
            }
            catch
            {
                Marshal.FinalReleaseComObject(rcw);
                throw;
            }
        }
        finally
        {
            if (enginePtr != 0)
            {
                Marshal.Release(enginePtr);
            }
            if (factory != 0)
            {
                Marshal.Release(factory);
            }
        }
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

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleExW(uint flags, nint address, out nint module);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetModuleFileNameW(nint module, char* buffer, uint size);
}
