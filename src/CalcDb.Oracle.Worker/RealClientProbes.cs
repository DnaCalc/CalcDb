using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Live Windows x64 ground-truth oracle probes for <c>P0.4</c> (<c>probes/r-act-real-clients/</c>):
/// real COM / managed <c>.NET Framework 4.8</c> &amp; <c>.NET 11</c> clients (<c>ACT-NET48</c>, <c>ACT-NET10</c>,
/// <c>ACT-NOPIA</c>, <c>ACT-PROJECT</c>, <c>ERR-MANAGED</c>), cross-apartment COM marshaling &amp; lifetime
/// (<c>ACT-THREAD/OWNER-BUSY</c>, <c>FINAL-RELEASE</c>, <c>ENGINE-IDENTITY</c>, <c>ACT-NETLIFE</c>),
/// Win32 SxS activation-context propagation &amp; coexistence (<c>ACT-SCOPE</c>, <c>ACT-PROPAGATE</c>,
/// <c>ACT-COEXIST</c> — zero HKCU mutation), and isolated capture of the ACE <c>Recordset.Requery(QueryDef)</c>
/// PIA/IDispatch fault (<c>qualified.md:230-237</c>, task <c>9fkt</c>).
/// </summary>
internal static unsafe class RealClientProbes
{
    private const string Net48CscPath = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe";

    private static readonly Guid ClsidAceDaoDbEngine = new("CD7791B9-43FD-42C5-AE42-8DD2811F0419");
    private static readonly Guid ClsidCalcDbOwnDbEngine = new("D44A3A3E-4FD9-4426-A7B7-8351E8421EBF");
    private static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIClientSecurity = new("0000013D-0000-0000-C000-000000000046");
    private static readonly Guid IidIMarshal = new("00000003-0000-0000-C000-000000000046");

    public static NativeProbeEvent Run(int seq, string programPath, NativeApiProbe probe, string attemptDir, Question question)
    {
        var steps = new List<NativeProbeStep>();
        var notes = new List<string>();
        switch (probe.Scenario)
        {
            case "net48-and-net11-com":
                RunNet48AndNet11Com(attemptDir, question, steps, notes);
                break;
            case "thread-marshaling-and-lifetime":
                RunThreadMarshalingAndLifetime(attemptDir, question, steps, notes);
                break;
            case "sxs-propagation-and-coexist":
                RunSxsPropagationAndCoexist(attemptDir, question, steps, notes);
                break;
            case "pia-requery-fault-isolated":
                RunPiaRequeryFaultIsolated(attemptDir, question, steps, notes);
                break;
            default:
                throw new InvalidOperationException($"Unsupported real-clients scenario '{probe.Scenario}'.");
        }

        return new NativeProbeEvent
        {
            Seq = seq,
            ProgramPath = programPath,
            Surface = probe.Surface,
            Scenario = probe.Scenario,
            Steps = steps,
            Notes = notes.Count > 0 ? notes : null,
        };
    }

    private static string InputPath(string attemptDir, Question question, string role)
    {
        FixtureInput fi = question.Inputs.First(i => i.Role == role);
        return Path.Combine(attemptDir, "inputs", fi.FileName);
    }

