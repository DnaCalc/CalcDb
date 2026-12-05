using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Evidence;
using Microsoft.Win32;
using static CalcDb.Com.Tests.NativeRoute;

namespace CalcDb.Com.Tests;

/// <summary>
/// Out-of-process multi-client lane verification for <c>W-08/activation-route-matrix</c> (<c>6w9p</c>) and
/// <c>W-01/dao-cost</c> (<c>kmxv</c>; II-15 §4.1 <c>ACT-THREAD</c>, <c>T-INT-63</c>):
/// registers published <c>artifacts/native/CalcDb.dll</c> per-user under HKCU inside <c>try/finally</c> with
/// exact before/after HKCU snapshot checks, then exercises <c>CalcDb.DBEngine</c> and <c>CalcDb.Connection</c>
/// against a fresh copy of <c>r-oracle-1-t1.accdb</c> across:
/// <list type="bullet">
/// <item>Lane A: .NET Framework 4.8 x64 (<c>csc.exe</c> late-bound <c>dynamic</c> COM + timed DAO scan loop)</item>
/// <item>Lane B: .NET 10 LTS x64 (STA and MTA COM creation, query execution, and final release)</item>
/// <item>Lane C: CalcVBA (<c>calcvba-cli.exe</c> with <c>--policy full</c> on both <c>vm3</c> and <c>jit</c>)</item>
/// </list>
/// </summary>
[Collection(PublishedModuleTests.Name)]
[Trait("Category", "NativeAot")]
public sealed unsafe class MultiClientLaneTests(Xunit.Abstractions.ITestOutputHelper log)
{
    private const string TableReadFixture = "486e67a3af61f4fedf267d3345b50d0b3dc6e10db7dea76bc93a2aad8fc57b32"; // r-oracle-1-t1.accdb
    private const string Net48CscPath = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe";
    private const string CalcVbaCliPath = @"C:\Work\DnaCalc\CalcVBA\target\debug\calcvba-cli.exe";

    private static readonly string[] Parents = ["CLSID", "TypeLib", "Interface"];

