using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using Microsoft.Win32;
using static CalcDb.Com.Tests.NativeRoute;

namespace CalcDb.Com.Tests;

/// <summary>
/// Out-of-process multi-client lane verification for <c>W-08/activation-route-matrix</c> (<c>6w9p</c>),
/// <c>W-01/dao-cost</c> (<c>kmxv</c>; II-15 §4.1 <c>ACT-THREAD</c>, <c>T-INT-63</c>), and
/// <c>W-02/target-declarations</c> (<c>bxj6</c>) / <c>W-02/native-declarations-values</c> (<c>b8jm</c>; <c>FND-ABI</c>):
/// registers published <c>artifacts/native/CalcDb.dll</c> per-user under HKCU inside <c>try/finally</c> with
/// exact before/after HKCU snapshot checks, then exercises <c>CalcDb.DBEngine</c>, <c>CalcDb.Connection</c>,
/// and <c>CalcDb.Command</c> against a fresh copy of <c>r-oracle-1-t1.accdb</c> and a synthetic <c>AbiTypes</c>
/// ACCDB across:
/// <list type="bullet">
/// <item>Lane A: .NET Framework 4.8 x64 (<c>csc.exe</c> late-bound <c>dynamic</c> + <c>ParameterModifier</c> ByRef + timed DAO scan loop)</item>
/// <item>Lane B: .NET 10 LTS x64 (STA and MTA COM creation, FND-ABI type round-trips, GetRows 2D SAFEARRAY, ByRef, and final release)</item>
/// <item>Lane C: CalcVBA (<c>calcvba-cli.exe</c> with <c>--policy full</c> on both <c>vm3</c> and <c>jit</c>, plus <c>check --portability</c>)</item>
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

            string abiPath = Path.Combine(work, "abi-types.accdb");
            CreateAbiTypesDatabase(abiPath);
            byte[] abiBytes = File.ReadAllBytes(abiPath);

            RunNet48Lane(work, dbPath, abiPath);
            RunNet10Lane(work, dbPath, abiPath);
            RunCalcVbaLane(work, dbPath, abiPath, "vm3");
            RunCalcVbaLane(work, dbPath, abiPath, "jit");

            // All lanes opened read-only: fixture bytes remain identical.
            Assert.Equal(fixture, File.ReadAllBytes(dbPath));
            Assert.Equal(abiBytes, File.ReadAllBytes(abiPath));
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

    private void RunNet48Lane(string work, string dbPath, string abiPath)
    {
        string laneDir = Path.Combine(work, "net48");
        Directory.CreateDirectory(laneDir);
        string sourcePath = Path.Combine(laneDir, "Net48Client.cs");
        string exePath = Path.Combine(laneDir, "Net48Client.exe");

        // C# 5 compatible source for Framework 4.8 csc.exe.
        string source = """
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

internal static class Net48Client
{
    private static object InvokePropertyGet(object target, string name, params object[] args)
    {
        return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, args);
    }

    private static object InvokeByRef0(object target, string name, object initial, out object after)
    {
        object[] args = new object[] { initial };
        ParameterModifier pm = new ParameterModifier(1);
        pm[0] = true;
        object result = target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args, new ParameterModifier[] { pm }, null, null);
        after = args[0];
        return result;
    }

    private static void VerifyAbiTypes(dynamic eng, string abiPath)
    {
        dynamic abiDb = eng.OpenDatabase(abiPath, false, true);
        dynamic rsAbi = abiDb.OpenRecordset("SELECT ID, R8, Cy, Dt, B, S, Date() AS TodayDt, Now() AS NowDt FROM AbiTypes ORDER BY ID", 4);
        dynamic f1 = rsAbi.Fields;
        int id1 = Convert.ToInt32(f1["ID"].Value);
        double r8_1 = Convert.ToDouble(f1["R8"].Value);
        decimal cy_1 = Convert.ToDecimal(f1["Cy"].Value);
        DateTime dt_1 = (DateTime)f1["Dt"].Value;
        bool b_1 = (bool)f1["B"].Value;
        string s_1 = (string)f1["S"].Value;
        dynamic sParam1 = InvokePropertyGet((object)rsAbi, "Fields", "S");
        string sParamVal1 = (string)sParam1.Value;
        DateTime today1 = (DateTime)f1["TodayDt"].Value;
        DateTime now1 = (DateTime)f1["NowDt"].Value;
        if (id1 != 1 || r8_1 != 12.5 || cy_1 != 1234.56m || dt_1 != new DateTime(2026, 12, 5, 14, 30, 0) || !b_1 || s_1 != "alpha" || sParamVal1 != "alpha" || today1.Year < 2026 || now1.Year < 2026)
        {
            throw new InvalidOperationException("net48 dao abi row 1 mismatch");
        }
        Marshal.FinalReleaseComObject(sParam1);
        Marshal.FinalReleaseComObject(f1);

        rsAbi.MoveNext();
        dynamic f2 = rsAbi.Fields;
        object cy_2 = f2["Cy"].Value;
        bool b_2 = (bool)f2["B"].Value;
        string s_2 = (string)f2["S"].Value;
        if (cy_2 != DBNull.Value || b_2 || s_2 != "Bä€")
        {
            throw new InvalidOperationException("net48 dao abi row 2 mismatch");
        }
        Marshal.FinalReleaseComObject(f2);
        rsAbi.Close();
        Marshal.FinalReleaseComObject(rsAbi);

        dynamic rsArr = abiDb.OpenRecordset("SELECT ID, Cy, Dt, B FROM AbiTypes ORDER BY ID", 4);
        object[,] arr = (object[,])rsArr.GetRows(2);
        if (arr.Rank != 2 || arr.GetLength(0) != 4 || arr.GetLength(1) != 2 || Convert.ToInt32(arr[0, 0]) != 1 || Convert.ToDecimal(arr[1, 0]) != 1234.56m || arr[1, 1] != DBNull.Value || ((DateTime)arr[2, 1]).Year != 2026 || !(bool)arr[3, 0] || (bool)arr[3, 1])
        {
            throw new InvalidOperationException("net48 dao GetRows 2D SAFEARRAY mismatch");
        }
        rsArr.Close();
        Marshal.FinalReleaseComObject(rsArr);

        dynamic rsDyn = abiDb.OpenRecordset("AbiTypes", 2);
        object stepOut;
        InvokeByRef0((object)rsDyn, "Move", 1, out stepOut);
        dynamic dynS2 = InvokePropertyGet((object)rsDyn, "Fields", "S");
        string dynS2Val = (string)dynS2.Value;
        Marshal.FinalReleaseComObject(dynS2);
        object critOut;
        InvokeByRef0((object)rsDyn, "FindFirst", "ID = 1", out critOut);
        dynamic dynS1 = InvokePropertyGet((object)rsDyn, "Fields", "S");
        string dynS1Val = (string)dynS1.Value;
        Marshal.FinalReleaseComObject(dynS1);
        if (dynS2Val != "Bä€" || dynS1Val != "alpha")
        {
            throw new InvalidOperationException("net48 dao ByRef Move/FindFirst mismatch");
        }
        rsDyn.Close();
        Marshal.FinalReleaseComObject(rsDyn);
        abiDb.Close();
        Marshal.FinalReleaseComObject(abiDb);
        Console.WriteLine("net48 dao abi ok");

        Type connType = Type.GetTypeFromProgID("CalcDb.Connection", true);
        dynamic abiConn = Activator.CreateInstance(connType);
        abiConn.Open("Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" + abiPath + ";Mode=Read;");
        dynamic adoAbi = abiConn.Execute("SELECT ID, R8, Cy, Dt, B, S, Date() AS TodayDt, Now() AS NowDt FROM AbiTypes ORDER BY ID");
        dynamic af1 = adoAbi.Fields;
        dynamic adoSParam1 = InvokePropertyGet((object)adoAbi, "Fields", "S");
        if (Convert.ToInt32(af1["ID"].Value) != 1 || Convert.ToDouble(af1["R8"].Value) != 12.5 || Convert.ToDecimal(af1["Cy"].Value) != 1234.56m || (DateTime)af1["Dt"].Value != new DateTime(2026, 12, 5, 14, 30, 0) || !(bool)af1["B"].Value || (string)adoSParam1.Value != "alpha" || ((DateTime)af1["TodayDt"].Value).Year < 2026 || ((DateTime)af1["NowDt"].Value).Year < 2026)
        {
            throw new InvalidOperationException("net48 ado abi row 1 mismatch");
        }
        Marshal.FinalReleaseComObject(adoSParam1);
        Marshal.FinalReleaseComObject(af1);
        adoAbi.MoveNext();
        dynamic af2 = adoAbi.Fields;
        if (af2["Cy"].Value != DBNull.Value || (string)af2["S"].Value != "Bä€")
        {
            throw new InvalidOperationException("net48 ado abi row 2 mismatch");
        }
        Marshal.FinalReleaseComObject(af2);
        adoAbi.MoveFirst();
        object[,] adoArr = (object[,])adoAbi.GetRows(-1);
        if (adoArr.Rank != 2 || adoArr.GetLength(0) != 8 || adoArr.GetLength(1) != 2 || adoArr[2, 1] != DBNull.Value || (string)adoArr[5, 1] != "Bä€")
        {
            throw new InvalidOperationException("net48 ado GetRows 2D SAFEARRAY mismatch");
        }
        adoAbi.Close();
        Marshal.FinalReleaseComObject(adoAbi);

        Type cmdType = Type.GetTypeFromProgID("CalcDb.Command", true);
        dynamic cmd = Activator.CreateInstance(cmdType);
        cmd.ActiveConnection = abiConn;
        cmd.CommandText = "SELECT ID, S FROM AbiTypes ORDER BY ID";
        object raOut;
        dynamic cmdRs = InvokeByRef0((object)cmd, "Execute", -99, out raOut);
        dynamic cmdS = InvokePropertyGet((object)cmdRs, "Fields", "S");
        string cmdSVal = (string)cmdS.Value;
        Marshal.FinalReleaseComObject(cmdS);
        cmdRs.Close();
        Marshal.FinalReleaseComObject(cmdRs);
        Marshal.FinalReleaseComObject(cmd);
        if (Convert.ToInt32(raOut) != 0 || cmdSVal != "alpha")
        {
            throw new InvalidOperationException("net48 ado Command.Execute ByRef mismatch");
        }

        Type rsType = Type.GetTypeFromProgID("CalcDb.Recordset", true);
        dynamic adoNav = Activator.CreateInstance(rsType);
        adoNav.CursorLocation = 3;
        adoNav.Open("SELECT ID, S FROM AbiTypes ORDER BY ID", abiConn, 3, 1, 1);
        object adoCritOut;
        InvokeByRef0((object)adoNav, "Find", "ID = 2", out adoCritOut);
        dynamic navS = InvokePropertyGet((object)adoNav, "Fields", "S");
        string navSVal = (string)navS.Value;
        Marshal.FinalReleaseComObject(navS);
        adoNav.Close();
        Marshal.FinalReleaseComObject(adoNav);
        if (navSVal != "Bä€")
        {
            throw new InvalidOperationException("net48 ado Find ByRef mismatch");
        }

        abiConn.Close();
        Marshal.FinalReleaseComObject(abiConn);
        Console.WriteLine("net48 ado abi ok");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Expected dbPath and abiPath arguments.");
            return 2;
        }
        if (!Environment.Is64BitProcess || Environment.Version.Major != 4)
        {
            Console.Error.WriteLine("Unexpected runtime: " + Environment.Version);
            return 3;
        }

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string dbPath = args[0];
        string abiPath = args[1];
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

        VerifyAbiTypes(eng, abiPath);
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

        (int runExit, string runOut) = RunProcess(exePath, [dbPath, abiPath], laneDir, timeoutSeconds: 60);
        log.WriteLine(runOut);
        Assert.True(runExit == 0, $".NET 4.8 client failed ({runExit}): {runOut}");
        Assert.Contains("net48 dao Version=16.0", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 dao row=1;S=alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 dao row=2;S=Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 dao-scan iters=100 rows=200", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 dao abi ok", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 ado abi ok", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 ado Version=10.0", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 ado=1:alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 ado=2:Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net48 lane ok", runOut, StringComparison.Ordinal);
    }

    private void RunNet10Lane(string work, string dbPath, string abiPath)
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
using System.Reflection;
using System.Runtime.InteropServices;

if (args.Length != 2)
{
    Console.Error.WriteLine("Expected dbPath and abiPath arguments.");
    return 2;
}
if (Environment.Version.Major != 10)
{
    Console.Error.WriteLine($"Unexpected .NET version: {Environment.Version}");
    return 3;
}

string dbPath = args[0];
string abiPath = args[1];
Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine($"net10 runtime={Environment.Version} desc={RuntimeInformation.FrameworkDescription}");

RunInApartment("STA", ApartmentState.STA, dbPath, abiPath);
RunInApartment("MTA", ApartmentState.MTA, dbPath, abiPath);

GC.Collect();
GC.WaitForPendingFinalizers();
Console.WriteLine("net10 lane ok");
return 0;

static void RunInApartment(string label, ApartmentState state, string dbPath, string abiPath)
{
    Exception? error = null;
    var thread = new Thread(() =>
    {
        try
        {
            ExerciseBoth(label, dbPath, abiPath);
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

static object? InvokePropertyGet(object target, string name, params object[] args) =>
    target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, args);

static object? InvokeByRef0(object target, string name, object initial, out object? after)
{
    object?[] args = [initial];
    var pm = new ParameterModifier(1);
    pm[0] = true;
    object? result = target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args, [pm], null, null);
    after = args[0];
    return result;
}

static void ExerciseBoth(string label, string dbPath, string abiPath)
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

    dynamic abiDb = eng.OpenDatabase(abiPath, false, true);
    dynamic rsAbi = abiDb.OpenRecordset("SELECT ID, R8, Cy, Dt, B, S, Date() AS TodayDt, Now() AS NowDt FROM AbiTypes ORDER BY ID", 4);
    dynamic f1 = rsAbi.Fields;
    dynamic sParam1 = InvokePropertyGet((object)rsAbi, "Fields", "S")!;
    if (Convert.ToInt32(f1["ID"].Value) != 1
        || Convert.ToDouble(f1["R8"].Value) != 12.5
        || Convert.ToDecimal(f1["Cy"].Value) != 1234.56m
        || (DateTime)f1["Dt"].Value != new DateTime(2026, 12, 5, 14, 30, 0)
        || !(bool)f1["B"].Value
        || (string)f1["S"].Value != "alpha"
        || (string)sParam1.Value != "alpha"
        || ((DateTime)f1["TodayDt"].Value).Year < 2026
        || ((DateTime)f1["NowDt"].Value).Year < 2026)
    {
        throw new InvalidOperationException($"{label} DAO ABI row 1 mismatch");
    }
    Marshal.FinalReleaseComObject(sParam1);
    Marshal.FinalReleaseComObject(f1);
    rsAbi.MoveNext();
    dynamic f2 = rsAbi.Fields;
    if (f2["Cy"].Value != DBNull.Value || (bool)f2["B"].Value || (string)f2["S"].Value != "Bä€")
    {
        throw new InvalidOperationException($"{label} DAO ABI row 2 mismatch");
    }
    Marshal.FinalReleaseComObject(f2);
    rsAbi.Close();
    Marshal.FinalReleaseComObject(rsAbi);

    dynamic rsArr = abiDb.OpenRecordset("SELECT ID, Cy, Dt, B FROM AbiTypes ORDER BY ID", 4);
    object[,] arr = (object[,])rsArr.GetRows(2);
    if (arr.Rank != 2 || arr.GetLength(0) != 4 || arr.GetLength(1) != 2
        || Convert.ToInt32(arr[0, 0]) != 1
        || Convert.ToDecimal(arr[1, 0]) != 1234.56m
        || arr[1, 1] != DBNull.Value
        || ((DateTime)arr[2, 1]).Year != 2026
        || !(bool)arr[3, 0]
        || (bool)arr[3, 1])
    {
        throw new InvalidOperationException($"{label} DAO GetRows 2D SAFEARRAY mismatch");
    }
    rsArr.Close();
    Marshal.FinalReleaseComObject(rsArr);

    dynamic rsDyn = abiDb.OpenRecordset("AbiTypes", 2);
    _ = InvokeByRef0((object)rsDyn, "Move", 1, out _);
    dynamic dynS2 = InvokePropertyGet((object)rsDyn, "Fields", "S")!;
    string dynS2Val = (string)dynS2.Value;
    Marshal.FinalReleaseComObject(dynS2);
    _ = InvokeByRef0((object)rsDyn, "FindFirst", "ID = 1", out _);
    dynamic dynS1 = InvokePropertyGet((object)rsDyn, "Fields", "S")!;
    string dynS1Val = (string)dynS1.Value;
    Marshal.FinalReleaseComObject(dynS1);
    if (dynS2Val != "Bä€" || dynS1Val != "alpha")
    {
        throw new InvalidOperationException($"{label} DAO ByRef Move/FindFirst mismatch");
    }
    rsDyn.Close();
    Marshal.FinalReleaseComObject(rsDyn);
    abiDb.Close();
    Marshal.FinalReleaseComObject(abiDb);
    Marshal.FinalReleaseComObject(eng);
    Console.WriteLine($"net10 {label} dao abi ok");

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
        dynamic f1b = fields[1];
        Console.WriteLine($"net10 {label} ado={f0.Value}:{f1b.Value}");
        Marshal.FinalReleaseComObject(f1b);
        Marshal.FinalReleaseComObject(f0);
        Marshal.FinalReleaseComObject(fields);
        adoRs.MoveNext();
    }
    adoRs.Close();
    conn.Close();
    Marshal.FinalReleaseComObject(adoRs);
    Marshal.FinalReleaseComObject(conn);

    dynamic abiConn = Activator.CreateInstance(connType)!;
    abiConn.Open($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={abiPath};Mode=Read;");
    dynamic adoAbi = abiConn.Execute("SELECT ID, R8, Cy, Dt, B, S, Date() AS TodayDt, Now() AS NowDt FROM AbiTypes ORDER BY ID");
    dynamic af1 = adoAbi.Fields;
    dynamic adoSParam1 = InvokePropertyGet((object)adoAbi, "Fields", "S")!;
    if (Convert.ToInt32(af1["ID"].Value) != 1
        || Convert.ToDouble(af1["R8"].Value) != 12.5
        || Convert.ToDecimal(af1["Cy"].Value) != 1234.56m
        || (DateTime)af1["Dt"].Value != new DateTime(2026, 12, 5, 14, 30, 0)
        || !(bool)af1["B"].Value
        || (string)adoSParam1.Value != "alpha"
        || ((DateTime)af1["TodayDt"].Value).Year < 2026
        || ((DateTime)af1["NowDt"].Value).Year < 2026)
    {
        throw new InvalidOperationException($"{label} ADO ABI row 1 mismatch");
    }
    Marshal.FinalReleaseComObject(adoSParam1);
    Marshal.FinalReleaseComObject(af1);
    adoAbi.MoveNext();
    dynamic af2 = adoAbi.Fields;
    if (af2["Cy"].Value != DBNull.Value || (string)af2["S"].Value != "Bä€")
    {
        throw new InvalidOperationException($"{label} ADO ABI row 2 mismatch");
    }
    Marshal.FinalReleaseComObject(af2);
    adoAbi.MoveFirst();
    object[,] adoArr = (object[,])adoAbi.GetRows(-1);
    if (adoArr.Rank != 2 || adoArr.GetLength(0) != 8 || adoArr.GetLength(1) != 2
        || adoArr[2, 1] != DBNull.Value
        || (string)adoArr[5, 1] != "Bä€")
    {
        throw new InvalidOperationException($"{label} ADO GetRows 2D SAFEARRAY mismatch");
    }
    adoAbi.Close();
    Marshal.FinalReleaseComObject(adoAbi);

    Type cmdType = Type.GetTypeFromProgID("CalcDb.Command", throwOnError: true)!;
    dynamic cmd = Activator.CreateInstance(cmdType)!;
    cmd.ActiveConnection = abiConn;
    cmd.CommandText = "SELECT ID, S FROM AbiTypes ORDER BY ID";
    dynamic cmdRs = InvokeByRef0((object)cmd, "Execute", -99, out object? raOut)!;
    dynamic cmdS = InvokePropertyGet((object)cmdRs, "Fields", "S")!;
    string cmdSVal = (string)cmdS.Value;
    Marshal.FinalReleaseComObject(cmdS);
    cmdRs.Close();
    Marshal.FinalReleaseComObject(cmdRs);
    Marshal.FinalReleaseComObject(cmd);
    if (Convert.ToInt32(raOut) != 0 || cmdSVal != "alpha")
    {
        throw new InvalidOperationException($"{label} ADO Command.Execute ByRef mismatch");
    }

    Type rsType = Type.GetTypeFromProgID("CalcDb.Recordset", throwOnError: true)!;
    dynamic adoNav = Activator.CreateInstance(rsType)!;
    adoNav.CursorLocation = 3;
    adoNav.Open("SELECT ID, S FROM AbiTypes ORDER BY ID", abiConn, 3, 1, 1);
    _ = InvokeByRef0((object)adoNav, "Find", "ID = 2", out _);
    dynamic navS = InvokePropertyGet((object)adoNav, "Fields", "S")!;
    string navSVal = (string)navS.Value;
    Marshal.FinalReleaseComObject(navS);
    adoNav.Close();
    Marshal.FinalReleaseComObject(adoNav);
    if (navSVal != "Bä€")
    {
        throw new InvalidOperationException($"{label} ADO Find ByRef mismatch");
    }

    abiConn.Close();
    Marshal.FinalReleaseComObject(abiConn);
    Console.WriteLine($"net10 {label} ado abi ok");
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
        (int runExit, string runOut) = RunProcess(exePath, [dbPath, abiPath], laneDir, timeoutSeconds: 60);
        log.WriteLine(runOut);
        Assert.True(runExit == 0, $".NET 10 client failed ({runExit}): {runOut}");
        Assert.Contains("net10 runtime=10.", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA dao row=1;S=alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA dao row=2;S=Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA dao abi ok", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA ado=1:alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA ado=2:Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 STA ado abi ok", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA dao row=1;S=alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA dao row=2;S=Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA dao abi ok", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA ado=1:alpha", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA ado=2:Bä€", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 MTA ado abi ok", runOut, StringComparison.Ordinal);
        Assert.Contains("net10 lane ok", runOut, StringComparison.Ordinal);
    }

    private void RunCalcVbaLane(string work, string dbPath, string abiPath, string backend)
    {
        string laneDir = Path.Combine(work, "calcvba-" + backend);
        Directory.CreateDirectory(laneDir);
        string basPath = Path.Combine(laneDir, "lane.bas");

        string escapedDbPath = dbPath.Replace("\"", "\"\"", StringComparison.Ordinal);
        string escapedAbiPath = abiPath.Replace("\"", "\"\"", StringComparison.Ordinal);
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

    Dim abiDb As Object
    Set abiDb = eng.OpenDatabase("{{escapedAbiPath}}", False, True)
    Dim abiRs As Object
    Set abiRs = abiDb.OpenRecordset("SELECT ID, R8, Cy, Dt, B, S, Date() AS TodayDt, Now() AS NowDt FROM AbiTypes ORDER BY ID", 4)
    Dim vId As Variant, vR8 As Variant, vCy As Variant, vDt As Variant, vB As Variant, vS As Variant, vToday As Variant, vNow As Variant
    vId = abiRs.Fields("ID").Value
    vR8 = abiRs.Fields("R8").Value
    vCy = abiRs.Fields("Cy").Value
    vDt = abiRs.Fields("Dt").Value
    vB = abiRs.Fields("B").Value
    vS = abiRs.Fields("S").Value
    vToday = abiRs.Fields("TodayDt").Value
    vNow = abiRs.Fields("NowDt").Value
    Debug.Print "dao-abi1=" & VarType(vId) & ":" & vId & "|" & VarType(vR8) & ":" & vR8 & "|" & VarType(vCy) & ":" & vCy & "|" & VarType(vDt) & ":" & Format$(vDt, "yyyy-mm-dd") & "|" & VarType(vB) & ":" & vB & "|" & VarType(vS) & ":" & vS & "|" & VarType(vToday) & "|" & VarType(vNow)
    abiRs.MoveNext
    Debug.Print "dao-abi2=null:" & IsNull(abiRs.Fields("Cy").Value) & "|S:" & abiRs.Fields("S").Value
    abiRs.Close

    Dim arrRs As Object
    Set arrRs = abiDb.OpenRecordset("SELECT ID, Cy, Dt, B FROM AbiTypes ORDER BY ID", 4)
    Dim m As Variant
    m = arrRs.GetRows(2)
    Debug.Print "dao-getrows=" & VarType(m) & ":" & LBound(m, 1) & "-" & UBound(m, 1) & "," & LBound(m, 2) & "-" & UBound(m, 2) & "|cy10=" & VarType(m(1, 0)) & ":" & m(1, 0) & "|cy11null=" & IsNull(m(1, 1)) & "|dt1=" & VarType(m(2, 1)) & "|b=" & m(3, 0) & "," & m(3, 1)
    arrRs.Close

    Dim dynRs As Object
    Set dynRs = abiDb.OpenRecordset("AbiTypes", 2)
    Dim stepRows As Long
    stepRows = 1
    dynRs.Move stepRows
    Debug.Print "dao-byref-move=" & dynRs.Fields("S").Value
    Dim crit As String
    crit = "ID = 1"
    dynRs.FindFirst crit
    Debug.Print "dao-byref-find=" & dynRs.Fields("S").Value
    dynRs.Close
    abiDb.Close

    Dim abiConn As Object
    Set abiConn = CreateObject("CalcDb.Connection")
    abiConn.Open "Provider=Microsoft.ACE.OLEDB.12.0;Data Source={{escapedAbiPath}};Mode=Read;"
    Dim abiAdo As Object
    Set abiAdo = abiConn.Execute("SELECT ID, R8, Cy, Dt, B, S, Date() AS TodayDt, Now() AS NowDt FROM AbiTypes ORDER BY ID")
    Debug.Print "ado-abi1=" & VarType(abiAdo.Fields("Cy").Value) & ":" & abiAdo.Fields("Cy").Value & "|" & VarType(abiAdo.Fields("Dt").Value) & "|" & VarType(abiAdo.Fields("B").Value) & ":" & abiAdo.Fields("B").Value & "|" & abiAdo.Fields("S").Value & "|" & VarType(abiAdo.Fields("TodayDt").Value) & "|" & VarType(abiAdo.Fields("NowDt").Value)
    abiAdo.MoveNext
    Debug.Print "ado-abi2=null:" & IsNull(abiAdo.Fields("Cy").Value) & "|S:" & abiAdo.Fields("S").Value
    abiAdo.MoveFirst
    Dim adoM As Variant
    adoM = abiAdo.GetRows(-1)
    Debug.Print "ado-getrows=" & VarType(adoM) & ":" & UBound(adoM, 1) & "," & UBound(adoM, 2) & "|s51=" & adoM(5, 1) & "|cy21null=" & IsNull(adoM(2, 1))
    abiAdo.Close

    Dim cmd As Object
    Set cmd = CreateObject("CalcDb.Command")
    Set cmd.ActiveConnection = abiConn
    cmd.CommandText = "SELECT ID, S FROM AbiTypes ORDER BY ID"
    Dim ra As Long
    ra = -99
    Dim cmdRs As Object
    Set cmdRs = cmd.Execute(ra)
    Debug.Print "ado-cmd-ra=" & ra & "|S=" & cmdRs.Fields("S").Value
    cmdRs.Close

    Dim adoNav As Object
    Set adoNav = CreateObject("CalcDb.Recordset")
    adoNav.CursorLocation = 3
    adoNav.Open "SELECT ID, S FROM AbiTypes ORDER BY ID", abiConn, 3, 1, 1
    Dim adoCrit As String
    adoCrit = "ID = 2"
    adoNav.Find adoCrit
    Debug.Print "ado-byref-find=" & adoNav.Fields("S").Value
    adoNav.Close
    abiConn.Close
End Sub
""";
        File.WriteAllText(basPath, bas, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        (int checkExit, string checkOut) = RunProcess(
            CalcVbaCliPath,
            ["check", basPath, "--portability"],
            laneDir,
            timeoutSeconds: 60);
        log.WriteLine($"=== CalcVBA check --portability ({backend}) ===\n{checkOut}");
        Assert.True(checkExit == 0, $"CalcVBA check --portability failed ({checkExit}): {checkOut}");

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
        Assert.Contains("dao-abi1=3:1|5:12.5|6:1234.56|7:2026-12-05|11:True|8:alpha|7|7", output, StringComparison.Ordinal);
        Assert.Contains("dao-abi2=null:True|S:Bä€", output, StringComparison.Ordinal);
        Assert.Contains("dao-getrows=8204:0-3,0-1|cy10=6:1234.56|cy11null=True|dt1=7|b=True,False", output, StringComparison.Ordinal);
        Assert.Contains("dao-byref-move=Bä€", output, StringComparison.Ordinal);
        Assert.Contains("dao-byref-find=alpha", output, StringComparison.Ordinal);
        Assert.Contains("ado-abi1=6:1234.56|7|11:True|alpha|7|7", output, StringComparison.Ordinal);
        Assert.Contains("ado-abi2=null:True|S:Bä€", output, StringComparison.Ordinal);
        Assert.Contains("ado-getrows=8204:7,1|s51=Bä€|cy21null=True", output, StringComparison.Ordinal);
        Assert.Contains("ado-cmd-ra=0|S=alpha", output, StringComparison.Ordinal);
        Assert.Contains("ado-byref-find=Bä€", output, StringComparison.Ordinal);
    }

    private static void CreateAbiTypesDatabase(string abiPath)
    {
        ComLibraries.EnsureRegistered();
        var binding = new HostBinding(0xAB1_0002, Standalone: true, 0, 1, 0, 1, 0);
        nint engPtr = 0;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, ComIids.IDispatch, &engPtr));
        try
        {
            nint dbPtr = InvokeObj(engPtr, "CreateDatabase", abiPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128);
            try
            {
                InvokeVoid(dbPtr, "Execute", "CREATE TABLE AbiTypes (ID LONG CONSTRAINT PK_Abi PRIMARY KEY, R8 DOUBLE, Cy CURRENCY, Dt DATETIME, B YESNO, S TEXT(50))");
                InvokeVoid(dbPtr, "Execute", "INSERT INTO AbiTypes (ID, R8, Cy, Dt, B, S) VALUES (1, 12.5, 1234.56, #2026-12-05 14:30:00#, True, 'alpha')", 128);
                InvokeVoid(dbPtr, "Execute", "INSERT INTO AbiTypes (ID, R8, Cy, Dt, B, S) VALUES (2, -0.25, Null, #2026-01-15 00:00:00#, False, 'Bä€')", 128);
                InvokeVoid(dbPtr, "Close");
            }
            finally
            {
                nint* vt = *(nint**)dbPtr;
                _ = ((delegate* unmanaged<nint, uint>)vt[2])(dbPtr);
            }
        }
        finally
        {
            nint* vt = *(nint**)engPtr;
            _ = ((delegate* unmanaged<nint, uint>)vt[2])(engPtr);
        }
    }

    private static nint InvokeObj(nint dispatch, string name, params object[] args)
    {
        NativeVariant res = InvokeVar(dispatch, name, args);
        Assert.Equal((ushort)VarType.Dispatch, res.Vt);
        return res.Pointer;
    }

    private static void InvokeVoid(nint dispatch, string name, params object[] args)
    {
        NativeVariant res = InvokeVar(dispatch, name, args);
        if (res.Vt == (ushort)VarType.Bstr) Marshal.FreeBSTR(res.Pointer);
        else if (res.Vt is (ushort)VarType.Dispatch or (ushort)VarType.Unknown && res.Pointer != 0)
        {
            nint* vt = *(nint**)res.Pointer;
            _ = ((delegate* unmanaged<nint, uint>)vt[2])(res.Pointer);
        }
    }

    private static NativeVariant InvokeVar(nint dispatch, string name, params object[] args)
    {
        nint* vt = *(nint**)dispatch;
        Guid none = Guid.Empty;
        int dispId = 0;
        fixed (char* pName = name)
        {
            char* namePtr = pName;
            Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)vt[5])(dispatch, &none, &namePtr, 1, 1033, &dispId));
        }
        NativeVariant* cells = stackalloc NativeVariant[Math.Max(1, args.Length)];
        var bstrs = new List<nint>();
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                int slot = args.Length - 1 - i;
                switch (args[i])
                {
                    case int iv: cells[slot] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)iv }; break;
                    case string sv:
                        nint b = Marshal.StringToBSTR(sv);
                        bstrs.Add(b);
                        cells[slot] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = b };
                        break;
                }
            }
            var dp = new DispParams { Args = args.Length == 0 ? 0 : (nint)cells, ArgCount = (uint)args.Length };
            NativeVariant res = default;
            Assert.Equal(0, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)vt[6])(
                dispatch, dispId, &none, 1033, 1, &dp, &res, null, null));
            return res;
        }
        finally
        {
            foreach (nint b in bstrs) Marshal.FreeBSTR(b);
        }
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
