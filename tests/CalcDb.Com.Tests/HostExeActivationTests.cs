using System.Diagnostics;
using System.Text;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Evidence;
using Microsoft.Win32;
using static CalcDb.Com.Tests.NativeRoute;

namespace CalcDb.Com.Tests;

/// <summary>
/// Out-of-process host-EXE verification for <c>W-08/factory-host-core</c> (<c>wdtr</c>; II-13 §§15–17, §23,
/// <c>D-ACT-1</c>, <c>T-INT-05</c>, <c>T-INT-09</c>, <c>T-INT-16</c>, <c>T-INT-48</c>, <c>T-INT-49</c>):
/// launches a standalone host-EXE process (<c>HostExeClient.exe</c>) with per-user HKCU registration (guaranteed
/// cleanup in <c>finally</c>, never HKLM) and exercises:
/// <list type="bullet">
/// <item>HKCU own-class activation (<c>CalcDb.DBEngine</c>) with no activation context.</item>
/// <item>D-ACT-1 Mechanism 1: <c>CalcDb.Compat.manifest</c> activation-context (<c>ACT-NAME</c>) routing before and after <c>CalcDbBootstrap</c>.</item>
/// <item>D-ACT-1 Mechanism 2: <c>CoRegisterClassObject</c> host-EXE registration, context precedence, <c>CLSCTX_LOCAL_SERVER</c> refusal, revocation, and retained factory across <c>CalcDbShutdown</c>.</item>
/// </list>
/// </summary>
[Collection(PublishedModuleTests.Name)]
[Trait("Category", "NativeAot")]
public sealed unsafe class HostExeActivationTests(Xunit.Abstractions.ITestOutputHelper log)
{
    private const string TableReadFixture = "486e67a3af61f4fedf267d3345b50d0b3dc6e10db7dea76bc93a2aad8fc57b32"; // r-oracle-1-t1.accdb
    private static readonly string[] Parents = ["CLSID", "TypeLib", "Interface"];

    [Fact]
    public void Separate_host_EXE_verifies_HKCU_registration_activation_context_ACT_NAME_and_CoRegisterClassObject()
    {
        Assert.True(File.Exists(PublishedModule), $"publish first: dotnet publish src/CalcDb.Com -r win-x64 -c Release -o artifacts/native ({PublishedModule} is missing)");

        using (RegistryKey? stale = Registry.CurrentUser.OpenSubKey(PerUserRegistration.Record))
        {
            Assert.True(stale is null, @"HKCU\Software\CalcDb\Registration exists: run rundll32 CalcDb.dll,CalcDbUnregisterPerUser first");
        }

        string module = Path.GetFullPath(PublishedModule);
        string deployDir = Path.GetDirectoryName(module)!;
        string compatManifest = Path.Combine(deployDir, "CalcDb.Compat.manifest");
        Assert.True(File.Exists(compatManifest), $"Missing {compatManifest}");

        string[] before = Snapshot();
        PerUserRegistration.Plan plan = PerUserRegistration.For(module, Registry.ClassesRoot);
        Assert.Empty(plan.Conflicts);
        bool registryNamesCompatDao = RegistryNames("DAO.DBEngine.120") == new Guid("CD7791B9-43FD-42C5-AE42-8DD2811F0419");

        string work = Directory.CreateTempSubdirectory("calcdb-dact1-hostexe-").FullName;
        try
        {
            Assert.Equal(HResults.S_OK, Registration(1));

            byte[] fixture = ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(TableReadFixture);
            string dbPath = Path.Combine(work, "r-oracle-1-t1.accdb");
            File.WriteAllBytes(dbPath, fixture);

            string hostExeDir = Path.Combine(work, "hostexe");
            Directory.CreateDirectory(hostExeDir);
            BuildHostExe(hostExeDir);

            string exePath = Path.Combine(hostExeDir, "bin", "Release", "net10.0-windows", "HostExeClient.exe");
            (int exit, string output) = RunProcess(
                exePath,
                [module, compatManifest, dbPath, registryNamesCompatDao ? "1" : "0"],
                hostExeDir,
                timeoutSeconds: 90);
            log.WriteLine(output);
            Assert.True(exit == 0, $"HostExeClient.exe failed ({exit}): {output}");
            Assert.Contains("hkcu-own ok", output, StringComparison.Ordinal);
            Assert.Contains("actctx-pre-bootstrap refused", output, StringComparison.Ordinal);
            Assert.Contains("actctx-actname ok", output, StringComparison.Ordinal);
            Assert.Contains("actctx-precedence ok", output, StringComparison.Ordinal);
            Assert.Contains("coregister-hostexe ok", output, StringComparison.Ordinal);
            Assert.Contains("shutdown-retained ok", output, StringComparison.Ordinal);
            Assert.Contains("host-exe d-act-1 ok", output, StringComparison.Ordinal);
            Assert.Equal(fixture, File.ReadAllBytes(dbPath));
        }
        finally
        {
            int removed = Registration(0);
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch
            {
            }
            Assert.True(removed is HResults.S_OK or HResults.S_FALSE, $"unregister: 0x{removed:X8}");
        }

        Assert.Equal(before, Snapshot());
        Assert.Equal(HResults.S_FALSE, Registration(0));
    }