    private static string? FindDaoPiaNet452Path()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string candidate = Path.Combine(
            home, ".nuget", "packages", "exceldna.interop.dao", "16.0.0", "lib", "net452",
            "Microsoft.Office.Interop.Access.dao.dll");
        return File.Exists(candidate) ? candidate : null;
    }

    private static string? FindNativeArtifactsDirectory()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            string nativeDir = Path.Combine(dir, "artifacts", "native");
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")) && File.Exists(Path.Combine(nativeDir, "CalcDb.dll")))
            {
                return nativeDir;
            }
        }
        return null;
    }

    private static JsonElement JsonObj(object value)
    {
        string json = JsonSerializer.Serialize(value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string Sanitize(string? s, string attemptDir)
    {
        if (string.IsNullOrEmpty(s))
        {
            return s ?? "";
        }
        int idx = s.IndexOf(attemptDir, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            s = s[..idx] + "<attempt>" + s[(idx + attemptDir.Length)..];
        }
        return s;
    }

    internal static List<object> CaptureRelevantModules()
    {
        var list = new List<object>();
        foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
        {
            string fn = Path.GetFileName(m.FileName);
            string? mapped = ResolveMappedPath(m.BaseAddress);
            string? diskPath = (mapped is not null && File.Exists(mapped)) ? mapped : (File.Exists(m.FileName) ? m.FileName : null);
            bool rel = fn.StartsWith("ACE", StringComparison.OrdinalIgnoreCase)
                || fn.Contains("DAO", StringComparison.OrdinalIgnoreCase)
                || fn.StartsWith("msado", StringComparison.OrdinalIgnoreCase)
                || fn.StartsWith("oledb", StringComparison.OrdinalIgnoreCase)
                || fn.Equals("CalcDb.dll", StringComparison.OrdinalIgnoreCase)
                || fn.Equals("clr.dll", StringComparison.OrdinalIgnoreCase)
                || fn.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase)
                || m.FileName.Contains(@"\Microsoft Office\", StringComparison.OrdinalIgnoreCase)
                || (mapped is not null && mapped.Contains(@"\Microsoft Office\", StringComparison.OrdinalIgnoreCase));
            if (!rel)
            {
                continue;
            }
            string? ver = null;
            string? sha = null;
            if (diskPath is not null)
            {
                try { ver = FileVersionInfo.GetVersionInfo(diskPath).FileVersion; } catch { }
                try
                {
                    using FileStream fs = File.OpenRead(diskPath);
                    sha = Convert.ToHexStringLower(SHA256.HashData(fs));
                }
                catch { }
            }
            list.Add(new
            {
                name = fn,
                path = m.FileName,
                mappedPath = diskPath,
                fileVersion = ver,
                sha256 = sha,
            });
        }
        return list;
    }

    private static string? ResolveMappedPath(nint baseAddr)
    {
        char* buf = stackalloc char[1024];
        uint len = Native.GetMappedFileNameW(Native.GetCurrentProcess(), baseAddr, buf, 1024);
        if (len == 0)
        {
            return null;
        }
        string device = new(buf, 0, (int)len);
        char* target = stackalloc char[1024];
        foreach (string drive in Environment.GetLogicalDrives())
        {
            string letter = drive.TrimEnd('\\');
            if (Native.QueryDosDeviceW(letter, target, 1024) > 0)
            {
                string prefix = new(target);
                if (device.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return letter + device[prefix.Length..];
                }
            }
        }
        return null;
    }

    private static string? ModuleNameOfAddress(nint addr)
    {
        if (addr == 0)
        {
            return null;
        }
        if (!GetModuleHandleExW(0x00000004 /* GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS */ | 0x00000002 /* UNCHANGED_REFCOUNT */, addr, out nint hMod))
        {
            return null;
        }
        char* buf = stackalloc char[1024];
        uint len = GetModuleFileNameW(hMod, buf, 1024);
        if (len == 0)
        {
            return null;
        }
        return Path.GetFileName(new string(buf, 0, (int)len));
    }

    private static string? VtableOwnerModule(nint comPtr, int vtableSlot = 0)
    {
        if (comPtr == 0)
        {
            return null;
        }
        nint* vtbl = *(nint**)comPtr;
        return ModuleNameOfAddress(vtbl[vtableSlot]);
    }

    // =========================================================================
    // Scenario 1: net48-and-net11-com (ACT-NET48, ACT-NET10, ACT-NOPIA, ACT-PROJECT, ERR-MANAGED)
    // =========================================================================

    [ComImport]
    [Guid("00000021-0000-0010-8000-00AA006D2EA4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface INoPiaDaoDbEngine
    {
        [DispId(1610809344)]
        string Version { [return: MarshalAs(UnmanagedType.BStr)] get; }

        [DispId(1610809352)]
        object Errors { [return: MarshalAs(UnmanagedType.IDispatch)] get; }

        [DispId(1610809358)]
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object OpenDatabase(
            [MarshalAs(UnmanagedType.BStr)] string name,
            [Optional] object options,
            [Optional] object readOnly,
            [Optional] object connect);
    }

    [ComImport]
    [Guid("00000071-0000-0010-8000-00AA006D2EA4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface INoPiaDaoDatabase
    {
        [DispId(1610809358)]
        void Close();

        [DispId(1610809359)]
        void Execute([MarshalAs(UnmanagedType.BStr)] string query, [Optional] object options);

        [DispId(1610809383)]
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object OpenRecordset(
            [MarshalAs(UnmanagedType.BStr)] string name,
            [Optional] object type,
            [Optional] object options,
            [Optional] object lockEdit);
    }

    private static void RunNet48AndNet11Com(string attemptDir, Question question, List<NativeProbeStep> steps, List<string> notes)
    {
        string accdbInput = InputPath(attemptDir, question, "accdb");
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        string net48Db = Path.Combine(workDir, "net48-com-copy.accdb");
        string net11Db = Path.Combine(workDir, "net11-com-copy.accdb");
        File.Copy(accdbInput, net48Db, overwrite: true);
        File.Copy(accdbInput, net11Db, overwrite: true);

        // Part A: Genuine x64 .NET Framework 4.8 child client (dynamic IDispatch + NoPIA InterfaceIsIDispatch + embedded DAO PIA when present)
        string? piaPath = FindDaoPiaNet452Path();
        RunNet48ComChild(attemptDir, workDir, net48Db, piaPath, steps, notes);

        // Part B: Genuine x64 .NET 11 client (in-process STA thread, dynamic IDispatch + Type.InvokeMember + NoPIA ComImport)
        RunNet11ComWorkflow(attemptDir, net11Db, steps);

        try { File.Delete(net48Db); } catch { }
        try { File.Delete(net11Db); } catch { }
    }

    private static void RunNet48ComChild(
        string attemptDir,
        string workDir,
        string dbPath,
        string? piaPath,
        List<NativeProbeStep> steps,
        List<string> notes)
    {
        bool hasPia = piaPath is not null && File.Exists(piaPath);
        string csPath = Path.Combine(workDir, "net48-com-client.cs");
        string exePath = Path.Combine(workDir, "net48-com-client.exe");
        File.WriteAllText(csPath, BuildNet48ComClientSource(hasPia), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var cscPsi = new ProcessStartInfo(Net48CscPath)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        cscPsi.ArgumentList.Add("/nologo");
        cscPsi.ArgumentList.Add("/platform:x64");
        cscPsi.ArgumentList.Add("/optimize+");
        cscPsi.ArgumentList.Add("/r:Microsoft.CSharp.dll");
        cscPsi.ArgumentList.Add("/r:System.Core.dll");
        if (hasPia)
        {
            cscPsi.ArgumentList.Add("/define:HAS_DAO_PIA");
            cscPsi.ArgumentList.Add("/link:" + piaPath!);
        }
        cscPsi.ArgumentList.Add("/out:" + exePath);
        cscPsi.ArgumentList.Add(csPath);

        string cscOut, cscErr;
        int cscExit;
        using (Process p = Process.Start(cscPsi) ?? throw new InvalidOperationException("Failed to start net48 csc.exe."))
        {
            Task<string> errTask = p.StandardError.ReadToEndAsync();
            cscOut = p.StandardOutput.ReadToEnd();
            p.WaitForExit(30_000);
            cscErr = errTask.GetAwaiter().GetResult();
            cscExit = p.ExitCode;
        }
        if (cscExit != 0)
        {
            throw new InvalidOperationException($"net48 COM csc.exe failed (exit {cscExit}): {cscOut}\n{cscErr}");
        }

        var runPsi = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        runPsi.ArgumentList.Add(attemptDir);
        runPsi.ArgumentList.Add(dbPath);

        string stdout, stderr;
        int exitCode;
        using (Process p = Process.Start(runPsi) ?? throw new InvalidOperationException("Failed to start net48 COM client."))
        {
            Task<string> errTask = p.StandardError.ReadToEndAsync();
            stdout = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(60_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException("net48 COM client timed out after 60s.");
            }
            stderr = errTask.GetAwaiter().GetResult();
            exitCode = p.ExitCode;
        }
        if (exitCode != 0 && string.IsNullOrWhiteSpace(stdout))
        {
            throw new InvalidOperationException($"net48 COM client failed (exit {exitCode}): {stderr}");
        }

        bool completed = false;
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            completed = doc.RootElement.TryGetProperty("completed", out JsonElement c) && c.ValueKind == JsonValueKind.True;
            foreach (JsonElement el in doc.RootElement.GetProperty("steps").EnumerateArray())
            {
                steps.Add(new NativeProbeStep
                {
                    Name = el.GetProperty("name").GetString() ?? "",
                    Status = el.GetProperty("status").GetString() ?? "",
                    Detail = el.TryGetProperty("detail", out JsonElement d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null,
                    Data = el.TryGetProperty("data", out JsonElement data) ? data.Clone() : null,
                });
            }
        }
        if (!completed)
        {
            throw new InvalidOperationException($"net48 COM client did not complete (exit {exitCode}): {stderr}");
        }
        if (exitCode != 0)
        {
            string hexExit = $"0x{unchecked((uint)exitCode):X8}";
            notes.Add($"net48 COM child completed all steps cleanly before CLR/ACE detach exited with {hexExit}.");
            steps.Add(new NativeProbeStep
            {
                Name = "Net48.ProcessTeardownExit",
                Status = "POST_COMPLETION_EXIT",
                ReturnCode = exitCode,
                Hresult = hexExit,
                Detail = "Observed after Main() completed all operations and flushed stdout.",
            });
        }

        try { File.Delete(csPath); } catch { }
        try { File.Delete(exePath); } catch { }
    }

    private static void RunNet11ComWorkflow(string attemptDir, string dbPath, List<NativeProbeStep> steps)
    {
        // Dynamic IDispatch + Type.InvokeMember + NoPIA ComImport in .NET 11 x64
        Type engType = Type.GetTypeFromProgID("DAO.DBEngine.120", throwOnError: true)!;
        object engObj = Activator.CreateInstance(engType)!;
        dynamic eng = engObj;
        string daoVer = (string)eng.Version;

        // 1. Optional arguments (Type.Missing via InvokeMember AND dynamic omitted args)
        object dbOptObj = engType.InvokeMember(
            "OpenDatabase",
            BindingFlags.InvokeMethod,
            null,
            engObj,
            [dbPath, Type.Missing, Type.Missing, Type.Missing],
            CultureInfo.InvariantCulture)!;
        dynamic dbOpt = dbOptObj;
        string dbOptName = Sanitize((string)dbOpt.Name, attemptDir);
        bool dbOptUpdatable = (bool)dbOpt.Updatable;
        dbOpt.Close();
        Marshal.FinalReleaseComObject(dbOptObj);

        // 2. Dynamic DAO: default properties, IEnumerable (_NewEnum), ByRef, 2D GetRows
        dynamic db = eng.OpenDatabase(dbPath, false, false);
        var userTables = new List<string>();
        foreach (dynamic td in (IEnumerable)db.TableDefs)
        {
            string name = (string)td.Name;
            if (!name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase))
            {
                userTables.Add(name);
            }
            Marshal.FinalReleaseComObject(td);
        }

        dynamic rs = db.OpenRecordset("SELECT ID, Code, L, D, C, Dt, Txt, B, Y FROM Items ORDER BY ID", 2 /* dbOpenDynaset */);
        var fieldNames = new List<string>();
        foreach (dynamic f in (IEnumerable)rs.Fields)
        {
            fieldNames.Add((string)f.Name);
            Marshal.FinalReleaseComObject(f);
        }
        object defaultFieldByName = rs.Fields["Txt"].Value;
        object defaultFieldByIdx = rs.Fields[0].Value;
        dynamic fieldsParam = ((object)rs).GetType().InvokeMember("Fields", BindingFlags.GetProperty, null, rs, new object[] { "Code" })!;
        object codeByParamProp = fieldsParam.Value;
        Marshal.FinalReleaseComObject(fieldsParam);

        // ByRef Move(1) & FindFirst("ID = 1")
        object[] moveArgs = [1];
        var pm1 = new ParameterModifier(1);
        pm1[0] = true;
        ParameterModifier[] pmArr = [pm1];
        ((object)rs).GetType().InvokeMember("Move", BindingFlags.InvokeMethod, null, rs, moveArgs, pmArr, null, null);
        object afterMoveId = rs.Fields["ID"].Value;
        object[] findArgs = ["ID = 1"];
        ((object)rs).GetType().InvokeMember("FindFirst", BindingFlags.InvokeMethod, null, rs, findArgs, pmArr, null, null);
        object afterFindId = rs.Fields["ID"].Value;

        // 2D GetRows(2)
        rs.MoveFirst();
        object[,] daoArr = (object[,])rs.GetRows(2);
        var daoRowsSummary = new
        {
            rank = daoArr.Rank,
            dim0Cols = daoArr.GetLength(0),
            dim1Rows = daoArr.GetLength(1),
            r0Id = Convert.ToInt32(daoArr[0, 0], CultureInfo.InvariantCulture),
            r0Code = Convert.ToString(daoArr[1, 0], CultureInfo.InvariantCulture),
            r0CurrencyType = daoArr[4, 0]?.GetType().FullName,
            r0DateType = daoArr[5, 0]?.GetType().FullName,
            r0BoolType = daoArr[8, 0]?.GetType().FullName,
        };
        rs.Close();
        Marshal.FinalReleaseComObject(rs);

        steps.Add(new NativeProbeStep
        {
            Name = "Net11.DAO.DynamicFeatures",
            Status = "OK",
            Detail = $"runtime={Environment.Version}, daoVer={daoVer}",
            Data = JsonObj(new
            {
                runtime = Environment.Version.ToString(),
                framework = RuntimeInformation.FrameworkDescription,
                daoVersion = daoVer,
                optionalOpen = new { name = dbOptName, updatable = dbOptUpdatable },
                enumeratedUserTables = userTables,
                enumeratedFieldNames = fieldNames,
                defaultProperties = new
                {
                    byNameTxt = Convert.ToString(defaultFieldByName, CultureInfo.InvariantCulture),
                    byIdx0 = Convert.ToInt32(defaultFieldByIdx, CultureInfo.InvariantCulture),
                    byParamCode = Convert.ToString(codeByParamProp, CultureInfo.InvariantCulture),
                },
                byRef = new
                {
                    moveArgAfter = moveArgs[0],
                    idAfterMove1 = Convert.ToInt32(afterMoveId, CultureInfo.InvariantCulture),
                    findArgAfter = findArgs[0],
                    idAfterFindFirst = Convert.ToInt32(afterFindId, CultureInfo.InvariantCulture),
                },
                getRows = daoRowsSummary,
            }),
        });

        // 3. NoPIA early-bound [ComImport] InterfaceIsIDispatch in .NET 11
        var noPiaEng = (INoPiaDaoDbEngine)engObj;
        string noPiaVer = noPiaEng.Version;
        var noPiaDb = (INoPiaDaoDatabase)noPiaEng.OpenDatabase(dbPath, false, true, Type.Missing);
        object noPiaBadSqlErr;
        try
        {
            noPiaDb.OpenRecordset("SELECT * FROM NoSuchTable_ActProbe", 4, Type.Missing, Type.Missing);
            noPiaBadSqlErr = new { threw = false };
        }
        catch (Exception ex)
        {
            noPiaBadSqlErr = DescribeManagedException(ex, eng, null, attemptDir);
        }
        noPiaDb.Close();
        Marshal.FinalReleaseComObject(noPiaDb);

        steps.Add(new NativeProbeStep
        {
            Name = "Net11.DAO.NoPiaComImport",
            Status = "OK",
            Detail = "version=" + noPiaVer,
            Data = JsonObj(new { version = noPiaVer, badSqlProjection = noPiaBadSqlErr }),
        });

        // 4. DAO CLR exception projections: dynamic vs Type.InvokeMember on 4 identical native failures
        var daoErrors = new List<object>();
        (string Name, Action DynamicCall, Action InvokeMemberCall)[] daoCases =
        [
            (
                "missing-file-3024",
                () => { dynamic _ = eng.OpenDatabase(Path.Combine(attemptDir, "work", "no-such-file-3024.accdb")); },
                () => { _ = engType.InvokeMember("OpenDatabase", BindingFlags.InvokeMethod, null, engObj, [Path.Combine(attemptDir, "work", "no-such-file-3024.accdb")], CultureInfo.InvariantCulture); }
            ),
            (
                "bad-sql-3078",
                () => { dynamic _ = db.OpenRecordset("SELECT * FROM NoSuchTable_ActProbe", 4); },
                () => { _ = ((object)db).GetType().InvokeMember("OpenRecordset", BindingFlags.InvokeMethod, null, db, new object[] { "SELECT * FROM NoSuchTable_ActProbe", 4 }); }
            ),
            (
                "duplicate-key-3022",
                () => { db.Execute("INSERT INTO Seq (ID) VALUES (1)", 128); },
                () => { _ = ((object)db).GetType().InvokeMember("Execute", BindingFlags.InvokeMethod, null, db, new object[] { "INSERT INTO Seq (ID) VALUES (1)", 128 }); }
            ),
            (
                "type-mismatch-3464",
                () => { dynamic _ = db.OpenRecordset("SELECT * FROM Items WHERE ID = 'not_a_number'", 4); },
                () => { _ = ((object)db).GetType().InvokeMember("OpenRecordset", BindingFlags.InvokeMethod, null, db, new object[] { "SELECT * FROM Items WHERE ID = 'not_a_number'", 4 }); }
            ),
        ];
        foreach (var c in daoCases)
        {
            object dynProj, invProj;
            try { c.DynamicCall(); dynProj = new { threw = false }; }
            catch (Exception ex) { dynProj = DescribeManagedException(ex, eng, null, attemptDir); }

            try { c.InvokeMemberCall(); invProj = new { threw = false }; }
            catch (Exception ex) { invProj = DescribeManagedException(ex, eng, null, attemptDir); }

            daoErrors.Add(new { failure = c.Name, dynamicProjection = dynProj, invokeMemberProjection = invProj });
        }
        steps.Add(new NativeProbeStep
        {
            Name = "Net11.DAO.ErrorProjections",
            Status = "OK",
            Detail = "4 failures x (dynamic + InvokeMember)",
            Data = JsonObj(daoErrors),
        });

        db.Close();
        Marshal.FinalReleaseComObject(db);
        Marshal.FinalReleaseComObject(engObj);

        // 5. Dynamic ADODB.Connection & Command in .NET 11: GetRows, ByRef RecordsAffected, _NewEnum, 4 failures
        Type connType = Type.GetTypeFromProgID("ADODB.Connection", throwOnError: true)!;
        object connObj = Activator.CreateInstance(connType)!;
        dynamic conn = connObj;
        string adoVer = (string)conn.Version;
        conn.Open($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={dbPath};");

        Type cmdType = Type.GetTypeFromProgID("ADODB.Command", throwOnError: true)!;
        object cmdObj = Activator.CreateInstance(cmdType)!;
        dynamic cmd = cmdObj;
        cmd.ActiveConnection = conn;
        cmd.CommandText = "SELECT ID, Code, Txt FROM Items ORDER BY ID";
        object[] execArgs = [-99];
        dynamic adoRs = cmdType.InvokeMember("Execute", BindingFlags.InvokeMethod, null, cmdObj, execArgs, [pm1], null, null)!;
        var adoFieldNames = new List<string>();
        foreach (dynamic af in (IEnumerable)adoRs.Fields)
        {
            adoFieldNames.Add((string)af.Name);
            Marshal.FinalReleaseComObject(af);
        }
        object adoVal0 = adoRs.Fields["Code"].Value;
        object[,] adoArr = (object[,])adoRs.GetRows(-1);
        var adoGetRowsSummary = new
        {
            rank = adoArr.Rank,
            dim0Cols = adoArr.GetLength(0),
            dim1Rows = adoArr.GetLength(1),
            c0r0 = Convert.ToInt32(adoArr[0, 0], CultureInfo.InvariantCulture),
            c1r0 = Convert.ToString(adoArr[1, 0], CultureInfo.InvariantCulture),
        };
        adoRs.Close();
        Marshal.FinalReleaseComObject(adoRs);
        Marshal.FinalReleaseComObject(cmdObj);

        var adoErrors = new List<object>();
        (string Name, Action Call)[] adoCases =
        [
            ("missing-file", () =>
            {
                dynamic c2 = Activator.CreateInstance(connType)!;
                try { c2.Open($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={Path.Combine(attemptDir, "work", "no-such-file-3024.accdb")};"); }
                finally { Marshal.FinalReleaseComObject(c2); }
            }),
            ("bad-sql", () => { dynamic _ = conn.Execute("SELECT * FROM NoSuchTable_ActProbe"); }),
            ("duplicate-key", () => { dynamic _ = conn.Execute("INSERT INTO Seq (ID) VALUES (1)"); }),
            ("type-mismatch", () => { dynamic _ = conn.Execute("SELECT * FROM Items WHERE ID = 'not_a_number'"); }),
        ];
        foreach (var c in adoCases)
        {
            object proj;
            try { c.Call(); proj = new { threw = false }; }
            catch (Exception ex) { proj = DescribeManagedException(ex, null, conn, attemptDir); }
            adoErrors.Add(new { failure = c.Name, dynamicProjection = proj });
        }

        conn.Close();
        Marshal.FinalReleaseComObject(connObj);

        steps.Add(new NativeProbeStep
        {
            Name = "Net11.ADO.DynamicAndErrors",
            Status = "OK",
            Detail = "adoVer=" + adoVer,
            Data = JsonObj(new
            {
                adoVersion = adoVer,
                recordsAffectedByRefOut = execArgs[0],
                enumeratedFields = adoFieldNames,
                firstCode = Convert.ToString(adoVal0, CultureInfo.InvariantCulture),
                getRows = adoGetRowsSummary,
                errorProjections = adoErrors,
            }),
        });

        steps.Add(new NativeProbeStep
        {
            Name = "Net11.LoadedModules",
            Status = "OK",
            Detail = "in-process .NET 11 COM client modules",
            Data = JsonObj(CaptureRelevantModules()),
        });
    }

    private static object DescribeManagedException(Exception ex, dynamic? daoEng, dynamic? adoConn, string attemptDir)
    {
        var daoErrList = new List<object>();
        if (daoEng is not null)
        {
            try
            {
                dynamic errs = daoEng.Errors;
                int count = (int)errs.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic e = errs[i];
                    daoErrList.Add(new
                    {
                        number = (int)e.Number,
                        source = (string)e.Source,
                        description = Sanitize((string)e.Description, attemptDir),
                    });
                    Marshal.FinalReleaseComObject(e);
                }
                Marshal.FinalReleaseComObject(errs);
            }
            catch { }
        }
        var adoErrList = new List<object>();
        if (adoConn is not null)
        {
            try
            {
                dynamic errs = adoConn.Errors;
                int count = (int)errs.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic e = errs[i];
                    adoErrList.Add(new
                    {
                        number = (int)e.Number,
                        nativeError = (int)e.NativeError,
                        sqlState = (string)e.SQLState,
                        source = (string)e.Source,
                        description = Sanitize((string)e.Description, attemptDir),
                    });
                    Marshal.FinalReleaseComObject(e);
                }
                Marshal.FinalReleaseComObject(errs);
            }
            catch { }
        }

        Exception? inner = ex.InnerException;
        return new
        {
            threw = true,
            exceptionType = ex.GetType().FullName,
            hresult = $"0x{unchecked((uint)ex.HResult):X8}",
            errorCode = ex is COMException cex ? cex.ErrorCode : (int?)null,
            source = ex.Source,
            message = Sanitize(ex.Message, attemptDir),
            innerType = inner?.GetType().FullName,
            innerHresult = inner is not null ? $"0x{unchecked((uint)inner.HResult):X8}" : null,
            innerErrorCode = inner is COMException icex ? icex.ErrorCode : (int?)null,
            innerSource = inner?.Source,
            innerMessage = inner is not null ? Sanitize(inner.Message, attemptDir) : null,
            daoErrors = daoErrList.Count > 0 ? daoErrList : null,
            adoErrors = adoErrList.Count > 0 ? adoErrList : null,
        };
    }

    // =========================================================================
    // Scenario 2: thread-marshaling-and-lifetime
    // (ACT-THREAD/OWNER-BUSY, FINAL-RELEASE, ENGINE-IDENTITY, ACT-NETLIFE)
    // =========================================================================

    private static void RunThreadMarshalingAndLifetime(string attemptDir, Question question, List<NativeProbeStep> steps, List<string> notes)
    {
        string accdbInput = InputPath(attemptDir, question, "accdb");
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);
        string dbPath = Path.Combine(workDir, "marshal-life.accdb");
        string lockPath = Path.Combine(workDir, "marshal-life.laccdb");
        File.Copy(accdbInput, dbPath, overwrite: true);

        // Phase 1 & 2 run directly on the worker's main STA (STA-1) so STA-1 pumps continuously
        // with zero nested-STA blocking or dead-STA finalizer stalls.
        int sta1Tid = (int)Native.GetCurrentThreadId();
        {
            Type engType = Type.GetTypeFromProgID("DAO.DBEngine.120", throwOnError: true)!;
            object engObj = Activator.CreateInstance(engType)!;
            dynamic eng = engObj;
            dynamic wss = eng.Workspaces;
            dynamic ws = wss[0];
            dynamic db = ws.OpenDatabase(dbPath, false, false);

            ws.BeginTrans();
            db.Execute("INSERT INTO U (ID, N) VALUES (9001, 123)", 128);
            dynamic rs = db.OpenRecordset("SELECT ID, N FROM U WHERE ID = 9001", 2);

            nint engDisp = Marshal.GetIDispatchForObject(engObj);
            nint dbDisp = Marshal.GetIDispatchForObject((object)db);
            nint rsDisp = Marshal.GetIDispatchForObject((object)rs);
            nint engUnk = Marshal.GetIUnknownForObject(engObj);

            object RunPeerCheck(string peerName, ApartmentState peerApt)
            {
                int mEng = Native.CoMarshalInterThreadInterfaceInStream(in IidIDispatch, engDisp, out nint sEng);
                int mDb = Native.CoMarshalInterThreadInterfaceInStream(in IidIDispatch, dbDisp, out nint sDb);
                int mRs = Native.CoMarshalInterThreadInterfaceInStream(in IidIDispatch, rsDisp, out nint sRs);
                int mUnk = Native.CoMarshalInterThreadInterfaceInStream(in IidIUnknown, engUnk, out nint sUnk);
                if (mEng < 0 || mDb < 0 || mRs < 0 || mUnk < 0)
                {
                    throw new InvalidOperationException($"Marshal failed: 0x{mEng:X8},0x{mDb:X8},0x{mRs:X8},0x{mUnk:X8}");
                }

                object? peerResult = null;
                Exception? peerEx = null;
                using var peerDone = new ManualResetEventSlim(false);
                var t = new Thread(() =>
                {
                    int peerCoHr = Native.CoInitializeEx(0, peerApt == ApartmentState.STA ? Native.CoInitApartmentThreaded : 0u);
                    try
                    {
                        int peerTid = (int)Native.GetCurrentThreadId();
                        int uEng = Native.CoGetInterfaceAndReleaseStream(sEng, in IidIDispatch, out nint pEng);
                        int uDb = Native.CoGetInterfaceAndReleaseStream(sDb, in IidIDispatch, out nint pDb);
                        int uRs = Native.CoGetInterfaceAndReleaseStream(sRs, in IidIDispatch, out nint pRs);
                        int uUnk = Native.CoGetInterfaceAndReleaseStream(sUnk, in IidIUnknown, out nint pUnk);

                        bool engIsProxy = Native.QueryInterface(pEng, IidIClientSecurity, out nint sec) == 0;
                        if (sec != 0) Native.Release(sec);
                        bool engHasMarshal = Native.QueryInterface(pEng, IidIMarshal, out nint mar) == 0;
                        if (mar != 0) Native.Release(mar);

                        _ = Native.QueryInterface(pEng, IidIUnknown, out nint pEngUnkFromDisp);
                        bool marshaledIdentityEqual = pEngUnkFromDisp == pUnk;
                        if (pEngUnkFromDisp != 0) Native.Release(pEngUnkFromDisp);

                        dynamic proxyEng = Marshal.GetUniqueObjectForIUnknown(pEng);
                        dynamic proxyDb = Marshal.GetUniqueObjectForIUnknown(pDb);
                        dynamic proxyRs = Marshal.GetUniqueObjectForIUnknown(pRs);

                        string proxyVer = (string)proxyEng.Version;
                        dynamic pWss = proxyEng.Workspaces;
                        dynamic pWs0 = pWss[0];
                        dynamic pDbs = pWs0.Databases;
                        int proxyWs0DbCount = (int)pDbs.Count;
                        Marshal.FinalReleaseComObject(pDbs);
                        Marshal.FinalReleaseComObject(pWs0);
                        Marshal.FinalReleaseComObject(pWss);

                        dynamic cntRs = proxyDb.OpenRecordset("SELECT COUNT(*) AS Cnt FROM U WHERE ID = 9001", 4);
                        dynamic cntFlds = cntRs.Fields;
                        dynamic cntF0 = cntFlds[0];
                        int seesUncommitted9001 = Convert.ToInt32(cntF0.Value, CultureInfo.InvariantCulture);
                        Marshal.FinalReleaseComObject(cntF0);
                        Marshal.FinalReleaseComObject(cntFlds);
                        cntRs.Close();
                        Marshal.FinalReleaseComObject(cntRs);

                        dynamic prFlds = proxyRs.Fields;
                        dynamic prIdF = prFlds["ID"];
                        dynamic prNF = prFlds["N"];
                        int proxyRsId = Convert.ToInt32(prIdF.Value, CultureInfo.InvariantCulture);
                        int proxyRsN = Convert.ToInt32(prNF.Value, CultureInfo.InvariantCulture);
                        Marshal.FinalReleaseComObject(prNF);
                        Marshal.FinalReleaseComObject(prIdF);
                        Marshal.FinalReleaseComObject(prFlds);

                        string? proxyErrCode = null;
                        try { dynamic _ = proxyDb.OpenRecordset("SELECT * FROM NoSuchTable_Identity", 4); }
                        catch (COMException cex) { proxyErrCode = $"0x{unchecked((uint)cex.ErrorCode):X8}"; }
                        dynamic pErrs = proxyEng.Errors;
                        int proxyErrorsCount = (int)pErrs.Count;
                        Marshal.FinalReleaseComObject(pErrs);

                        // Separate direct DAO.DBEngine.120 created in peer apartment via CoCreateInstance + GetUniqueObjectForIUnknown
                        int dHr = Native.CoCreateInstance(ClsidAceDaoDbEngine, 0, 1, IidIDispatch, out nint dDisp);
                        nint directUnk = 0;
                        if (dHr >= 0 && dDisp != 0) _ = Native.QueryInterface(dDisp, IidIUnknown, out directUnk);
                        bool directSameIdentityAsMarshaled = directUnk != 0 && directUnk == pUnk;
                        if (directUnk != 0) Native.Release(directUnk);
                        dynamic directEng = Marshal.GetUniqueObjectForIUnknown(dDisp);
                        dynamic dWss = directEng.Workspaces;
                        dynamic dWs0 = dWss[0];
                        dynamic dDbs = dWs0.Databases;
                        int directWs0DbCount = (int)dDbs.Count;
                        dynamic dErrs = directEng.Errors;
                        int directErrorsCount = (int)dErrs.Count;
                        Marshal.FinalReleaseComObject(dErrs);
                        Marshal.FinalReleaseComObject(dDbs);
                        Marshal.FinalReleaseComObject(dWs0);
                        Marshal.FinalReleaseComObject(dWss);
                        Marshal.FinalReleaseComObject(directEng);
                        if (dDisp != 0) Native.Release(dDisp);

                        Marshal.FinalReleaseComObject(proxyRs);
                        Marshal.FinalReleaseComObject(proxyDb);
                        Marshal.FinalReleaseComObject(proxyEng);
                        Native.Release(pRs);
                        Native.Release(pDb);
                        Native.Release(pEng);
                        Native.Release(pUnk);

                        peerResult = new
                        {
                            peer = peerName,
                            peerApartment = peerApt.ToString(),
                            peerTid,
                            ownerStaTid = sta1Tid,
                            unmarshalHresults = new { eng = Native.Hr(uEng), db = Native.Hr(uDb), rs = Native.Hr(uRs), unk = Native.Hr(uUnk) },
                            proxyHasIClientSecurity = engIsProxy,
                            proxyHasIMarshal = engHasMarshal,
                            marshaledIUnknownIdentityEqual = marshaledIdentityEqual,
                            directCreateSameIUnknownIdentity = directSameIdentityAsMarshaled,
                            proxyVersion = proxyVer,
                            proxyWs0DatabasesCount = proxyWs0DbCount,
                            directWs0DatabasesCount = directWs0DbCount,
                            proxySeesOwnerUncommittedRow9001 = seesUncommitted9001,
                            proxyRecordsetValues = new { id = proxyRsId, n = proxyRsN },
                            proxyErrorHresult = proxyErrCode,
                            proxyErrorsCountAfterError = proxyErrorsCount,
                            directErrorsCountAfterProxyError = directErrorsCount,
                        };
                    }
                    catch (Exception ex) { peerEx = ex; }
                    finally
                    {
                        if (peerCoHr >= 0) Native.CoUninitialize();
                        peerDone.Set();
                    }
                });
                t.IsBackground = true;
                t.SetApartmentState(peerApt);
                t.Start();
                if (!PumpWhile(() => !peerDone.IsSet, TimeSpan.FromSeconds(15)))
                {
                    throw new TimeoutException($"RunPeerCheck({peerName}) timed out while STA-1 pumped.");
                }
                PumpFor(TimeSpan.FromMilliseconds(50));
                if (peerEx is not null) throw new InvalidOperationException($"{peerName} failed", peerEx);
                return peerResult!;
            }

            object sta2Identity = RunPeerCheck("STA-2", ApartmentState.STA);
            object mtaIdentity = RunPeerCheck("MTA", ApartmentState.MTA);
            steps.Add(new NativeProbeStep
            {
                Name = "ActThread.EngineIdentity.CrossApartment",
                Status = "OK",
                Detail = "STA-1 -> STA-2 and STA-1 -> MTA via CoMarshalInterThreadInterfaceInStream",
                Data = JsonObj(new { sta2 = sta2Identity, mta = mtaIdentity }),
            });

            // Phase 2: OWNER-BUSY (bounded 150 ms non-pumping window on STA-1 while STA-2 calls through proxy)
            {
                int mEng = Native.CoMarshalInterThreadInterfaceInStream(in IidIDispatch, engDisp, out nint sEng);
                int mDb = Native.CoMarshalInterThreadInterfaceInStream(in IidIDispatch, dbDisp, out nint sDb);
                if (mEng < 0 || mDb < 0) throw new InvalidOperationException("Marshal failed for OWNER-BUSY.");

                using var sta2Ready = new ManualResetEventSlim(false);
                using var startBusyCall = new ManualResetEventSlim(false);
                long baselineMs = -1, busyCallMs = -1;
                string? busyVer = null;
                int busyCount = -1;
                Exception? busyEx = null;

                var sta2 = new Thread(() =>
                {
                    try
                    {
                        _ = Native.CoGetInterfaceAndReleaseStream(sEng, in IidIDispatch, out nint pEng);
                        _ = Native.CoGetInterfaceAndReleaseStream(sDb, in IidIDispatch, out nint pDb);
                        dynamic proxyEng = Marshal.GetUniqueObjectForIUnknown(pEng);
                        dynamic proxyDb = Marshal.GetUniqueObjectForIUnknown(pDb);

                        var sw = Stopwatch.StartNew();
                        _ = (string)proxyEng.Version;
                        sw.Stop();
                        baselineMs = sw.ElapsedMilliseconds;

                        sta2Ready.Set();
                        startBusyCall.Wait();

                        sw.Restart();
                        busyVer = (string)proxyEng.Version;
                        dynamic cRs = proxyDb.OpenRecordset("SELECT COUNT(*) FROM U", 4);
                        dynamic cFlds = cRs.Fields;
                        dynamic cF0 = cFlds[0];
                        busyCount = Convert.ToInt32(cF0.Value, CultureInfo.InvariantCulture);
                        Marshal.FinalReleaseComObject(cF0);
                        Marshal.FinalReleaseComObject(cFlds);
                        cRs.Close();
                        Marshal.FinalReleaseComObject(cRs);
                        sw.Stop();
                        busyCallMs = sw.ElapsedMilliseconds;

                        Marshal.FinalReleaseComObject(proxyDb);
                        Marshal.FinalReleaseComObject(proxyEng);
                        Native.Release(pDb);
                        Native.Release(pEng);
                    }
                    catch (Exception ex) { busyEx = ex; }
                });
                sta2.SetApartmentState(ApartmentState.STA);
                sta2.Start();

                if (!PumpWhile(() => !sta2Ready.IsSet && sta2.IsAlive, TimeSpan.FromSeconds(15)))
                {
                    throw new TimeoutException("OWNER-BUSY STA-2 failed to reach ready.");
                }
                startBusyCall.Set();
                Thread.Sleep(150);
                if (!PumpWhile(() => sta2.IsAlive, TimeSpan.FromSeconds(15)))
                {
                    throw new TimeoutException("OWNER-BUSY STA-2 timed out after STA-1 resumed pumping.");
                }
                sta2.Join();
                if (busyEx is not null) throw new InvalidOperationException("OWNER-BUSY peer failed", busyEx);

                steps.Add(new NativeProbeStep
                {
                    Name = "ActThread.OwnerBusy.150msWindow",
                    Status = "OK",
                    Detail = $"baselineMs={baselineMs}, busyCallMs={busyCallMs}, version={busyVer}, countU={busyCount}",
                    Data = JsonObj(new
                    {
                        ownerNonPumpingWindowMs = 150,
                        baselinePumpingCallMs = baselineMs,
                        duringBusyCallMs = busyCallMs,
                        succeededAfterResume = true,
                        proxyVersion = busyVer,
                        countU = busyCount,
                    }),
                });
            }

            rs.Close();
            ws.Rollback();
            db.Close();
            Native.Release(rsDisp);
            Native.Release(dbDisp);
            Native.Release(engDisp);
            Native.Release(engUnk);
            Marshal.FinalReleaseComObject(rs);
            Marshal.FinalReleaseComObject(db);
            Marshal.FinalReleaseComObject(ws);
            Marshal.FinalReleaseComObject(wss);
            Marshal.FinalReleaseComObject(engObj);
        }

        // Phase 3A: FINAL-RELEASE across apartments with open transaction & .laccdb slot (NO explicit Close!)
        {
            object engObj = Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120", true)!)!;
            dynamic eng = engObj;
            dynamic wss = eng.Workspaces;
            dynamic ws = wss[0];
            dynamic db = ws.OpenDatabase(dbPath, false, false);
            bool laccdbWhileOpen = File.Exists(lockPath);
            long laccdbLenWhileOpen = laccdbWhileOpen ? new FileInfo(lockPath).Length : 0;

            ws.BeginTrans();
            db.Execute("INSERT INTO U (ID, N) VALUES (9002, 42)", 128);
            dynamic rs = db.OpenRecordset("SELECT ID, N FROM U WHERE ID = 9002", 2);
            int inTxnCount = (bool)rs.EOF ? 0 : 1;

            nint rsDisp = Marshal.GetIDispatchForObject((object)rs);
            nint dbDisp = Marshal.GetIDispatchForObject((object)db);
            nint wsDisp = Marshal.GetIDispatchForObject((object)ws);
            _ = Native.CoMarshalInterThreadInterfaceInStream(in IidIDispatch, rsDisp, out nint sRs);
            _ = Native.CoMarshalInterThreadInterfaceInStream(in IidIDispatch, dbDisp, out nint sDb);
            _ = Native.CoMarshalInterThreadInterfaceInStream(in IidIDispatch, wsDisp, out nint sWs);

            // Drop all STA-1 references WITHOUT calling rs.Close() / db.Close() / Rollback()
            Native.Release(rsDisp);
            Native.Release(dbDisp);
            Native.Release(wsDisp);
            Marshal.FinalReleaseComObject(rs);
            Marshal.FinalReleaseComObject(db);
            Marshal.FinalReleaseComObject(ws);

            bool laccdbBeforeMtaRelease = File.Exists(lockPath);
            Exception? mtaEx = null;
            uint rsRelAfter = 999, dbRelAfter = 999, wsRelAfter = 999;
            var mta = new Thread(() =>
            {
                try
                {
                    _ = Native.CoGetInterfaceAndReleaseStream(sRs, in IidIDispatch, out nint pRs);
                    _ = Native.CoGetInterfaceAndReleaseStream(sDb, in IidIDispatch, out nint pDb);
                    _ = Native.CoGetInterfaceAndReleaseStream(sWs, in IidIDispatch, out nint pWs);
                    rsRelAfter = Native.Release(pRs);
                    dbRelAfter = Native.Release(pDb);
                    wsRelAfter = Native.Release(pWs);
                }
                catch (Exception ex) { mtaEx = ex; }
            });
            mta.SetApartmentState(ApartmentState.MTA);
            mta.Start();
            if (!PumpWhile(() => mta.IsAlive, TimeSpan.FromSeconds(15)))
            {
                throw new TimeoutException("Phase 3A MTA release timed out.");
            }
            mta.Join();
            PumpFor(TimeSpan.FromMilliseconds(200));

            bool laccdbAfterMtaReleaseBeforeEngRelease = File.Exists(lockPath);
            Marshal.FinalReleaseComObject(wss);
            Marshal.FinalReleaseComObject(engObj);
            PumpFor(TimeSpan.FromMilliseconds(200));
            bool laccdbAfterEngRelease = File.Exists(lockPath);
            if (mtaEx is not null) throw new InvalidOperationException("Phase 3A MTA release failed", mtaEx);

            int count9002After = QueryCountScalar(dbPath, "SELECT COUNT(*) FROM U WHERE ID = 9002");
            bool laccdbAfterVerifyClose = File.Exists(lockPath);

            steps.Add(new NativeProbeStep
            {
                Name = "ActThread.FinalRelease.CrossApartmentMtaLastRelease",
                Status = "OK",
                Detail = $"laccdbWhileOpen={laccdbWhileOpen}({laccdbLenWhileOpen}B), afterMtaRelease={laccdbAfterMtaReleaseBeforeEngRelease}, afterEngRelease={laccdbAfterEngRelease}, row9002After={count9002After}",
                Data = JsonObj(new
                {
                    laccdbWhileOpen,
                    laccdbLenWhileOpen,
                    inTxnSaw9002 = inTxnCount,
                    laccdbBeforeMtaRelease,
                    mtaReleaseReturnCounts = new { rs = rsRelAfter, db = dbRelAfter, ws = wsRelAfter },
                    laccdbAfterMtaReleaseBeforeEngRelease,
                    laccdbAfterEngRelease,
                    independentReopenCount9002 = count9002After,
                    laccdbAfterVerifyClose,
                }),
            });
        }

        // Phase 3B: ACT-NETLIFE (managed RCWs dropped in NoInlining frame -> GC.Collect + WaitForPendingFinalizers while pumping STA)
        {
            bool laccdbDuringManaged = OpenAndDropUnclosedNoInline(dbPath, lockPath);
            for (int round = 0; round < 3; round++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                Task waitFin = Task.Run(() => GC.WaitForPendingFinalizers());
                if (!PumpWhile(() => !waitFin.IsCompleted, TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException($"Phase 3B GC.WaitForPendingFinalizers round {round} timed out.");
                }
                waitFin.GetAwaiter().GetResult();
                PumpFor(TimeSpan.FromMilliseconds(150));
            }
            bool laccdbAfterGc = File.Exists(lockPath);
            int count9003After = QueryCountScalar(dbPath, "SELECT COUNT(*) FROM U WHERE ID = 9003");
            bool laccdbAfterVerify = File.Exists(lockPath);

            steps.Add(new NativeProbeStep
            {
                Name = "ActNetLife.GcFinalizerReleaseAndRollback",
                Status = "OK",
                Detail = $"laccdbDuring={laccdbDuringManaged}, laccdbAfterGc={laccdbAfterGc}, row9003After={count9003After}",
                Data = JsonObj(new
                {
                    laccdbDuringManagedOpen = laccdbDuringManaged,
                    laccdbAfterGcAndFinalizers = laccdbAfterGc,
                    independentReopenCount9003 = count9003After,
                    laccdbAfterVerifyClose = laccdbAfterVerify,
                }),
            });
        }

        steps.Add(new NativeProbeStep
        {
            Name = "ActThread.LoadedModules",
            Status = "OK",
            Detail = "loaded modules after marshaling & lifetime tests",
            Data = JsonObj(CaptureRelevantModules()),
        });

        try { File.Delete(dbPath); } catch { }
        try { File.Delete(lockPath); } catch { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool OpenAndDropUnclosedNoInline(string dbPath, string lockPath)
    {
        dynamic eng = Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120", true)!)!;
        dynamic ws = eng.Workspaces[0];
        dynamic db = ws.OpenDatabase(dbPath, false, false);
        ws.BeginTrans();
        db.Execute("INSERT INTO U (ID, N) VALUES (9003, 99)", 128);
        dynamic rs = db.OpenRecordset("SELECT ID, N FROM U WHERE ID = 9003", 2);
        _ = rs.Fields["ID"].Value;
        return File.Exists(lockPath);
    }

    private static int QueryCountScalar(string dbPath, string sql)
    {
        object engObj = Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120", true)!)!;
        dynamic eng = engObj;
        dynamic db = eng.OpenDatabase(dbPath, false, true);
        dynamic rs = db.OpenRecordset(sql, 4);
        dynamic flds = rs.Fields;
        dynamic f0 = flds[0];
        int val = Convert.ToInt32(f0.Value, CultureInfo.InvariantCulture);
        Marshal.FinalReleaseComObject(f0);
        Marshal.FinalReleaseComObject(flds);
        rs.Close();
        db.Close();
        Marshal.FinalReleaseComObject(rs);
        Marshal.FinalReleaseComObject(db);
        Marshal.FinalReleaseComObject(engObj);
        return val;
    }

    private static bool PumpWhile(Func<bool> keepGoing, TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (keepGoing() && Environment.TickCount64 < deadline)
        {
            Sync.PumpPendingMessages();
            _ = Native.MsgWaitForMultipleObjectsEx(0, null, 10, Native.QsAllInput, Native.MwmoAlertable | Native.MwmoInputAvailable);
        }
        Sync.PumpPendingMessages();
        return !keepGoing();
    }

    private static void PumpFor(TimeSpan duration)
    {
        long deadline = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            Sync.PumpPendingMessages();
            _ = Native.MsgWaitForMultipleObjectsEx(0, null, 10, Native.QsAllInput, Native.MwmoAlertable | Native.MwmoInputAvailable);
        }
        Sync.PumpPendingMessages();
    }

    // =========================================================================
    // Scenario 3: sxs-propagation-and-coexist (ACT-SCOPE, ACT-PROPAGATE, ACT-COEXIST)
    // =========================================================================

    private static void RunSxsPropagationAndCoexist(string attemptDir, Question question, List<NativeProbeStep> steps, List<string> notes)
    {
        string accdbInput = InputPath(attemptDir, question, "accdb");
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);
        string aceFile = Path.Combine(workDir, "coexist-ace.accdb");
        string calcDbFile = Path.Combine(workDir, "coexist-calcdb.accdb");
        File.Copy(accdbInput, aceFile, overwrite: true);
        File.Copy(accdbInput, calcDbFile, overwrite: true);

        string nativeDir = FindNativeArtifactsDirectory()
            ?? throw new InvalidOperationException("artifacts/native/CalcDb.dll not found relative to repository root.");
        string calcDbDll = Path.Combine(nativeDir, "CalcDb.dll");
        string compatManifest = Path.Combine(nativeDir, "CalcDb.Compat.manifest");
        string ownManifest = Path.Combine(nativeDir, "CalcDb.Own.manifest");

        // Load & bootstrap CalcDb.dll once (HOST-BOOT, zero HKCU mutation) so CalcDb.Compat.manifest can serve DAO.DBEngine.120
        nint hCalcDb = LoadLibraryW(calcDbDll);
        if (hCalcDb == 0)
        {
            throw new InvalidOperationException($"LoadLibraryW({calcDbDll}) failed: {Marshal.GetLastWin32Error()}");
        }
        nint bootPtr = GetProcAddress(hCalcDb, "CalcDbBootstrap");
        var offer = new BootstrapOffer { Size = (uint)sizeof(BootstrapOffer), Major = 1, Minor = 0, TargetAbi = 1, HostIncarnation = (ulong)Environment.ProcessId };
        var answer = new BootstrapAnswer { Size = (uint)sizeof(BootstrapAnswer) };
        int bootHr = ((delegate* unmanaged<BootstrapOffer*, BootstrapAnswer*, int>)bootPtr)(&offer, &answer);
        if (bootHr < 0)
        {
            throw new InvalidOperationException($"CalcDbBootstrap failed: 0x{unchecked((uint)bootHr):X8}");
        }

        static (string Clsid, string? Module, string? Version, string Hresult, bool SameAsCompatCtx) ProbeProgId(string progId, nint expectedCtx = 0)
        {
            bool sameCtx = false;
            if (GetCurrentActCtx(out nint curCtx))
            {
                sameCtx = expectedCtx != 0 && curCtx == expectedCtx;
                if (curCtx != 0) ReleaseActCtx(curCtx);
            }
            int hr1 = Native.CLSIDFromProgID(progId, out Guid clsid);
            if (hr1 < 0)
            {
                return ("(none)", null, null, Native.Hr(hr1), sameCtx);
            }
            int hr2 = Native.CoCreateInstance(clsid, 0, 1 /* CLSCTX_INPROC_SERVER */, IidIDispatch, out nint disp);
            if (hr2 < 0 || disp == 0)
            {
                return (clsid.ToString("B").ToUpperInvariant(), null, null, Native.Hr(hr2), sameCtx);
            }
            string? mod = VtableOwnerModule(disp, 6);
            string? ver = null;
            try
            {
                dynamic obj = Marshal.GetObjectForIUnknown(disp);
                ver = (string)obj.Version;
                Marshal.FinalReleaseComObject(obj);
            }
            catch { }
            Native.Release(disp);
            return (clsid.ToString("B").ToUpperInvariant(), mod, ver, Native.Hr(hr2), sameCtx);
        }

        // Warm the .NET ThreadPool BEFORE activating SxS so threadPoolTaskRun deterministically runs on a pre-existing pool thread.
        Task.Run(() => 0).GetAwaiter().GetResult();

        // 1. ACT-SCOPE: outside SxS -> ACEDAO.DLL; inside CalcDb.Compat.manifest -> CalcDb.dll; after Deactivate -> ACEDAO.DLL
        var beforeSxs = ProbeProgId("DAO.DBEngine.120");

        nint compatCtx = CreateActCtxFromFile(compatManifest);
        nint ownCtx = CreateActCtxFromFile(ownManifest);
        try
        {
            if (!ActivateActCtx(compatCtx, out nuint compatCookie))
            {
                throw new InvalidOperationException("ActivateActCtx(compat) failed: " + Marshal.GetLastWin32Error());
            }
            (string Clsid, string? Module, string? Version, string Hresult, bool SameAsCompatCtx) insideCompat;
            (string Clsid, string? Module, string? Version, string Hresult, bool SameAsCompatCtx) nestedOwnCalcDb;
            (string Clsid, string? Module, string? Version, string Hresult, bool SameAsCompatCtx) afterNestedOwnDeactivate;
            (string Clsid, string? Module, string? Version, string Hresult, bool SameAsCompatCtx) syncCallbackInsideCompat;
            (string Clsid, string? Module, string? Version, string Hresult, bool SameAsCompatCtx) newThreadInsideCompat;
            (string Clsid, string? Module, string? Version, string Hresult, bool SameAsCompatCtx) threadPoolInsideCompat;
            try
            {
                insideCompat = ProbeProgId("DAO.DBEngine.120", compatCtx);

                // 2a. Nested SxS activation context (CalcDb.Own.manifest inside CalcDb.Compat.manifest)
                if (!ActivateActCtx(ownCtx, out nuint ownCookie))
                {
                    throw new InvalidOperationException("ActivateActCtx(own) failed: " + Marshal.GetLastWin32Error());
                }
                try
                {
                    nestedOwnCalcDb = ProbeProgId("CalcDb.DBEngine", ownCtx);
                }
                finally
                {
                    DeactivateActCtx(0, ownCookie);
                }
                afterNestedOwnDeactivate = ProbeProgId("DAO.DBEngine.120", compatCtx);

                // 2b. Synchronous callback propagation
                Func<(string, string?, string?, string, bool)> cb = () => ProbeProgId("DAO.DBEngine.120", compatCtx);
                syncCallbackInsideCompat = cb();

                // 2c. New Thread inheritance (CreateThread inherits active Win32 SxS context!)
                (string, string?, string?, string, bool) newThreadRes = default;
                var childSta = new Thread(() =>
                {
                    int hrC = Native.CoInitializeEx(0, Native.CoInitApartmentThreaded);
                    try { newThreadRes = ProbeProgId("DAO.DBEngine.120", compatCtx); }
                    finally { if (hrC >= 0) Native.CoUninitialize(); }
                });
                childSta.SetApartmentState(ApartmentState.STA);
                childSta.Start();
                PumpWhile(() => childSta.IsAlive, TimeSpan.FromSeconds(15));
                childSta.Join();
                newThreadInsideCompat = newThreadRes;

                // 2d. Existing ThreadPool worker (Task.Run) non-inheritance! Pump main STA while MTA Task.Run executes COM activation!
                Task<(string, string?, string?, string, bool)> tpTask = Task.Run(() => ProbeProgId("DAO.DBEngine.120", compatCtx));
                PumpWhile(() => !tpTask.IsCompleted, TimeSpan.FromSeconds(15));
                threadPoolInsideCompat = tpTask.GetAwaiter().GetResult();
            }
            finally
            {
                DeactivateActCtx(0, compatCookie);
            }

            var afterDeactivate = ProbeProgId("DAO.DBEngine.120", compatCtx);

            steps.Add(new NativeProbeStep
            {
                Name = "ActScope.And.ActPropagate.Win32SxS",
                Status = "OK",
                Detail = $"before={beforeSxs.Module}, insideCompat={insideCompat.Module}, afterDeactivate={afterDeactivate.Module}, newThreadCtx={newThreadInsideCompat.SameAsCompatCtx}({newThreadInsideCompat.Module}), threadPoolCtx={threadPoolInsideCompat.SameAsCompatCtx}({threadPoolInsideCompat.Clsid})",
                Data = JsonObj(new
                {
                    bootstrapBindingIdentity = answer.BindingIdentity,
                    registryClsid = ClsidAceDaoDbEngine.ToString("B").ToUpperInvariant(),
                    outsideBefore = new { beforeSxs.Clsid, beforeSxs.Module, beforeSxs.Version, beforeSxs.Hresult, beforeSxs.SameAsCompatCtx },
                    insideCompat = new { insideCompat.Clsid, insideCompat.Module, insideCompat.Version, insideCompat.Hresult, insideCompat.SameAsCompatCtx },
                    nestedOwn = new { nestedOwnCalcDb.Clsid, nestedOwnCalcDb.Module, nestedOwnCalcDb.Version, nestedOwnCalcDb.Hresult, nestedOwnCalcDb.SameAsCompatCtx },
                    afterNestedOwnDeactivate = new { afterNestedOwnDeactivate.Clsid, afterNestedOwnDeactivate.Module, afterNestedOwnDeactivate.Version, afterNestedOwnDeactivate.Hresult, afterNestedOwnDeactivate.SameAsCompatCtx },
                    syncCallback = new { syncCallbackInsideCompat.Clsid, syncCallbackInsideCompat.Module, syncCallbackInsideCompat.Version, syncCallbackInsideCompat.Hresult, syncCallbackInsideCompat.SameAsCompatCtx },
                    newThread = new { newThreadInsideCompat.Clsid, newThreadInsideCompat.Module, newThreadInsideCompat.Version, newThreadInsideCompat.Hresult, newThreadInsideCompat.SameAsCompatCtx },
                    threadPoolTaskRun = new { threadPoolInsideCompat.Clsid, threadPoolInsideCompat.Module, threadPoolInsideCompat.Version, threadPoolInsideCompat.Hresult, threadPoolInsideCompat.SameAsCompatCtx },
                    outsideAfterDeactivate = new { afterDeactivate.Clsid, afterDeactivate.Module, afterDeactivate.Version, afterDeactivate.Hresult, afterDeactivate.SameAsCompatCtx },
                }),
            });

            // 3. ACT-COEXIST: simultaneous live ACE DAO.DBEngine.120 AND CalcDb CalcDb.DBEngine in same process!
            int hrAce = Native.CoCreateInstance(ClsidAceDaoDbEngine, 0, 1, IidIDispatch, out nint aceDisp);
            if (hrAce < 0) throw new InvalidOperationException($"CoCreateInstance(ACE) failed: 0x{hrAce:X8}");
            string? aceMod = VtableOwnerModule(aceDisp, 6);

            if (!ActivateActCtx(ownCtx, out nuint coexistOwnCookie))
            {
                Native.Release(aceDisp);
                throw new InvalidOperationException("ActivateActCtx(own) for coexist failed.");
            }
            nint calcDisp = 0;
            try
            {
                int hrOwnClsid = Native.CLSIDFromProgID("CalcDb.DBEngine", out Guid calcClsid);
                if (hrOwnClsid < 0) throw new InvalidOperationException($"CLSIDFromProgID(CalcDb.DBEngine) failed: 0x{hrOwnClsid:X8}");
                int hrCalc = Native.CoCreateInstance(calcClsid, 0, 1, IidIDispatch, out calcDisp);
                if (hrCalc < 0) throw new InvalidOperationException($"CoCreateInstance(CalcDb.DBEngine) failed: 0x{hrCalc:X8}");
            }
            finally
            {
                DeactivateActCtx(0, coexistOwnCookie);
            }
            string? calcMod = VtableOwnerModule(calcDisp, 6);

            dynamic aceEng = Marshal.GetObjectForIUnknown(aceDisp);
            dynamic calcEng = Marshal.GetObjectForIUnknown(calcDisp);

            // Both open separate attempt-local files simultaneously, read, insert distinct rows, verify isolation!
            dynamic aceDb = aceEng.OpenDatabase(aceFile, false, false);
            dynamic calcDb = calcEng.OpenDatabase(calcDbFile, false, false);

            int aceCntBefore = ReadScalarInt(aceDb, "SELECT COUNT(*) FROM Seq");
            int calcCntBefore = ReadScalarInt(calcDb, "SELECT COUNT(*) FROM Seq");

            aceDb.Execute("INSERT INTO Seq (ID) VALUES (777)", 128);
            calcDb.Execute("INSERT INTO Seq (ID) VALUES (888)", 128);

            int aceHas777 = ReadScalarInt(aceDb, "SELECT COUNT(*) FROM Seq WHERE ID = 777");
            int aceHas888 = ReadScalarInt(aceDb, "SELECT COUNT(*) FROM Seq WHERE ID = 888");
            int calcHas777 = ReadScalarInt(calcDb, "SELECT COUNT(*) FROM Seq WHERE ID = 777");
            int calcHas888 = ReadScalarInt(calcDb, "SELECT COUNT(*) FROM Seq WHERE ID = 888");

            aceDb.Close();
            calcDb.Close();
            Marshal.FinalReleaseComObject(aceDb);
            Marshal.FinalReleaseComObject(calcDb);
            Marshal.FinalReleaseComObject(aceEng);
            Marshal.FinalReleaseComObject(calcEng);
            Native.Release(aceDisp);
            Native.Release(calcDisp);

            // Independent ACE reopen of BOTH files to verify ACE can cleanly read CalcDb's written file too!
            int aceReopenAceFile777 = QueryCountScalar(aceFile, "SELECT COUNT(*) FROM Seq WHERE ID = 777");
            int aceReopenCalcFile888 = QueryCountScalar(calcDbFile, "SELECT COUNT(*) FROM Seq WHERE ID = 888");

            steps.Add(new NativeProbeStep
            {
                Name = "ActCoexist.SimultaneousAceAndCalcDb",
                Status = "OK",
                Detail = $"aceMod={aceMod}, calcMod={calcMod}, ace777={aceHas777}, calc888={calcHas888}, aceReopenCalc888={aceReopenCalcFile888}",
                Data = JsonObj(new
                {
                    aceModule = aceMod,
                    calcDbModule = calcMod,
                    aceCountBefore = aceCntBefore,
                    calcDbCountBefore = calcCntBefore,
                    aceHas777,
                    aceHas888,
                    calcDbHas777 = calcHas777,
                    calcDbHas888 = calcHas888,
                    independentAceReopenAceFile777 = aceReopenAceFile777,
                    independentAceReopenCalcDbFile888 = aceReopenCalcFile888,
                }),
            });
        }
        finally
        {
            ReleaseActCtx(ownCtx);
            ReleaseActCtx(compatCtx);
        }

        steps.Add(new NativeProbeStep
        {
            Name = "ActCoexist.LoadedModules",
            Status = "OK",
            Detail = "Simultaneously loaded ACEDAO.DLL + ACECORE.DLL + CalcDb.dll + coreclr.dll",
            Data = JsonObj(CaptureRelevantModules()),
        });

        try { File.Delete(aceFile); } catch { }
        try { File.Delete(calcDbFile); } catch { }
    }

    private static int ReadScalarInt(dynamic db, string sql)
    {
        dynamic rs = db.OpenRecordset(sql, 4);
        int v = Convert.ToInt32(rs.Fields[0].Value, CultureInfo.InvariantCulture);
        rs.Close();
        Marshal.FinalReleaseComObject(rs);
        return v;
    }

    // =========================================================================
    // Scenario 4: pia-requery-fault-isolated (qualified.md:230-237, task 9fkt)
    // =========================================================================

    private static void RunPiaRequeryFaultIsolated(string attemptDir, Question question, List<NativeProbeStep> steps, List<string> notes)
    {
        string dbInput = InputPath(attemptDir, question, "main");
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        string? piaPath = FindDaoPiaNet452Path();
        if (piaPath is null)
        {
            throw new InvalidOperationException("ExcelDna.Interop.Dao 16.0.0 net452 PIA not found in NuGet cache.");
        }

        string csPath = Path.Combine(workDir, "net48-requery-fault.cs");
        string exePath = Path.Combine(workDir, "net48-requery-fault.exe");
        File.WriteAllText(csPath, BuildNet48PiaRequeryFaultSource(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var cscPsi = new ProcessStartInfo(Net48CscPath)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        cscPsi.ArgumentList.Add("/nologo");
        cscPsi.ArgumentList.Add("/platform:x64");
        cscPsi.ArgumentList.Add("/optimize+");
        cscPsi.ArgumentList.Add("/r:Microsoft.CSharp.dll");
        cscPsi.ArgumentList.Add("/link:" + piaPath);
        cscPsi.ArgumentList.Add("/out:" + exePath);
        cscPsi.ArgumentList.Add(csPath);

        string cscOut, cscErr;
        int cscExit;
        using (Process p = Process.Start(cscPsi) ?? throw new InvalidOperationException("Failed to start csc.exe for PIA requery probe."))
        {
            Task<string> errTask = p.StandardError.ReadToEndAsync();
            cscOut = p.StandardOutput.ReadToEnd();
            p.WaitForExit(30_000);
            cscErr = errTask.GetAwaiter().GetResult();
            cscExit = p.ExitCode;
        }
        if (cscExit != 0)
        {
            throw new InvalidOperationException($"net48 PIA requery csc.exe failed ({cscExit}): {cscOut}\n{cscErr}");
        }

        string[] modes =
        [
            "pia-requery-no-arg",
            "pia-requery-same-qd",
            "pia-requery-other-qd",
            "pia-param-change-requery-same-qd",
            "dynamic-idispatch-requery-same-qd",
        ];

        foreach (string mode in modes)
        {
            string copyPath = Path.Combine(workDir, $"req-{mode}.accdb");
            File.Copy(dbInput, copyPath, overwrite: true);

            var runPsi = new ProcessStartInfo(exePath)
            {
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            runPsi.ArgumentList.Add(mode);
            runPsi.ArgumentList.Add(copyPath);

            string stdout, stderr;
            int exitCode;
            using (Process p = Process.Start(runPsi) ?? throw new InvalidOperationException($"Failed to start child for {mode}."))
            {
                Task<string> errTask = p.StandardError.ReadToEndAsync();
                stdout = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(30_000))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    throw new TimeoutException($"Isolated requery child '{mode}' timed out.");
                }
                stderr = errTask.GetAwaiter().GetResult();
                exitCode = p.ExitCode;
            }

            string hexExit = $"0x{unchecked((uint)exitCode):X8}";
            var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            steps.Add(new NativeProbeStep
            {
                Name = "PiaRequeryIsolated." + mode,
                Status = exitCode == 0 ? "OK" : "CHILD_FAULT_OR_NONZERO_EXIT",
                ReturnCode = exitCode,
                Hresult = hexExit,
                Detail = $"exitCode={exitCode} ({hexExit}), lines={lines.Length}",
                Data = JsonObj(new
                {
                    mode,
                    exitCode,
                    exitCodeHex = hexExit,
                    stdoutLines = lines,
                    stderr = string.IsNullOrWhiteSpace(stderr) ? null : stderr.Trim(),
                }),
            });

            try { File.Delete(copyPath); } catch { }
            try { File.Delete(Path.ChangeExtension(copyPath, ".laccdb")); } catch { }
        }

        try { File.Delete(csPath); } catch { }
        try { File.Delete(exePath); } catch { }
    }

    // =========================================================================
    // Embedded .NET Framework 4.8 C# 5 client sources
    // =========================================================================

    private static string BuildNet48ComClientSource(bool hasPia) => @"
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
" + (hasPia ? "using DaoPia = Microsoft.Office.Interop.Access.Dao;\n" : "") + @"

[ComImport]
[Guid(""00000021-0000-0010-8000-00AA006D2EA4"")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
interface INoPiaDaoDbEngine48
{
    [DispId(1610809344)]
    string Version { [return: MarshalAs(UnmanagedType.BStr)] get; }

    [DispId(1610809358)]
    [return: MarshalAs(UnmanagedType.IDispatch)]
    object OpenDatabase(
        [MarshalAs(UnmanagedType.BStr)] string name,
        [Optional] object options,
        [Optional] object readOnly,
        [Optional] object connect);
}

[ComImport]
[Guid(""00000071-0000-0010-8000-00AA006D2EA4"")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
interface INoPiaDaoDatabase48
{
    [DispId(1610809358)]
    void Close();

    [DispId(1610809383)]
    [return: MarshalAs(UnmanagedType.IDispatch)]
    object OpenRecordset(
        [MarshalAs(UnmanagedType.BStr)] string name,
        [Optional] object type,
        [Optional] object options,
        [Optional] object lockEdit);
}

class Program
{
    static readonly List<string> Steps = new List<string>();
    static void AddStep(string name, string status, string detail, string dataJson)
    {
        Steps.Add(""{\""name\"":"" + Jw.S(name) + "",\""status\"":"" + Jw.S(status) + "",\""detail\"":"" + Jw.S(detail) + "",\""data\"":"" + dataJson + ""}"");
    }

    static string DescribeEx(Exception ex, dynamic daoEng, dynamic adoConn, string attemptDir)
    {
        var sb = new StringBuilder();
        sb.Append(""{\""threw\"":true"");
        sb.Append("",\""exceptionType\"":"").Append(Jw.S(ex.GetType().FullName));
        sb.Append("",\""hresult\"":"").Append(Jw.S(""0x"" + unchecked((uint)ex.HResult).ToString(""X8"")));
        COMException cex = ex as COMException;
        sb.Append("",\""errorCode\"":"").Append(cex != null ? cex.ErrorCode.ToString(CultureInfo.InvariantCulture) : ""null"");
        sb.Append("",\""source\"":"").Append(Jw.S(ex.Source));
        sb.Append("",\""message\"":"").Append(Jw.S(Jw.San(ex.Message, attemptDir)));
        Exception inner = ex.InnerException;
        sb.Append("",\""innerType\"":"").Append(Jw.S(inner != null ? inner.GetType().FullName : null));
        sb.Append("",\""innerHresult\"":"").Append(Jw.S(inner != null ? (""0x"" + unchecked((uint)inner.HResult).ToString(""X8"")) : null));
        COMException icex = inner as COMException;
        sb.Append("",\""innerErrorCode\"":"").Append(icex != null ? icex.ErrorCode.ToString(CultureInfo.InvariantCulture) : ""null"");
        sb.Append("",\""innerSource\"":"").Append(Jw.S(inner != null ? inner.Source : null));
        sb.Append("",\""innerMessage\"":"").Append(Jw.S(inner != null ? Jw.San(inner.Message, attemptDir) : null));
        if (daoEng != null)
        {
            sb.Append("",\""daoErrors\"":["");
            try
            {
                dynamic errs = daoEng.Errors;
                int n = (int)errs.Count;
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) sb.Append(',');
                    dynamic e = errs[i];
                    sb.Append(""{\""number\"":"").Append((int)e.Number)
                      .Append("",\""source\"":"").Append(Jw.S((string)e.Source))
                      .Append("",\""description\"":"").Append(Jw.S(Jw.San((string)e.Description, attemptDir))).Append('}');
                    Marshal.FinalReleaseComObject(e);
                }
                Marshal.FinalReleaseComObject(errs);
            }
            catch { }
            sb.Append(']');
        }
        if (adoConn != null)
        {
            sb.Append("",\""adoErrors\"":["");
            try
            {
                dynamic errs = adoConn.Errors;
                int n = (int)errs.Count;
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) sb.Append(',');
                    dynamic e = errs[i];
                    sb.Append(""{\""number\"":"").Append((int)e.Number)
                      .Append("",\""nativeError\"":"").Append((int)e.NativeError)
                      .Append("",\""sqlState\"":"").Append(Jw.S((string)e.SQLState))
                      .Append("",\""source\"":"").Append(Jw.S((string)e.Source))
                      .Append("",\""description\"":"").Append(Jw.S(Jw.San((string)e.Description, attemptDir))).Append('}');
                    Marshal.FinalReleaseComObject(e);
                }
                Marshal.FinalReleaseComObject(errs);
            }
            catch { }
            sb.Append(']');
        }
        sb.Append('}');
        return sb.ToString();
    }

    [STAThread]
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string attemptDir = args[0];
        string dbPath = args[1];

        Type engType = Type.GetTypeFromProgID(""DAO.DBEngine.120"", true);
        object engObj = Activator.CreateInstance(engType);
        dynamic eng = engObj;
        string daoVer = (string)eng.Version;

        // 1. Optional args (Type.Missing)
        object dbOptObj = engType.InvokeMember(""OpenDatabase"", BindingFlags.InvokeMethod, null, engObj, new object[] { dbPath, Type.Missing, Type.Missing, Type.Missing });
        dynamic dbOpt = dbOptObj;
        string dbOptName = Jw.San((string)dbOpt.Name, attemptDir);
        bool dbOptUpd = (bool)dbOpt.Updatable;
        dbOpt.Close();
        Marshal.FinalReleaseComObject(dbOptObj);

        // 2. Dynamic IDispatch: _NewEnum, default properties, ByRef, 2D GetRows
        dynamic db = eng.OpenDatabase(dbPath, false, false);
        var tbls = new List<string>();
        foreach (dynamic td in (IEnumerable)db.TableDefs)
        {
            string nm = (string)td.Name;
            if (!nm.StartsWith(""MSys"", StringComparison.OrdinalIgnoreCase)) tbls.Add(Jw.S(nm));
            Marshal.FinalReleaseComObject(td);
        }
        dynamic rs = db.OpenRecordset(""SELECT ID, Code, L, D, C, Dt, Txt, B, Y FROM Items ORDER BY ID"", 2);
        var flds = new List<string>();
        foreach (dynamic f in (IEnumerable)rs.Fields)
        {
            flds.Add(Jw.S((string)f.Name));
            Marshal.FinalReleaseComObject(f);
        }
        string txtByName = Convert.ToString(rs.Fields[""Txt""].Value, CultureInfo.InvariantCulture);
        int idByIdx = Convert.ToInt32(rs.Fields[0].Value, CultureInfo.InvariantCulture);

        ParameterModifier pm = new ParameterModifier(1);
        pm[0] = true;
        object[] moveArgs = new object[] { 1 };
        ((object)rs).GetType().InvokeMember(""Move"", BindingFlags.InvokeMethod, null, rs, moveArgs, new ParameterModifier[] { pm }, null, null);
        int afterMoveId = Convert.ToInt32(rs.Fields[""ID""].Value, CultureInfo.InvariantCulture);
        object[] findArgs = new object[] { ""ID = 1"" };
        ((object)rs).GetType().InvokeMember(""FindFirst"", BindingFlags.InvokeMethod, null, rs, findArgs, new ParameterModifier[] { pm }, null, null);
        int afterFindId = Convert.ToInt32(rs.Fields[""ID""].Value, CultureInfo.InvariantCulture);

        rs.MoveFirst();
        object[,] arr = (object[,])rs.GetRows(2);
        rs.Close();
        Marshal.FinalReleaseComObject(rs);

        AddStep(""Net48.DAO.DynamicFeatures"", ""OK"", ""runtime="" + Environment.Version + "", daoVer="" + daoVer,
            ""{\""runtime\"":"" + Jw.S(Environment.Version.ToString())
            + "",\""is64Bit\"":"" + (Environment.Is64BitProcess ? ""true"" : ""false"")
            + "",\""daoVersion\"":"" + Jw.S(daoVer)
            + "",\""optionalOpen\"":{\""name\"":"" + Jw.S(dbOptName) + "",\""updatable\"":"" + (dbOptUpd ? ""true"" : ""false"") + ""}""
            + "",\""enumeratedUserTables\"":["" + string.Join("","", tbls.ToArray()) + ""]""
            + "",\""enumeratedFieldNames\"":["" + string.Join("","", flds.ToArray()) + ""]""
            + "",\""defaultProperties\"":{\""byNameTxt\"":"" + Jw.S(txtByName) + "",\""byIdx0\"":"" + idByIdx + ""}""
            + "",\""byRef\"":{\""idAfterMove1\"":"" + afterMoveId + "",\""idAfterFindFirst\"":"" + afterFindId + ""}""
            + "",\""getRows\"":{\""rank\"":"" + arr.Rank + "",\""dim0Cols\"":"" + arr.GetLength(0) + "",\""dim1Rows\"":"" + arr.GetLength(1)
            + "",\""r0Id\"":"" + Convert.ToInt32(arr[0, 0], CultureInfo.InvariantCulture)
            + "",\""r0CurrencyType\"":"" + Jw.S(arr[4, 0].GetType().FullName)
            + "",\""r0DateType\"":"" + Jw.S(arr[5, 0].GetType().FullName) + ""}}"");

        // 3. NoPIA [ComImport] InterfaceIsIDispatch
        INoPiaDaoDbEngine48 npEng = (INoPiaDaoDbEngine48)engObj;
        string npVer = npEng.Version;
        INoPiaDaoDatabase48 npDb = (INoPiaDaoDatabase48)npEng.OpenDatabase(dbPath, false, true, Type.Missing);
        string npErrJson = ""{\""threw\"":false}"";
        try { npDb.OpenRecordset(""SELECT * FROM NoSuchTable_ActProbe"", 4, Type.Missing, Type.Missing); }
        catch (Exception ex) { npErrJson = DescribeEx(ex, eng, null, attemptDir); }
        npDb.Close();
        Marshal.FinalReleaseComObject(npDb);
        AddStep(""Net48.DAO.NoPiaComImport"", ""OK"", ""version="" + npVer,
            ""{\""version\"":"" + Jw.S(npVer) + "",\""badSqlProjection\"":"" + npErrJson + ""}"");

#if HAS_DAO_PIA
        // 4. Genuine embedded DAO PIA (ExcelDna.Interop.Dao 16.0.0, EmbedInteropTypes /link:)
        {
            DaoPia.DBEngine piaEng = (DaoPia.DBEngine)engObj;
            string piaVer = piaEng.Version;
            DaoPia.Database piaDb = piaEng.OpenDatabase(dbPath, false, true, Type.Missing);
            DaoPia.Recordset piaRs = piaDb.OpenRecordset(""SELECT ID, Code, Txt FROM Items ORDER BY ID"", DaoPia.RecordsetTypeEnum.dbOpenSnapshot, Type.Missing, Type.Missing);
            int piaId = Convert.ToInt32(piaRs.Fields[""ID""].Value, CultureInfo.InvariantCulture);
            string piaCode = Convert.ToString(piaRs.Fields[""Code""].Value, CultureInfo.InvariantCulture);
            object[,] piaArr = (object[,])piaRs.GetRows(2);
            piaRs.Close();
            Marshal.FinalReleaseComObject(piaRs);

            string piaErrBadSql = ""{\""threw\"":false}"";
            try { piaDb.OpenRecordset(""SELECT * FROM NoSuchTable_ActProbe"", DaoPia.RecordsetTypeEnum.dbOpenSnapshot, Type.Missing, Type.Missing); }
            catch (Exception ex) { piaErrBadSql = DescribeEx(ex, eng, null, attemptDir); }

            string piaErrDupKey = ""{\""threw\"":false}"";
            try
            {
                DaoPia.Database piaDbRw = piaEng.OpenDatabase(dbPath, false, false, Type.Missing);
                try { piaDbRw.Execute(""INSERT INTO Seq (ID) VALUES (1)"", DaoPia.RecordsetOptionEnum.dbFailOnError); }
                finally { piaDbRw.Close(); Marshal.FinalReleaseComObject(piaDbRw); }
            }
            catch (Exception ex) { piaErrDupKey = DescribeEx(ex, eng, null, attemptDir); }

            piaDb.Close();
            Marshal.FinalReleaseComObject(piaDb);
            AddStep(""Net48.DAO.EmbeddedPiaEarlyBound"", ""OK"", ""piaVer="" + piaVer + "", piaId="" + piaId,
                ""{\""version\"":"" + Jw.S(piaVer) + "",\""firstId\"":"" + piaId + "",\""firstCode\"":"" + Jw.S(piaCode)
                + "",\""getRowsDim0\"":"" + piaArr.GetLength(0) + "",\""getRowsDim1\"":"" + piaArr.GetLength(1)
                + "",\""badSqlProjection\"":"" + piaErrBadSql + "",\""dupKeyProjection\"":"" + piaErrDupKey + ""}"");
        }
#endif

        // 5. DAO 4 identical error projections (dynamic vs Type.InvokeMember)
        var errItems = new List<string>();
        string missingPath = Path.Combine(attemptDir, ""work"", ""no-such-file-3024.accdb"");
        var cases = new[]
        {
            new { Name = ""missing-file-3024"", Dyn = (Action)(() => { dynamic _ = eng.OpenDatabase(missingPath); }), Inv = (Action)(() => { engType.InvokeMember(""OpenDatabase"", BindingFlags.InvokeMethod, null, engObj, new object[] { missingPath }); }) },
            new { Name = ""bad-sql-3078"", Dyn = (Action)(() => { dynamic _ = db.OpenRecordset(""SELECT * FROM NoSuchTable_ActProbe"", 4); }), Inv = (Action)(() => { ((object)db).GetType().InvokeMember(""OpenRecordset"", BindingFlags.InvokeMethod, null, db, new object[] { ""SELECT * FROM NoSuchTable_ActProbe"", 4 }); }) },
            new { Name = ""duplicate-key-3022"", Dyn = (Action)(() => { db.Execute(""INSERT INTO Seq (ID) VALUES (1)"", 128); }), Inv = (Action)(() => { ((object)db).GetType().InvokeMember(""Execute"", BindingFlags.InvokeMethod, null, db, new object[] { ""INSERT INTO Seq (ID) VALUES (1)"", 128 }); }) },
            new { Name = ""type-mismatch-3464"", Dyn = (Action)(() => { dynamic _ = db.OpenRecordset(""SELECT * FROM Items WHERE ID = 'not_a_number'"", 4); }), Inv = (Action)(() => { ((object)db).GetType().InvokeMember(""OpenRecordset"", BindingFlags.InvokeMethod, null, db, new object[] { ""SELECT * FROM Items WHERE ID = 'not_a_number'"", 4 }); }) },
        };
        foreach (var c in cases)
        {
            string dp = ""{\""threw\"":false}"";
            try { c.Dyn(); } catch (Exception ex) { dp = DescribeEx(ex, eng, null, attemptDir); }
            string ip = ""{\""threw\"":false}"";
            try { c.Inv(); } catch (Exception ex) { ip = DescribeEx(ex, eng, null, attemptDir); }
            errItems.Add(""{\""failure\"":"" + Jw.S(c.Name) + "",\""dynamicProjection\"":"" + dp + "",\""invokeMemberProjection\"":"" + ip + ""}"");
        }
        AddStep(""Net48.DAO.ErrorProjections"", ""OK"", ""4 failures x (dynamic + InvokeMember)"", ""["" + string.Join("","", errItems.ToArray()) + ""]"");

        db.Close();
        Marshal.FinalReleaseComObject(db);
        Marshal.FinalReleaseComObject(engObj);

        // 6. Dynamic ADODB.Connection & Command in .NET 4.8
        Type connType = Type.GetTypeFromProgID(""ADODB.Connection"", true);
        object connObj = Activator.CreateInstance(connType);
        dynamic conn = connObj;
        string adoVer = (string)conn.Version;
        conn.Open(""Provider=Microsoft.ACE.OLEDB.12.0;Data Source="" + dbPath + "";"");

        Type cmdType = Type.GetTypeFromProgID(""ADODB.Command"", true);
        object cmdObj = Activator.CreateInstance(cmdType);
        dynamic cmd = cmdObj;
        cmd.ActiveConnection = conn;
        cmd.CommandText = ""SELECT ID, Code, Txt FROM Items ORDER BY ID"";
        object[] execArgs = new object[] { -99 };
        dynamic adoRs = cmdType.InvokeMember(""Execute"", BindingFlags.InvokeMethod, null, cmdObj, execArgs, new ParameterModifier[] { pm }, null, null);
        var adoFlds = new List<string>();
        foreach (dynamic af in (IEnumerable)adoRs.Fields)
        {
            adoFlds.Add(Jw.S((string)af.Name));
            Marshal.FinalReleaseComObject(af);
        }
        string firstCode = Convert.ToString(adoRs.Fields[""Code""].Value, CultureInfo.InvariantCulture);
        object[,] adoArr = (object[,])adoRs.GetRows(-1);
        adoRs.Close();
        Marshal.FinalReleaseComObject(adoRs);
        Marshal.FinalReleaseComObject(cmdObj);

        var adoErrItems = new List<string>();
        var adoCases = new[]
        {
            new { Name = ""missing-file"", Act = (Action)(() => { dynamic c2 = Activator.CreateInstance(connType); try { c2.Open(""Provider=Microsoft.ACE.OLEDB.12.0;Data Source="" + missingPath + "";""); } finally { Marshal.FinalReleaseComObject(c2); } }) },
            new { Name = ""bad-sql"", Act = (Action)(() => { dynamic _ = conn.Execute(""SELECT * FROM NoSuchTable_ActProbe""); }) },
            new { Name = ""duplicate-key"", Act = (Action)(() => { dynamic _ = conn.Execute(""INSERT INTO Seq (ID) VALUES (1)""); }) },
            new { Name = ""type-mismatch"", Act = (Action)(() => { dynamic _ = conn.Execute(""SELECT * FROM Items WHERE ID = 'not_a_number'""); }) },
        };
        foreach (var c in adoCases)
        {
            string p = ""{\""threw\"":false}"";
            try { c.Act(); } catch (Exception ex) { p = DescribeEx(ex, null, conn, attemptDir); }
            adoErrItems.Add(""{\""failure\"":"" + Jw.S(c.Name) + "",\""dynamicProjection\"":"" + p + ""}"");
        }
        conn.Close();
        Marshal.FinalReleaseComObject(connObj);

        AddStep(""Net48.ADO.DynamicAndErrors"", ""OK"", ""adoVer="" + adoVer,
            ""{\""adoVersion\"":"" + Jw.S(adoVer)
            + "",\""recordsAffectedByRefOut\"":"" + Convert.ToInt32(execArgs[0], CultureInfo.InvariantCulture)
            + "",\""enumeratedFields\"":["" + string.Join("","", adoFlds.ToArray()) + ""]""
            + "",\""firstCode\"":"" + Jw.S(firstCode)
            + "",\""getRows\"":{\""rank\"":"" + adoArr.Rank + "",\""dim0Cols\"":"" + adoArr.GetLength(0) + "",\""dim1Rows\"":"" + adoArr.GetLength(1) + ""}""
            + "",\""errorProjections\"":["" + string.Join("","", adoErrItems.ToArray()) + ""]}"");

        AddStep(""Net48.LoadedModules"", ""OK"", ""net48 COM client modules"", Jw.RelevantModulesJson());
        Console.WriteLine(""{\""completed\"":true,\""steps\"":["" + string.Join("","", Steps.ToArray()) + ""]}"");
        Console.Out.Flush();
        return 0;
    }
}
" + SharedNet48JsonHelper;

    private static string BuildNet48PiaRequeryFaultSource() => @"
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using DaoPia = Microsoft.Office.Interop.Access.Dao;

class Program
{
    [DllImport(""kernel32.dll"")]
    static extern uint SetErrorMode(uint uMode);

    [HandleProcessCorruptedStateExceptions]
    [SecurityCritical]
    static void InvokeProtected(Action act)
    {
        try
        {
            act();
            Console.WriteLine(""POST_CALL status=RETURNED_OK"");
            Console.Out.Flush();
        }
        catch (Exception ex)
        {
            COMException cex = ex as COMException;
            Console.WriteLine(""POST_CALL status=EXCEPTION type="" + ex.GetType().FullName
                + "" hr=0x"" + unchecked((uint)ex.HResult).ToString(""X8"")
                + (cex != null ? ("" errorCode="" + cex.ErrorCode) : """")
                + "" msg="" + ex.Message.Replace('\r', ' ').Replace('\n', ' '));
            Console.Out.Flush();
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        // Suppress WER / GPF UI dialogs so no window ever appears on any desktop.
        SetErrorMode(0x0001u /* SEM_FAILCRITICALERRORS */ | 0x0002u /* SEM_NOGPFAULTERRORBOX */);
        Console.OutputEncoding = Encoding.UTF8;
        string mode = args[0];
        string dbPath = args[1];

        Type engType = Type.GetTypeFromProgID(""DAO.DBEngine.120"", true);
        object engObj = Activator.CreateInstance(engType);
        Console.WriteLine(""PRE_CALL runtime="" + Environment.Version + "" mode="" + mode + "" modules="" + Jw.RelevantModulesJson());
        Console.Out.Flush();

        if (mode == ""dynamic-idispatch-requery-same-qd"")
        {
            dynamic eng = engObj;
            dynamic db = eng.OpenDatabase(dbPath, false, true);
            dynamic qd = db.QueryDefs[""QParam""];
            qd.Parameters[""pId""].Value = 1;
            qd.Parameters[""pName""].Value = ""zzz"";
            dynamic rs = qd.OpenRecordset(2);
            int beforeId = Convert.ToInt32(rs.Fields[0].Value, CultureInfo.InvariantCulture);
            Console.WriteLine(""BEFORE_REQUERY id="" + beforeId);
            Console.Out.Flush();
            InvokeProtected(() => { rs.Requery(qd); });
            try { rs.Close(); db.Close(); } catch { }
            return 0;
        }

        DaoPia.DBEngine piaEng = (DaoPia.DBEngine)engObj;
        DaoPia.Database piaDb = piaEng.OpenDatabase(dbPath, false, true, Type.Missing);
        DaoPia.QueryDef piaQd = piaDb.QueryDefs[""QParam""];
        piaQd.Parameters[""pId""].Value = 1;
        piaQd.Parameters[""pName""].Value = ""zzz"";
        DaoPia.Recordset piaRs = piaQd.OpenRecordset(DaoPia.RecordsetTypeEnum.dbOpenDynaset, Type.Missing, Type.Missing);
        int bId = Convert.ToInt32(piaRs.Fields[0].Value, CultureInfo.InvariantCulture);
        Console.WriteLine(""BEFORE_REQUERY id="" + bId);
        Console.Out.Flush();

        if (mode == ""pia-requery-no-arg"")
        {
            InvokeProtected(() =>
            {
                piaRs.Requery(Type.Missing);
                int aId = Convert.ToInt32(piaRs.Fields[0].Value, CultureInfo.InvariantCulture);
                Console.WriteLine(""AFTER_REQUERY id="" + aId);
            });
        }
        else if (mode == ""pia-requery-same-qd"")
        {
            InvokeProtected(() => { piaRs.Requery(piaQd); });
        }
        else if (mode == ""pia-requery-other-qd"")
        {
            DaoPia.QueryDef piaQd2 = piaDb.QueryDefs[""QParam""];
            piaQd2.Parameters[""pId""].Value = 1;
            piaQd2.Parameters[""pName""].Value = ""zzz"";
            InvokeProtected(() => { piaRs.Requery(piaQd2); });
        }
        else if (mode == ""pia-param-change-requery-same-qd"")
        {
            piaQd.Parameters[""pId""].Value = 2;
            InvokeProtected(() => { piaRs.Requery(piaQd); });
        }

        try { piaRs.Close(); piaDb.Close(); } catch { }
        return 0;
    }
}
" + SharedNet48JsonHelper;

    private const string SharedNet48JsonHelper = @"
static class Jw
{
    public static string S(string s)
    {
        if (s == null) return ""null"";
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('""');
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '""') sb.Append(""\\\"""");
            else if (c == '\\') sb.Append(""\\\\"");
            else if (c == '\b') sb.Append(""\\b"");
            else if (c == '\f') sb.Append(""\\f"");
            else if (c == '\n') sb.Append(""\\n"");
            else if (c == '\r') sb.Append(""\\r"");
            else if (c == '\t') sb.Append(""\\t"");
            else if (c < 0x20) sb.AppendFormat(""\\u{0:x4}"", (int)c);
            else sb.Append(c);
        }
        sb.Append('""');
        return sb.ToString();
    }

    public static string San(string s, string attemptDir)
    {
        if (s == null) return null;
        if (!string.IsNullOrEmpty(attemptDir))
        {
            int idx = s.IndexOf(attemptDir, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) s = s.Substring(0, idx) + ""<attempt>"" + s.Substring(idx + attemptDir.Length);
        }
        return s;
    }

    [DllImport(""psapi.dll"", CharSet = CharSet.Unicode)]
    static extern uint GetMappedFileNameW(IntPtr hProcess, IntPtr lpv, StringBuilder lpFilename, uint nSize);

    [DllImport(""kernel32.dll"", CharSet = CharSet.Unicode)]
    static extern uint QueryDosDeviceW(string lpDeviceName, StringBuilder lpTargetPath, uint ucchMax);

    static string ResolveMappedPath(IntPtr baseAddr)
    {
        var dev = new StringBuilder(1024);
        if (GetMappedFileNameW(Process.GetCurrentProcess().Handle, baseAddr, dev, 1024) == 0) return null;
        string device = dev.ToString();
        var target = new StringBuilder(1024);
        foreach (string drive in Environment.GetLogicalDrives())
        {
            string letter = drive.TrimEnd('\\');
            target.Length = 0;
            if (QueryDosDeviceW(letter, target, 1024) > 0)
            {
                string prefix = target.ToString();
                if (device.StartsWith(prefix + ""\\"", StringComparison.OrdinalIgnoreCase))
                    return letter + device.Substring(prefix.Length);
            }
        }
        return null;
    }

    public static string RelevantModulesJson()
    {
        var sb = new StringBuilder();
        sb.Append('[');
        bool first = true;
        foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
        {
            string fn = Path.GetFileName(m.FileName);
            string mapped = ResolveMappedPath(m.BaseAddress);
            string diskPath = (mapped != null && File.Exists(mapped)) ? mapped : (File.Exists(m.FileName) ? m.FileName : null);
            bool rel = fn.StartsWith(""ACE"", StringComparison.OrdinalIgnoreCase)
                || fn.Contains(""DAO"") || fn.Contains(""dao"")
                || fn.StartsWith(""msado"", StringComparison.OrdinalIgnoreCase)
                || fn.Equals(""clr.dll"", StringComparison.OrdinalIgnoreCase)
                || fn.Equals(""CalcDb.dll"", StringComparison.OrdinalIgnoreCase)
                || m.FileName.IndexOf(""\\Microsoft Office\\"", StringComparison.OrdinalIgnoreCase) >= 0
                || (mapped != null && mapped.IndexOf(""\\Microsoft Office\\"", StringComparison.OrdinalIgnoreCase) >= 0);
            if (!rel) continue;
            string sha = null, ver = null;
            if (diskPath != null)
            {
                try { ver = FileVersionInfo.GetVersionInfo(diskPath).FileVersion; } catch { }
                try
                {
                    using (var fs = File.OpenRead(diskPath))
                    using (var alg = SHA256.Create())
                    {
                        byte[] hash = alg.ComputeHash(fs);
                        var hs = new StringBuilder(64);
                        for (int i = 0; i < hash.Length; i++) hs.AppendFormat(""{0:x2}"", hash[i]);
                        sha = hs.ToString();
                    }
                }
                catch { }
            }
            if (!first) sb.Append(',');
            first = false;
            sb.Append(""{\""name\"":"").Append(S(fn))
              .Append("",\""path\"":"").Append(S(m.FileName))
              .Append("",\""mappedPath\"":"").Append(S(diskPath))
              .Append("",\""fileVersion\"":"").Append(S(ver))
              .Append("",\""sha256\"":"").Append(S(sha))
              .Append('}');
        }
        sb.Append(']');
        return sb.ToString();
    }
}
";

    // =========================================================================
    // Win32 SxS & Loader P/Invokes
    // =========================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct BootstrapOffer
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
    private struct BootstrapAnswer
    {
        public uint Size;
        public ushort Major;
        public ushort Minor;
        public ulong BindingIdentity;
        public ulong GrantedCapabilities;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActCtxW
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

    private static nint CreateActCtxFromFile(string manifestPath)
    {
        fixed (char* src = manifestPath)
        {
            var ctx = new ActCtxW { Size = (uint)sizeof(ActCtxW), Source = src };
            nint h = CreateActCtxW(&ctx);
            if (h == -1)
            {
                throw new InvalidOperationException($"CreateActCtxW({manifestPath}) failed: {Marshal.GetLastWin32Error()}");
            }
            return h;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateActCtxW(ActCtxW* pActCtx);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ActivateActCtx(nint hActCtx, out nuint lpCookie);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeactivateActCtx(uint dwFlags, nuint ulCookie);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCurrentActCtx(out nint lphActCtx);

    [DllImport("kernel32.dll")]
    private static extern void ReleaseActCtx(nint hActCtx);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern nint GetProcAddress(nint hModule, [MarshalAs(UnmanagedType.LPStr)] string lpProcName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleExW(uint dwFlags, nint lpModuleName, out nint phModule);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(nint hModule, char* lpFilename, uint nSize);
}