    [Fact]
    public void CalcDb_serves_Net48_Net10_and_CalcVBA_vm3_jit_lanes_via_HKCU_registration()
    {
        Assert.True(File.Exists(PublishedModule), $"publish first: dotnet publish src/CalcDb.Com -r win-x64 -c Release -o artifacts/native ({PublishedModule} is missing)");
        Assert.True(File.Exists(Net48CscPath), $"Missing .NET Framework 4.8 x64 compiler at {Net48CscPath}");
        Assert.True(File.Exists(CalcVbaCliPath), $"Missing CalcVBA CLI at {CalcVbaCliPath}");

        using (RegistryKey? stale = Registry.CurrentUser.OpenSubKey(PerUserRegistration.Record))
        {
            Assert.True(stale is null, @"HKCU\Software\CalcDb\Registration exists: run rundll32 CalcDb.dll,CalcDbUnregisterPerUser first");
        }

        string module = Path.GetFullPath(PublishedModule);
        string[] before = Snapshot();
        PerUserRegistration.Plan plan = PerUserRegistration.For(module, Registry.ClassesRoot);
        Assert.Empty(plan.Conflicts);

        string work = Directory.CreateTempSubdirectory("calcdb-w55-lanes-").FullName;
        try
        {
            Assert.Equal(HResults.S_OK, Registration(1));

            byte[] fixture = ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(TableReadFixture);
            string dbPath = Path.Combine(work, "r-oracle-1-t1.accdb");
            File.WriteAllBytes(dbPath, fixture);

            RunNet48Lane(work, dbPath);
            RunNet10Lane(work, dbPath);
            RunCalcVbaLane(work, dbPath, "vm3");
            RunCalcVbaLane(work, dbPath, "jit");

            // All lanes opened read-only: fixture bytes remain identical.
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

    private void RunNet48Lane(string work, string dbPath)
    {
        string laneDir = Path.Combine(work, "net48");
        Directory.CreateDirectory(laneDir);
        string sourcePath = Path.Combine(laneDir, "Net48Client.cs");
        string exePath = Path.Combine(laneDir, "Net48Client.exe");

        // C# 5 compatible source for Framework 4.8 csc.exe.
        string source = """
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class Net48Client
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Expected dbPath argument.");
            return 2;
        }
        if (!Environment.Is64BitProcess || Environment.Version.Major != 4)
        {
            Console.Error.WriteLine("Unexpected runtime: " + Environment.Version);
            return 3;
        }

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string dbPath = args[0];
        Console.WriteLine("net48 runtime=" + Environment.Version + " x64=" + Environment.Is64BitProcess);

        Type engType = Type.GetTypeFromProgID("CalcDb.DBEngine", true);
        dynamic eng = Activator.CreateInstance(engType);
        string engVer = (string)eng.Version;
        if (engVer != "16.0")
        {
            throw new InvalidOperationException("Expected CalcDb.DBEngine Version 16.0, got " + engVer);
        }
        Console.WriteLine("net48 dao Version=" + engVer);

        dynamic db = eng.OpenDatabase(dbPath, false, true);
        dynamic rs = db.OpenRecordset("T1", 1);
        int rowCount = 0;
        while (!(bool)rs.EOF)
        {
            rowCount++;
            dynamic fields = rs.Fields;
            dynamic sField = fields["S"];
            string sVal = (string)sField.Value;
            Console.WriteLine("net48 dao row=" + rowCount + ";S=" + sVal);
            Marshal.FinalReleaseComObject(sField);
            Marshal.FinalReleaseComObject(fields);
            rs.MoveNext();
        }
        if (rowCount != 2)
        {
            throw new InvalidOperationException("Expected 2 rows, got " + rowCount);
        }

        // Timed scan loop for W-01/dao-cost (kmxv) baseline telemetry.
        const int iterations = 100;
        int totalRows = 0;
        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            rs.MoveFirst();
            while (!(bool)rs.EOF)
            {
                dynamic fields = rs.Fields;
                dynamic sField = fields["S"];
                object val = sField.Value;
                if (val == null)
                {
                    throw new InvalidOperationException("Unexpected null S.");
                }
                Marshal.FinalReleaseComObject(sField);
                Marshal.FinalReleaseComObject(fields);
                totalRows++;
                rs.MoveNext();
            }
        }
        sw.Stop();
        Console.WriteLine("net48 dao-scan iters=" + iterations + " rows=" + totalRows + " elapsedMs=" + sw.Elapsed.TotalMilliseconds.ToString("F2"));

        rs.Close();
        db.Close();
        Marshal.FinalReleaseComObject(rs);
        Marshal.FinalReleaseComObject(db);
        Marshal.FinalReleaseComObject(eng);

        Type connType = Type.GetTypeFromProgID("CalcDb.Connection", true);
        dynamic conn = Activator.CreateInstance(connType);
        string connVer = (string)conn.Version;
        if (connVer != "10.0")
        {
            throw new InvalidOperationException("Expected CalcDb.Connection Version 10.0, got " + connVer);
        }
        Console.WriteLine("net48 ado Version=" + connVer);
        conn.Open("Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" + dbPath + ";Mode=Read;");
        dynamic adoRs = conn.Execute("SELECT ID, S FROM T1 ORDER BY ID");
        while (!(bool)adoRs.EOF)
        {
            dynamic fields = adoRs.Fields;
            dynamic f0 = fields[0];
            dynamic f1 = fields[1];
            Console.WriteLine("net48 ado=" + f0.Value + ":" + f1.Value);
            Marshal.FinalReleaseComObject(f1);
            Marshal.FinalReleaseComObject(f0);
            Marshal.FinalReleaseComObject(fields);
            adoRs.MoveNext();
        }
        adoRs.Close();
        conn.Close();
        Marshal.FinalReleaseComObject(adoRs);
        Marshal.FinalReleaseComObject(conn);

        Console.WriteLine("net48 lane ok");
        return 0;
    }
}
""";
        File.WriteAllText(sourcePath, source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        (int compileExit, string compileOut) = RunProcess(
            Net48CscPath,
            ["/nologo", "/platform:x64", "/optimize+", "/reference:Microsoft.CSharp.dll", "/out:" + exePath, sourcePath],
            laneDir,
            timeoutSeconds: 60);
        log.WriteLine(compileOut);
        Assert.True(compileExit == 0, $"csc.exe failed ({compileExit}): {compileOut}");

        (int runExit, string runOut) = RunProcess(exePath, [dbPath], laneDir, timeoutSeconds: 60);
        log.WriteLine(runOut);
        Assert.True(runExit == 0, $".NET 4.8 client failed ({runExit}): {runOut}");
        Assert.Contains("net48 dao Version=16.0", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 dao row=1;S=alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 dao row=2;S=Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 dao-scan iters=100 rows=200", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 ado Version=10.0", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 ado=1:alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 ado=2:Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 lane ok", runOut, StringComparison.Ordinal);
    }

    private void RunNet10Lane(string work, string dbPath)
    {
        string laneDir = Path.Combine(work, "net10");
        Directory.CreateDirectory(laneDir);

        string csproj = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <PlatformTarget>x64</PlatformTarget>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
""";
        string program = """
using System.Runtime.InteropServices;

if (args.Length != 1)
{
    Console.Error.WriteLine("Expected dbPath argument.");
    return 2;
}
if (Environment.Version.Major != 10)
{
    Console.Error.WriteLine($"Unexpected .NET version: {Environment.Version}");
    return 3;
}

string dbPath = args[0];
Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine($"net10 runtime={Environment.Version} desc={RuntimeInformation.FrameworkDescription}");

RunInApartment("STA", ApartmentState.STA, dbPath);
RunInApartment("MTA", ApartmentState.MTA, dbPath);

GC.Collect();
GC.WaitForPendingFinalizers();
Console.WriteLine("net10 lane ok");
return 0;

static void RunInApartment(string label, ApartmentState state, string dbPath)
{
    Exception? error = null;
    var thread = new Thread(() =>
    {
        try
        {
            ExerciseBoth(label, dbPath);
        }
        catch (Exception ex)
        {
            error = ex;
        }
    });
    thread.SetApartmentState(state);
    thread.Start();
    thread.Join();
    if (error is not null)
    {
        throw new InvalidOperationException($"{label} failed", error);
    }
}

static void ExerciseBoth(string label, string dbPath)
{
    Type engType = Type.GetTypeFromProgID("CalcDb.DBEngine", throwOnError: true)!;
    dynamic eng = Activator.CreateInstance(engType)!;
    string engVer = (string)eng.Version;
    if (engVer != "16.0")
    {
        throw new InvalidOperationException($"{label} DAO Version mismatch: {engVer}");
    }
    dynamic db = eng.OpenDatabase(dbPath, false, true);
    dynamic rs = db.OpenRecordset("T1", 1);
    int rows = 0;
    while (!(bool)rs.EOF)
    {
        rows++;
        dynamic fields = rs.Fields;
        dynamic sField = fields["S"];
        Console.WriteLine($"net10 {label} dao row={rows};S={(string)sField.Value}");
        Marshal.FinalReleaseComObject(sField);
        Marshal.FinalReleaseComObject(fields);
        rs.MoveNext();
    }
    if (rows != 2)
    {
        throw new InvalidOperationException($"{label} expected 2 DAO rows, got {rows}");
    }
    rs.Close();
    db.Close();
    Marshal.FinalReleaseComObject(rs);
    Marshal.FinalReleaseComObject(db);
    Marshal.FinalReleaseComObject(eng);

    Type connType = Type.GetTypeFromProgID("CalcDb.Connection", throwOnError: true)!;
    dynamic conn = Activator.CreateInstance(connType)!;
    string connVer = (string)conn.Version;
    if (connVer != "10.0")
    {
        throw new InvalidOperationException($"{label} ADO Version mismatch: {connVer}");
    }
    conn.Open($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={dbPath};Mode=Read;");
    dynamic adoRs = conn.Execute("SELECT ID, S FROM T1 ORDER BY ID");
    while (!(bool)adoRs.EOF)
    {
        dynamic fields = adoRs.Fields;
        dynamic f0 = fields[0];
        dynamic f1 = fields[1];
        Console.WriteLine($"net10 {label} ado={f0.Value}:{f1.Value}");
        Marshal.FinalReleaseComObject(f1);
        Marshal.FinalReleaseComObject(f0);
        Marshal.FinalReleaseComObject(fields);
        adoRs.MoveNext();
    }
    adoRs.Close();
    conn.Close();
    Marshal.FinalReleaseComObject(adoRs);
    Marshal.FinalReleaseComObject(conn);
}
""";
        File.WriteAllText(Path.Combine(laneDir, "Net10Lane.csproj"), csproj, Encoding.UTF8);
        File.WriteAllText(Path.Combine(laneDir, "Program.cs"), program, Encoding.UTF8);

        (int buildExit, string buildOut) = RunProcess(
            "dotnet",
            ["build", "-c", "Release"],
            laneDir,
            timeoutSeconds: 120);
        log.WriteLine(buildOut);
        Assert.True(buildExit == 0, $"dotnet build net10 failed ({buildExit}): {buildOut}");

        string exePath = Path.Combine(laneDir, "bin", "Release", "net10.0-windows", "Net10Lane.exe");
        (int runExit, string runOut) = RunProcess(exePath, [dbPath], laneDir, timeoutSeconds: 60);
        log.WriteLine(runOut);
        Assert.True(runExit == 0, $".NET 10 client failed ({runExit}): {runOut}");
        Assert.Contains("net10 runtime=10.", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA dao row=1;S=alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA dao row=2;S=Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA ado=1:alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA ado=2:Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA dao row=1;S=alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA dao row=2;S=Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA ado=1:alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA ado=2:Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 lane ok", runOut, StringComparison.Ordinal);
    }

    private void RunCalcVbaLane(string work, string dbPath, string backend)
    {
        string laneDir = Path.Combine(work, "calcvba-" + backend);
        Directory.CreateDirectory(laneDir);
        string basPath = Path.Combine(laneDir, "lane.bas");

        string escapedDbPath = dbPath.Replace("\"", "\"\"", StringComparison.Ordinal);
        string bas = $$"""
Option Explicit
Sub Main()
    Dim eng As Object
    Set eng = CreateObject("CalcDb.DBEngine")
    Debug.Print "eng.Version=" & eng.Version
    Dim db As Object
    Set db = eng.OpenDatabase("{{escapedDbPath}}", False, True)
    Dim rs As Object
    Set rs = db.OpenRecordset("T1", 1)
    Dim rowNum As Long
    rowNum = 0
    Dim flds As Object
    Do While Not rs.EOF
        rowNum = rowNum + 1
        Set flds = rs.Fields
        Debug.Print "row=" & rowNum & ";S=" & flds.Item("S").Value & ";rsFields=" & rs.Fields("S").Value & ";rsIdx=" & rs.Fields(0).Value
        rs.MoveNext
    Loop
    rs.Close
    db.Close

    Dim conn As Object
    Set conn = CreateObject("CalcDb.Connection")
    Debug.Print "conn.Version=" & conn.Version
    conn.Open "Provider=Microsoft.ACE.OLEDB.12.0;Data Source={{escapedDbPath}};Mode=Read;"
    Dim adoRs As Object
    Set adoRs = conn.Execute("SELECT ID, S FROM T1 ORDER BY ID")
    Dim adoFlds As Object
    Do While Not adoRs.EOF
        Set adoFlds = adoRs.Fields
        Debug.Print "ado=" & adoFlds.Item(0).Value & ":" & adoFlds.Item(1).Value & ";adoFields=" & adoRs.Fields("S").Value & ";adoIdx=" & adoRs.Fields(0).Value
        adoRs.MoveNext
    Loop
    adoRs.Close
    conn.Close
End Sub
""";
        File.WriteAllText(basPath, bas, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        (int exit, string output) = RunProcess(
            CalcVbaCliPath,
            ["run", basPath, "--backend", backend, "--policy", "full"],
            laneDir,
            timeoutSeconds: 60);
        log.WriteLine($"=== CalcVBA ({backend}) ===\n{output}");
        Assert.True(exit == 0, $"CalcVBA ({backend}) failed ({exit}): {output}");
        Assert.Contains("eng.Version=16.0", output, StringComparison.Ordinal);
        Assert.Contains("row=1;S=alpha;rsFields=alpha;rsIdx=1", output, StringComparison.Ordinal);
        Assert.Contains("row=2;S=Bä€;rsFields=Bä€;rsIdx=2", output, StringComparison.Ordinal);
        Assert.Contains("conn.Version=10.0", output, StringComparison.Ordinal);
        Assert.Contains("ado=1:alpha;adoFields=alpha;adoIdx=1", output, StringComparison.Ordinal);
        Assert.Contains("ado=2:Bä€;adoFields=Bä€;adoIdx=2", output, StringComparison.Ordinal);
    }

    private static (int ExitCode, string Output) RunProcess(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        int timeoutSeconds)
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
        string stdErr = stdErrTask.Result;
        return (process.ExitCode, stdOut + stdErr);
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