    private void BuildHostExe(string hostExeDir)
    {
        string csproj = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <PlatformTarget>x64</PlatformTarget>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""";
        string program = """
using System.Runtime.InteropServices;

internal static unsafe partial class HostExeClient
{
    private const uint ClsctxInprocServer = 1;
    private const uint ClsctxLocalServer = 4;
    private const uint ClsctxAll = 0x17;
    private const uint RegclsMultipleUse = 1;
    private const int S_OK = 0;
    private const int ClassENoAggregation = unchecked((int)0x80040110);
    private const int ClassEClassNotAvailable = unchecked((int)0x80040111);
    private const int RegdbEClassNotReg = unchecked((int)0x80040154);

    private static readonly Guid OwnDBEngine = new("D44A3A3E-4FD9-4426-A7B7-8351E8421EBF");
    private static readonly Guid CompatDBEngine = new("CD7791B9-43FD-42C5-AE42-8DD2811F0419");
    private static readonly Guid CompatConnection = new("00000514-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid IidIClassFactory = new("00000001-0000-0000-C000-000000000046");

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 4)
        {
            Console.Error.WriteLine("Expected: <modulePath> <compatManifestPath> <dbPath> <registryNamesCompatDao>");
            return 2;
        }
        string modulePath = Path.GetFullPath(args[0]);
        string compatManifest = Path.GetFullPath(args[1]);
        string dbPath = Path.GetFullPath(args[2]);
        bool registryNamesCompatDao = args[3] == "1";

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Require(!IsLoaded("ACEDAO.DLL"), "ACEDAO.DLL must not be loaded at start");
        Require(!IsLoaded("msado15.dll"), "msado15.dll must not be loaded at start");

        // 1. Per-user HKCU registration route (no activation context).
        Require(CLSIDFromProgID("CalcDb.DBEngine", out Guid ownClsid) == 0, "CLSIDFromProgID CalcDb.DBEngine failed");
        Require(ownClsid == OwnDBEngine, $"Expected OwnDBEngine, got {ownClsid}");
        dynamic ownEng = Activator.CreateInstance(Type.GetTypeFromProgID("CalcDb.DBEngine", throwOnError: true)!)!;
        Require((string)ownEng.Version == "16.0", "OwnDBEngine Version mismatch");
        nint ownUnk = Marshal.GetIUnknownForObject(ownEng);
        Require(string.Equals(ModuleOf(Vtable(ownUnk)[0]), modulePath, StringComparison.OrdinalIgnoreCase), "OwnDBEngine provenance mismatch");
        Marshal.Release(ownUnk);
        dynamic ownDb = ownEng.OpenDatabase(dbPath, false, true);
        dynamic ownRs = ownDb.OpenRecordset("T1", 1);
        Require((string)ownRs.Fields["S"].Value == "alpha", "OwnDBEngine row1 mismatch");
        ownRs.Close();
        ownDb.Close();
        Marshal.FinalReleaseComObject(ownRs);
        Marshal.FinalReleaseComObject(ownDb);
        Marshal.FinalReleaseComObject(ownEng);
        Require(!IsLoaded("ACEDAO.DLL"), "ACEDAO.DLL loaded during HKCU own-class route");
        Console.WriteLine("hkcu-own ok");

        // 2. D-ACT-1 Mechanism 1: Activation context (ACT-NAME) before CalcDbBootstrap must refuse without ACE fallback.
        nint ctx = CreateContext(compatManifest);
        nuint cookie = ActivateContext(ctx);
        try
        {
            int preHr = CoCreateInstance(CompatDBEngine, 0, ClsctxInprocServer, IidIDispatch, out nint early);
            Require(preHr == ClassEClassNotAvailable && early == 0, $"Expected CLASS_E_CLASSNOTAVAILABLE before bootstrap, got 0x{preHr:X8}");
            Require(!IsLoaded("ACEDAO.DLL"), "ACEDAO.DLL loaded on pre-bootstrap refusal");
            Console.WriteLine("actctx-pre-bootstrap refused");

            // Load/pin CalcDb.dll and run explicit host bootstrap outside DllMain.
            nint mod = LoadLibraryW(modulePath);
            Require(mod != 0, "LoadLibraryW failed");
            var bootstrap = (delegate* unmanaged<Offer*, Answer*, int>)GetProcAddress(mod, "CalcDbBootstrap");
            Require(bootstrap is not null, "CalcDbBootstrap missing");
            var offer = new Offer { Size = (uint)sizeof(Offer), Major = 1, Minor = 0, TargetAbi = 1, HostIncarnation = (ulong)Environment.ProcessId };
            var answer = new Answer { Size = (uint)sizeof(Answer) };
            Require(bootstrap(&offer, &answer) == S_OK && answer.BindingIdentity != 0, "CalcDbBootstrap failed");

            // Under CalcDb.Compat.manifest, ACT-NAME resolves DAO.DBEngine.120 and ADODB.Connection to configured CLSIDs routed to CalcDb.dll.
            Require(CLSIDFromProgID("DAO.DBEngine.120", out Guid cfgDao) == 0 && cfgDao != CompatDBEngine, "Expected configured CLSID for DAO.DBEngine.120 under compat context");
            Require(CLSIDFromProgID("ADODB.Connection", out Guid cfgAdo) == 0 && cfgAdo != CompatConnection, "Expected configured CLSID for ADODB.Connection under compat context");
            Require(CoCreateInstance(cfgDao, 0, ClsctxInprocServer, IidIDispatch, out nint ctxDao) == S_OK, "CoCreateInstance cfgDao failed");
            Require(string.Equals(ModuleOf(Vtable(ctxDao)[6]), modulePath, StringComparison.OrdinalIgnoreCase), "ctxDao provenance mismatch");
            Release(ctxDao);
            Require(CoCreateInstance(cfgAdo, 0, ClsctxInprocServer, IidIDispatch, out nint ctxAdo) == S_OK, "CoCreateInstance cfgAdo failed");
            Require(string.Equals(ModuleOf(Vtable(ctxAdo)[6]), modulePath, StringComparison.OrdinalIgnoreCase), "ctxAdo provenance mismatch");
            Release(ctxAdo);
            Require(!IsLoaded("ACEDAO.DLL") && !IsLoaded("msado15.dll"), "ACE/msado15 loaded under compat context");
            Console.WriteLine("actctx-actname ok");

            // 3. D-ACT-1 Mechanism 2: CoRegisterClassObject precedence while compat context is active.
            var dllGet = (delegate* unmanaged<Guid*, Guid*, nint*, int>)GetProcAddress(mod, "DllGetClassObject");
            Require(dllGet is not null, "DllGetClassObject missing");
            Guid iidCf = IidIClassFactory;
            Guid clsidDao = CompatDBEngine;
            Guid clsidAdo = CompatConnection;
            nint hostDaoFactory = 0;
            nint hostAdoFactory = 0;
            Require(dllGet(&clsidDao, &iidCf, &hostDaoFactory) == S_OK, "DllGetClassObject CompatDBEngine failed");
            Require(dllGet(&clsidAdo, &iidCf, &hostAdoFactory) == S_OK, "DllGetClassObject CompatConnection failed");

            Require(CoRegisterClassObject(clsidDao, hostDaoFactory, ClsctxInprocServer, RegclsMultipleUse, out uint daoCookie) == S_OK, "CoRegisterClassObject CompatDBEngine failed");
            Require(CoRegisterClassObject(clsidAdo, hostAdoFactory, ClsctxInprocServer, RegclsMultipleUse, out uint adoCookie) == S_OK, "CoRegisterClassObject CompatConnection failed");

            Require(CoGetClassObject(CompatDBEngine, ClsctxInprocServer, 0, IidIUnknown, out nint viaContext) == S_OK, "CoGetClassObject under compat context failed");
            Require(Identity(hostDaoFactory) != Identity(viaContext), "Context mapping must precede CoRegisterClassObject");
            Release(viaContext);
            Console.WriteLine("actctx-precedence ok");

            // Pop activation context and exercise CoRegisterClassObject without any context.
            DeactivateActCtx(0, cookie);
            cookie = 0;

            Require(CoGetClassObject(CompatDBEngine, ClsctxAll, 0, IidIUnknown, out nint viaRegDao) == S_OK, "CoGetClassObject CompatDBEngine via host registration failed");
            Require(Identity(hostDaoFactory) == Identity(viaRegDao), "Expected hostDaoFactory from CoGetClassObject");
            Release(viaRegDao);

            Require(CoGetClassObject(CompatConnection, ClsctxAll, 0, IidIUnknown, out nint viaRegAdo) == S_OK, "CoGetClassObject CompatConnection via host registration failed");
            Require(Identity(hostAdoFactory) == Identity(viaRegAdo), "Expected hostAdoFactory from CoGetClassObject");
            Release(viaRegAdo);

            // Local-server request must fail REGDB_E_CLASSNOTREG (only CLSCTX_INPROC_SERVER registered).
            Require(CoCreateInstance(CompatDBEngine, 0, ClsctxLocalServer, IidIDispatch, out _) == RegdbEClassNotReg, "Expected REGDB_E_CLASSNOTREG for CLSCTX_LOCAL_SERVER");

            if (registryNamesCompatDao)
            {
                Require(CLSIDFromProgID("DAO.DBEngine.120", out Guid refClsid) == 0 && refClsid == CompatDBEngine, "Expected reference CLSID from registry");
                dynamic compatEng = Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120", throwOnError: true)!)!;
                Require((string)compatEng.Version == "16.0", "Registered DAO.DBEngine.120 Version mismatch");
                nint compatUnk = Marshal.GetIUnknownForObject(compatEng);
                Require(string.Equals(ModuleOf(Vtable(compatUnk)[0]), modulePath, StringComparison.OrdinalIgnoreCase), "Registered DAO.DBEngine.120 provenance mismatch");
                Marshal.Release(compatUnk);
                dynamic compatDb = compatEng.OpenDatabase(dbPath, false, true);
                dynamic compatRs = compatDb.OpenRecordset("T1", 1);
                compatRs.MoveNext();
                Require((string)compatRs.Fields["S"].Value == "Bä€", "Registered DAO.DBEngine.120 row2 mismatch");
                compatRs.Close();
                compatDb.Close();
                Marshal.FinalReleaseComObject(compatRs);
                Marshal.FinalReleaseComObject(compatDb);
                Marshal.FinalReleaseComObject(compatEng);
            }

            // ADO via CoRegisterClassObject
            Require(CoCreateInstance(CompatConnection, 0, ClsctxInprocServer, IidIDispatch, out nint regAdoPtr) == S_OK, "CoCreateInstance CompatConnection failed");
            Require(string.Equals(ModuleOf(Vtable(regAdoPtr)[6]), modulePath, StringComparison.OrdinalIgnoreCase), "CompatConnection provenance mismatch");
            Release(regAdoPtr);
            Require(!IsLoaded("ACEDAO.DLL") && !IsLoaded("msado15.dll"), "ACE/msado15 loaded during CoRegisterClassObject lane");
            Console.WriteLine("coregister-hostexe ok");

            // 4. Retain factory across revocation and CalcDbShutdown; reactivation under compat context refuses new creation while retained factory keeps its binding.
            Require(CoRevokeClassObject(adoCookie) == S_OK, "CoRevokeClassObject ado failed");
            Require(CoRevokeClassObject(daoCookie) == S_OK, "CoRevokeClassObject dao failed");

            var shutdown = (delegate* unmanaged<ulong, int>)GetProcAddress(mod, "CalcDbShutdown");
            Require(shutdown is not null && shutdown(answer.BindingIdentity) == S_OK, "CalcDbShutdown failed");

            nuint postCookie = ActivateContext(ctx);
            try
            {
                Require(CoCreateInstance(CompatDBEngine, 0, ClsctxInprocServer, IidIDispatch, out _) == ClassEClassNotAvailable, "Expected CLASS_E_CLASSNOTAVAILABLE after CalcDbShutdown");
            }
            finally
            {
                DeactivateActCtx(0, postCookie);
            }

            // Retained hostDaoFactory still creates under its captured Active binding.
            Guid dispIid = IidIDispatch;
            nint fromRetained = 0;
            Require(((delegate* unmanaged<nint, nint, Guid*, nint*, int>)Vtable(hostDaoFactory)[3])(hostDaoFactory, 0, &dispIid, &fromRetained) == S_OK, "Retained factory CreateInstance failed");
            Require(string.Equals(ModuleOf(Vtable(fromRetained)[6]), modulePath, StringComparison.OrdinalIgnoreCase), "Retained factory provenance mismatch");
            Release(fromRetained);
            Release(hostAdoFactory);
            Release(hostDaoFactory);
            Require(!IsLoaded("ACEDAO.DLL") && !IsLoaded("msado15.dll"), "ACE/msado15 loaded at end");
            Console.WriteLine("shutdown-retained ok");
        }
        finally
        {
            if (cookie != 0)
            {
                DeactivateActCtx(0, cookie);
            }
            ReleaseActCtx(ctx);
        }

        Console.WriteLine("host-exe d-act-1 ok");
        return 0;
    }

    private static void Require(bool cond, string message)
    {
        if (!cond)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static nint* Vtable(nint unk) => *(nint**)unk;
    private static uint Release(nint unk) => ((delegate* unmanaged<nint, uint>)Vtable(unk)[2])(unk);

    private static nint Identity(nint unk)
    {
        Guid iid = IidIUnknown;
        nint id = 0;
        Require(((delegate* unmanaged<nint, Guid*, nint*, int>)Vtable(unk)[0])(unk, &iid, &id) == 0, "QI IUnknown failed");
        Release(id);
        return id;
    }

    private static bool IsLoaded(string name) => GetModuleHandleW(name) != 0;

    private static string ModuleOf(nint address)
    {
        if (!GetModuleHandleExW(0x4 | 0x2, address, out nint module))
        {
            return "<none>";
        }
        char* buf = stackalloc char[1024];
        uint len = GetModuleFileNameW(module, buf, 1024);
        return new string(buf, 0, (int)len);
    }

    private static nint CreateContext(string manifest)
    {
        fixed (char* src = manifest)
        {
            var act = new ActCtx { Size = (uint)sizeof(ActCtx), Source = src };
            nint ctx = CreateActCtxW(&act);
            Require(ctx != -1, $"CreateActCtxW failed: {Marshal.GetLastPInvokeError()}");
            return ctx;
        }
    }

    private static nuint ActivateContext(nint ctx)
    {
        Require(ActivateActCtx(ctx, out nuint cookie), $"ActivateActCtx failed: {Marshal.GetLastPInvokeError()}");
        return cookie;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Offer
    {
        public uint Size;
        public ushort Major;
        public ushort Minor;
        public uint TargetAbi;
        public uint Reserved;
        public ulong HostIncarnation;
        public ulong OfferedCapabilities;
        public ulong RequiredCapabilities;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Answer
    {
        public uint Size;
        public ushort Major;
        public ushort Minor;
        public ulong BindingIdentity;
        public ulong GrantedCapabilities;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActCtx
    {
        public uint Size;
        public uint Flags;
        public char* Source;
        public ushort ProcessorArchitecture;
        public ushort LangId;
        public char* AssemblyDirectory;
        public char* ResourceName;
        public char* ApplicationName;
        public nint Module;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateActCtxW(ActCtx* context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ActivateActCtx(nint context, out nuint cookie);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeactivateActCtx(uint flags, nuint cookie);

    [LibraryImport("kernel32.dll")]
    private static partial void ReleaseActCtx(nint context);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string name);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadLibraryW(string path);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetProcAddress(nint module, string name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleExW(uint flags, nint address, out nint module);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetModuleFileNameW(nint module, char* buffer, uint size);

    [LibraryImport("ole32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CLSIDFromProgID(string progId, out Guid clsid);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);

    [LibraryImport("ole32.dll")]
    private static partial int CoGetClassObject(in Guid clsid, uint context, nint serverInfo, in Guid iid, out nint result);

    [LibraryImport("ole32.dll")]
    private static partial int CoRegisterClassObject(in Guid clsid, nint factory, uint context, uint flags, out uint cookie);

    [LibraryImport("ole32.dll")]
    private static partial int CoRevokeClassObject(uint cookie);
}
""";
        File.WriteAllText(Path.Combine(hostExeDir, "HostExeClient.csproj"), csproj, Encoding.UTF8);
        File.WriteAllText(Path.Combine(hostExeDir, "Program.cs"), program, Encoding.UTF8);

        (int buildExit, string buildOut) = RunProcess("dotnet", ["build", "-c", "Release"], hostExeDir, timeoutSeconds: 120);
        log.WriteLine(buildOut);
        Assert.True(buildExit == 0, $"dotnet build HostExeClient failed ({buildExit}): {buildOut}");
    }

    private static (int ExitCode, string Output) RunProcess(string fileName, IReadOnlyList<string> args, string workingDirectory, int timeoutSeconds)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi)!;
        Task<string> stdErrTask = process.StandardError.ReadToEndAsync();
        string stdOut = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            Assert.Fail($"{fileName} timed out after {timeoutSeconds}s");
        }
        return (process.ExitCode, stdOut + stdErrTask.Result);
    }

    private static string[] Snapshot()
    {
        ComLibraries.EnsureRegistered();
        var paths = new List<string> { PerUserRegistration.Root };
        string classes = PerUserRegistration.Classes;
        paths.AddRange(Parents.Select(p => $@"{classes}\{p}?"));
        foreach (ClassDescriptor c in ActivationProfile.Classes)
        {
            paths.Add($@"{classes}\CLSID\{c.Clsid.ToString("B").ToUpperInvariant()}");
            paths.Add($@"{classes}\{c.ProgId}");
        }
        foreach (LibraryDecl library in DeclarationIndex.Libraries)
        {
            paths.Add($@"{classes}\TypeLib\{library.Guid.ToString("B").ToUpperInvariant()}");
            paths.Add($@"{classes}\TypeLib\{TypeLibrary.OwnDeclaration(library).Guid.ToString("B").ToUpperInvariant()}");
            paths.AddRange(PerUserRegistration.Iids(library).Select(i => $@"{classes}\Interface\{i.Iid}"));
        }
        var lines = new List<string>();
        foreach (string path in paths)
        {
            if (path.EndsWith('?'))
            {
                using RegistryKey? parent = Registry.CurrentUser.OpenSubKey(path[..^1]);
                lines.Add($"{path} {parent is not null}");
                continue;
            }
            Dump(path, lines);
        }
        return [.. lines];
    }

    private static void Dump(string path, List<string> lines)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(path);
        if (key is null)
        {
            return;
        }
        lines.Add(path);
        foreach (string name in key.GetValueNames().Order(StringComparer.OrdinalIgnoreCase))
        {
            object? value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            lines.Add($"{path} [{name}] {key.GetValueKind(name)} {(value is string[] many ? string.Join('|', many) : value)}");
        }
        foreach (string sub in key.GetSubKeyNames().Order(StringComparer.OrdinalIgnoreCase))
        {
            Dump(path + @"\" + sub, lines);
        }
    }

    private static int Registration(int register)
    {
        var call = (delegate* unmanaged<int, int>)Export(Pin(PublishedModule), "CalcDbPerUserRegistration");
        Assert.True(call is not null);
        return call(register);
    }
}
