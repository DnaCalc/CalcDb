using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Genuine x64 .NET Framework 4.8 <c>System.Data.Odbc</c> (<c>ODBC-CLIENT</c>) and <c>System.Data.OleDb</c>
/// (<c>OLE-MANAGED</c>) oracle probes compiled with the Windows inbox <c>v4.0.30319\csc.exe</c> inside the
/// attempt's own working directory and executed under the runner's private desktop and kill-on-close job.
/// </summary>
internal static class Net48ClientProbes
{
    private const string CscPath = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe";

    public static NativeProbeEvent Run(int seq, string programPath, NativeApiProbe probe, string attemptDir, Question question)
    {
        string InputPath(string role)
        {
            FixtureInput fi = question.Inputs.First(i => i.Role == role);
            return Path.Combine(attemptDir, "inputs", fi.FileName);
        }

        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        string source = probe.Surface switch
        {
            "net48-odbc" => BuildNet48OdbcSource(),
            "net48-oledb" => BuildNet48OleDbSource(),
            _ => throw new InvalidOperationException($"Unsupported net48 surface '{probe.Surface}'."),
        };

        string csPath = Path.Combine(workDir, probe.Surface + "-client.cs");
        string exePath = Path.Combine(workDir, probe.Surface + "-client.exe");
        File.WriteAllText(csPath, source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Compile with .NET Framework 4.8 x64 csc.exe
        var cscPsi = new ProcessStartInfo(CscPath)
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
        cscPsi.ArgumentList.Add("/r:System.Data.dll");
        cscPsi.ArgumentList.Add("/r:System.Xml.dll");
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
            throw new InvalidOperationException($"net48 csc.exe failed (exit {cscExit}): {cscOut}\n{cscErr}");
        }

        // Run the compiled x64 .NET Framework 4.8 client exe inside the attempt's private desktop / job
        var runPsi = new ProcessStartInfo(exePath)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        runPsi.ArgumentList.Add(attemptDir);
        runPsi.ArgumentList.Add(InputPath("accdb"));
        if (question.Inputs.Any(i => i.Role == "mdb"))
        {
            runPsi.ArgumentList.Add(InputPath("mdb"));
        }

        string stdout, stderr;
        int exitCode;
        using (Process p = Process.Start(runPsi) ?? throw new InvalidOperationException("Failed to start net48 probe exe."))
        {
            Task<string> errTask = p.StandardError.ReadToEndAsync();
            stdout = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(60_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"net48 probe exe timed out after 60s. stderr={errTask.GetAwaiter().GetResult()}");
            }
            stderr = errTask.GetAwaiter().GetResult();
            exitCode = p.ExitCode;
        }
        if (exitCode != 0 && string.IsNullOrWhiteSpace(stdout))
        {
            throw new InvalidOperationException($"net48 probe exe failed (exit {exitCode}): {stderr}");
        }

        var steps = new List<NativeProbeStep>();
        var notes = new List<string>();
        bool completed = false;
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            completed = doc.RootElement.TryGetProperty("completed", out JsonElement compEl) && compEl.ValueKind == JsonValueKind.True;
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
            throw new InvalidOperationException($"net48 probe exe did not reach clean completion (exit {exitCode}): {stderr}");
        }
        if (exitCode != 0)
        {
            string hexExit = $"0x{unchecked((uint)exitCode):X8}";
            notes.Add($"net48 child completed all operations and closed all connections cleanly before CLR/ACE process-detach exited with {hexExit}.");
            steps.Add(new NativeProbeStep
            {
                Name = "Net48.ProcessTeardownExit",
                Status = "POST_COMPLETION_EXIT",
                ReturnCode = exitCode,
                Hresult = hexExit,
                Detail = "Observed after Main() completed all operations, closed all connections, and flushed output.",
            });
        }

        // Clean up temporary .cs and .exe from work/ so KeepFinalFiles does not bloat artifacts with compiler output
        try { File.Delete(csPath); } catch { }
        try { File.Delete(exePath); } catch { }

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

    private const string SharedJsonHelperCSharp5 = @"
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

    public static string V(object val, string attemptDir)
    {
        if (val == null || val == DBNull.Value) return ""null"";
        if (val is bool) return ((bool)val) ? ""true"" : ""false"";
        if (val is int || val is long || val is short || val is byte || val is uint || val is ulong)
            return Convert.ToString(val, CultureInfo.InvariantCulture);
        if (val is double || val is float || val is decimal)
            return Convert.ToString(val, CultureInfo.InvariantCulture);
        if (val is byte[])
        {
            byte[] b = (byte[])val;
            var hex = new StringBuilder(Math.Min(b.Length, 32) * 2 + 16);
            hex.Append(""hex("").Append(b.Length).Append(""): "");
            int take = Math.Min(b.Length, 24);
            for (int i = 0; i < take; i++) hex.AppendFormat(""{0:x2}"", b[i]);
            return S(hex.ToString());
        }
        if (val is DateTime) return S(((DateTime)val).ToString(""O"", CultureInfo.InvariantCulture));
        return S(San(Convert.ToString(val, CultureInfo.InvariantCulture), attemptDir));
    }

    public static string TableJson(DataTable dt, int maxRows, string attemptDir)
    {
        var sb = new StringBuilder();
        sb.Append(""{\""columns\"":["");
        for (int c = 0; c < dt.Columns.Count; c++)
        {
            if (c > 0) sb.Append(',');
            sb.Append(""{\""name\"":"").Append(S(dt.Columns[c].ColumnName))
              .Append("",\""clrType\"":"").Append(S(dt.Columns[c].DataType.FullName)).Append('}');
        }
        sb.Append(""],\""rowCount\"":"").Append(dt.Rows.Count).Append("",\""rows\"":["");
        int lim = Math.Min(dt.Rows.Count, maxRows);
        for (int r = 0; r < lim; r++)
        {
            if (r > 0) sb.Append(',');
            sb.Append('{');
            for (int c = 0; c < dt.Columns.Count; c++)
            {
                if (c > 0) sb.Append(',');
                sb.Append(S(dt.Columns[c].ColumnName)).Append(':').Append(V(dt.Rows[r][c], attemptDir));
            }
            sb.Append('}');
        }
        sb.Append(""]}"");
        return sb.ToString();
    }

    [System.Runtime.InteropServices.DllImport(""psapi.dll"", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern uint GetMappedFileNameW(IntPtr hProcess, IntPtr lpv, StringBuilder lpFilename, uint nSize);

    [System.Runtime.InteropServices.DllImport(""kernel32.dll"", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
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
                || fn.StartsWith(""odbc"", StringComparison.OrdinalIgnoreCase)
                || fn.StartsWith(""oledb"", StringComparison.OrdinalIgnoreCase)
                || fn.Equals(""System.Data.dll"", StringComparison.OrdinalIgnoreCase)
                || fn.StartsWith(""msado"", StringComparison.OrdinalIgnoreCase)
                || m.FileName.IndexOf(""\\Microsoft Office\\"", StringComparison.OrdinalIgnoreCase) >= 0
                || (mapped != null && mapped.IndexOf(""\\Microsoft Office\\"", StringComparison.OrdinalIgnoreCase) >= 0);
            if (!rel) continue;
            string sha = null;
            string ver = null;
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

    private static string BuildNet48OdbcSource() => @"
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Odbc;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

class Program
{
    static readonly List<string> Steps = new List<string>();
    static void AddStep(string name, string status, string detail, string dataJson)
    {
        Steps.Add(""{\""name\"":"" + Jw.S(name) + "",\""status\"":"" + Jw.S(status) + "",\""detail\"":"" + Jw.S(detail) + "",\""data\"":"" + dataJson + ""}"");
    }

    static int Main(string[] args)
    {
        string attemptDir = args[0];
        string accdb = args[1];
        string cs = ""Driver={Microsoft Access Driver (*.mdb, *.accdb)};Dbq="" + accdb + "";"";

        using (var conn = new OdbcConnection(cs))
        {
            conn.Open();
            AddStep(""OdbcConnection.Open"", ""OK"", ""version="" + conn.ServerVersion + "", driver="" + conn.Driver,
                ""{\""runtime\"":"" + Jw.S(Environment.Version.ToString()) + "",\""is64Bit\"":"" + (Environment.Is64BitProcess ? ""true"" : ""false"")
                + "",\""serverVersion\"":"" + Jw.S(conn.ServerVersion) + "",\""driver\"":"" + Jw.S(conn.Driver)
                + "",\""database\"":"" + Jw.S(Jw.San(conn.Database, attemptDir)) + "",\""state\"":"" + Jw.S(conn.State.ToString()) + ""}"");

            // 1. OdbcCommand + OdbcDataReader over Items (all 16 columns: CLR types, dataTypeNames, values)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = ""SELECT ID, Code, L, D, C, Dt, Txt, M, B, Bin, Y, Sh, Bt, Sg, G, N FROM Items ORDER BY ID"";
                using (var rdr = cmd.ExecuteReader())
                {
                    var colsSb = new StringBuilder();
                    colsSb.Append('[');
                    for (int i = 0; i < rdr.FieldCount; i++)
                    {
                        if (i > 0) colsSb.Append(',');
                        colsSb.Append(""{\""ordinal\"":"").Append(i)
                              .Append("",\""name\"":"").Append(Jw.S(rdr.GetName(i)))
                              .Append("",\""dataTypeName\"":"").Append(Jw.S(rdr.GetDataTypeName(i)))
                              .Append("",\""clrType\"":"").Append(Jw.S(rdr.GetFieldType(i).FullName)).Append('}');
                    }
                    colsSb.Append(']');

                    var rowsSb = new StringBuilder();
                    rowsSb.Append('[');
                    int rCount = 0;
                    while (rdr.Read())
                    {
                        if (rCount > 0) rowsSb.Append(',');
                        rowsSb.Append('{');
                        for (int i = 0; i < rdr.FieldCount; i++)
                        {
                            if (i > 0) rowsSb.Append(',');
                            object v = rdr.IsDBNull(i) ? null : rdr.GetValue(i);
                            string sv = (v is string && ((string)v).Length > 80) ? (((string)v).Substring(0, 80) + ""...len="" + ((string)v).Length) : null;
                            rowsSb.Append(Jw.S(rdr.GetName(i))).Append(':').Append(sv != null ? Jw.S(sv) : Jw.V(v, attemptDir));
                        }
                        rowsSb.Append('}');
                        rCount++;
                    }
                    rowsSb.Append(']');
                    AddStep(""OdbcDataReader.Items-all-16-columns"", ""OK"", ""rows="" + rCount,
                        ""{\""columns\"":"" + colsSb + "",\""rows\"":"" + rowsSb + ""}"");
                }
            }

            // 2. OdbcDataAdapter.Fill on Seq
            using (var da = new OdbcDataAdapter(""SELECT ID FROM Seq ORDER BY ID"", conn))
            {
                var dt = new DataTable();
                int filled = da.Fill(dt);
                AddStep(""OdbcDataAdapter.Fill-Seq"", ""OK"", ""filled="" + filled, Jw.TableJson(dt, 10, attemptDir));
            }

            // 3. GetSchema Tables, Columns(Items), Indexes(Items), Views, Procedures
            foreach (var spec in new[]
            {
                new { Name = ""Tables"", Rest = (string[])null },
                new { Name = ""Columns"", Rest = new string[] { null, null, ""Items"" } },
                new { Name = ""Indexes"", Rest = new string[] { null, null, ""Items"" } },
                new { Name = ""Views"", Rest = (string[])null },
                new { Name = ""Procedures"", Rest = (string[])null },
            })
            {
                try
                {
                    DataTable s = spec.Rest == null ? conn.GetSchema(spec.Name) : conn.GetSchema(spec.Name, spec.Rest);
                    AddStep(""OdbcConnection.GetSchema."" + spec.Name, ""OK"", ""rows="" + s.Rows.Count, Jw.TableJson(s, 30, attemptDir));
                }
                catch (Exception ex)
                {
                    AddStep(""OdbcConnection.GetSchema."" + spec.Name, ""EXCEPTION"", ex.GetType().Name, ""{\""message\"":"" + Jw.S(ex.Message) + ""}"");
                }
            }

            // 4. OdbcParameter (SELECT + INSERT) and OdbcTransaction (Rollback + Commit)
            {
                using (var sel = new OdbcCommand(""SELECT ID, Code, Txt FROM Items WHERE Code = ?"", conn))
                {
                    sel.Parameters.Add(new OdbcParameter(""@p1"", OdbcType.NVarChar, 10) { Value = ""a1"" });
                    using (var r = sel.ExecuteReader())
                    {
                        bool has = r.Read();
                        AddStep(""OdbcParameter.Select-by-Code"", ""OK"", ""hasRow="" + has,
                            has ? (""{\""id\"":"" + Jw.V(r[0], attemptDir) + "",\""code\"":"" + Jw.V(r[1], attemptDir) + "",\""txt\"":"" + Jw.V(r[2], attemptDir) + ""}"") : ""{}"");
                    }
                }

                // Rollback then Commit
                int afterRb, afterCm;
                using (var tx = conn.BeginTransaction())
                {
                    using (var ins = new OdbcCommand(""INSERT INTO Seq (ID) VALUES (?)"", conn, tx))
                    {
                        ins.Parameters.Add(new OdbcParameter(""@id"", OdbcType.Int) { Value = 951 });
                        ins.ExecuteNonQuery();
                    }
                    tx.Rollback();
                }
                using (var chk = new OdbcCommand(""SELECT COUNT(*) FROM Seq WHERE ID = 951"", conn))
                    afterRb = Convert.ToInt32(chk.ExecuteScalar());

                using (var tx = conn.BeginTransaction())
                {
                    using (var ins = new OdbcCommand(""INSERT INTO Seq (ID) VALUES (?)"", conn, tx))
                    {
                        ins.Parameters.Add(new OdbcParameter(""@id"", OdbcType.Int) { Value = 952 });
                        ins.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                using (var chk = new OdbcCommand(""SELECT COUNT(*) FROM Seq WHERE ID = 952"", conn))
                    afterCm = Convert.ToInt32(chk.ExecuteScalar());

                AddStep(""OdbcTransaction.Rollback-and-Commit"", ""OK"", ""afterRb="" + afterRb + "", afterCm="" + afterCm,
                    ""{\""countAfterRollback951\"":"" + afterRb + "",\""countAfterCommit952\"":"" + afterCm + ""}"");
            }

            // 5. OdbcException (invalid SQL + duplicate key)
            foreach (var errSql in new[]
            {
                new { Name = ""invalid-table"", Sql = ""SELECT * FROM NoSuchNet48Table"" },
                new { Name = ""duplicate-key"", Sql = ""INSERT INTO Seq (ID) VALUES (1)"" },
            })
            {
                try
                {
                    using (var cmd = new OdbcCommand(errSql.Sql, conn)) cmd.ExecuteNonQuery();
                    AddStep(""OdbcException."" + errSql.Name, ""NO_ERROR"", null, ""{}"");
                }
                catch (OdbcException ex)
                {
                    var esb = new StringBuilder();
                    esb.Append('[');
                    for (int i = 0; i < ex.Errors.Count; i++)
                    {
                        if (i > 0) esb.Append(',');
                        var e = ex.Errors[i];
                        esb.Append(""{\""sqlState\"":"").Append(Jw.S(e.SQLState))
                           .Append("",\""nativeError\"":"").Append(e.NativeError)
                           .Append("",\""source\"":"").Append(Jw.S(e.Source))
                           .Append("",\""message\"":"").Append(Jw.S(e.Message)).Append('}');
                    }
                    esb.Append(']');
                    AddStep(""OdbcException."" + errSql.Name, ""EXCEPTION"", ""errors="" + ex.Errors.Count,
                        ""{\""errorCode\"":"" + ex.ErrorCode + "",\""errors\"":"" + esb + ""}"");
                }
            }

            // 6. Loaded modules inside net48 process
            AddStep(""Net48.LoadedModules"", ""OK"", ""System.Data.Odbc"", Jw.RelevantModulesJson());
        }

        Console.WriteLine(""{\""completed\"":true,\""steps\"":["" + string.Join("","", Steps.ToArray()) + ""]}"");
        return 0;
    }
}
" + SharedJsonHelperCSharp5;

    private static string BuildNet48OleDbSource() => @"
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.OleDb;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

class Program
{
    static readonly List<string> Steps = new List<string>();
    static void AddStep(string name, string status, string detail, string dataJson)
    {
        Steps.Add(""{\""name\"":"" + Jw.S(name) + "",\""status\"":"" + Jw.S(status) + "",\""detail\"":"" + Jw.S(detail) + "",\""data\"":"" + dataJson + ""}"");
    }

    static void RunForFlavor(string flavor, string dbPath, string attemptDir, bool doMutations)
    {
        string cs = ""Provider=Microsoft.ACE.OLEDB.12.0;Data Source="" + dbPath + "";"";
        using (var conn = new OleDbConnection(cs))
        {
            conn.Open();
            AddStep(flavor + "".OleDbConnection.Open"", ""OK"", ""ver="" + conn.ServerVersion + "", prov="" + conn.Provider,
                ""{\""runtime\"":"" + Jw.S(Environment.Version.ToString()) + "",\""is64Bit\"":"" + (Environment.Is64BitProcess ? ""true"" : ""false"")
                + "",\""provider\"":"" + Jw.S(conn.Provider) + "",\""serverVersion\"":"" + Jw.S(conn.ServerVersion)
                + "",\""dataSource\"":"" + Jw.S(Jw.San(conn.DataSource, attemptDir)) + "",\""state\"":"" + Jw.S(conn.State.ToString()) + ""}"");

            // 1. GetOleDbSchemaTable across Tables, Columns, Indexes, Primary_Keys, Foreign_Keys, Views, Procedures
            foreach (var s in new[]
            {
                new { Name = ""Tables"", Guid = OleDbSchemaGuid.Tables, Rest = (object[])null },
                new { Name = ""Columns_Items"", Guid = OleDbSchemaGuid.Columns, Rest = new object[] { null, null, ""Items"", null } },
                new { Name = ""Indexes_Items"", Guid = OleDbSchemaGuid.Indexes, Rest = new object[] { null, null, null, null, ""Items"" } },
                new { Name = ""Primary_Keys"", Guid = OleDbSchemaGuid.Primary_Keys, Rest = (object[])null },
                new { Name = ""Foreign_Keys"", Guid = OleDbSchemaGuid.Foreign_Keys, Rest = (object[])null },
                new { Name = ""Views"", Guid = OleDbSchemaGuid.Views, Rest = (object[])null },
                new { Name = ""Procedures"", Guid = OleDbSchemaGuid.Procedures, Rest = (object[])null },
            })
            {
                try
                {
                    DataTable dt = conn.GetOleDbSchemaTable(s.Guid, s.Rest);
                    AddStep(flavor + "".GetOleDbSchemaTable."" + s.Name, ""OK"", ""rows="" + (dt != null ? dt.Rows.Count : 0),
                        dt != null ? Jw.TableJson(dt, 30, attemptDir) : ""null"");
                }
                catch (Exception ex)
                {
                    AddStep(flavor + "".GetOleDbSchemaTable."" + s.Name, ""EXCEPTION"", ex.GetType().Name, ""{\""message\"":"" + Jw.S(ex.Message) + ""}"");
                }
            }

            // 2. GetSchema(""Tables"")
            try
            {
                DataTable gs = conn.GetSchema(""Tables"");
                AddStep(flavor + "".GetSchema.Tables"", ""OK"", ""rows="" + gs.Rows.Count, Jw.TableJson(gs, 30, attemptDir));
            }
            catch (Exception ex)
            {
                AddStep(flavor + "".GetSchema.Tables"", ""EXCEPTION"", ex.GetType().Name, ""{\""message\"":"" + Jw.S(ex.Message) + ""}"");
            }

            // 3. OleDbCommand.ExecuteReader + CommandBehavior.SequentialAccess on Items
            using (var cmd = new OleDbCommand(""SELECT ID, Code, L, D, C, Dt, Txt, M, B, Bin, Y, Sh, Bt, Sg, G, N FROM Items ORDER BY ID"", conn))
            using (var rdr = cmd.ExecuteReader(CommandBehavior.SequentialAccess))
            {
                var colsSb = new StringBuilder();
                colsSb.Append('[');
                for (int i = 0; i < rdr.FieldCount; i++)
                {
                    if (i > 0) colsSb.Append(',');
                    colsSb.Append(""{\""ordinal\"":"").Append(i)
                          .Append("",\""name\"":"").Append(Jw.S(rdr.GetName(i)))
                          .Append("",\""dataTypeName\"":"").Append(Jw.S(rdr.GetDataTypeName(i)))
                          .Append("",\""clrType\"":"").Append(Jw.S(rdr.GetFieldType(i).FullName)).Append('}');
                }
                colsSb.Append(']');

                var rowsSb = new StringBuilder();
                rowsSb.Append('[');
                int rCount = 0;
                while (rdr.Read())
                {
                    if (rCount > 0) rowsSb.Append(',');
                    rowsSb.Append('{');
                    for (int i = 0; i < rdr.FieldCount; i++)
                    {
                        if (i > 0) rowsSb.Append(',');
                        string colName = rdr.GetName(i);
                        if (colName == ""M"" && !rdr.IsDBNull(i))
                        {
                            // SequentialAccess GetChars chunked read
                            char[] ch = new char[64];
                            long total = 0;
                            string head = """";
                            while (true)
                            {
                                long got = rdr.GetChars(i, total, ch, 0, ch.Length);
                                if (total == 0 && got > 0) head = new string(ch, 0, (int)Math.Min(got, 32));
                                total += got;
                                if (got < ch.Length) break;
                            }
                            rowsSb.Append(Jw.S(colName)).Append(':').Append(Jw.S(""chars("" + total + ""):"" + head));
                        }
                        else if (colName == ""B"" && !rdr.IsDBNull(i))
                        {
                            byte[] bb = new byte[64];
                            long total = 0;
                            while (true)
                            {
                                long got = rdr.GetBytes(i, total, bb, 0, bb.Length);
                                total += got;
                                if (got < bb.Length) break;
                            }
                            rowsSb.Append(Jw.S(colName)).Append(':').Append(Jw.S(""bytes("" + total + "")""));
                        }
                        else
                        {
                            object v = rdr.IsDBNull(i) ? null : rdr.GetValue(i);
                            rowsSb.Append(Jw.S(colName)).Append(':').Append(Jw.V(v, attemptDir));
                        }
                    }
                    rowsSb.Append('}');
                    rCount++;
                }
                rowsSb.Append(']');
                AddStep(flavor + "".OleDbDataReader.SequentialAccess-Items"", ""OK"", ""rows="" + rCount,
                    ""{\""columns\"":"" + colsSb + "",\""rows\"":"" + rowsSb + ""}"");
            }

            // 4. OleDbDataAdapter.Fill on Seq
            using (var da = new OleDbDataAdapter(""SELECT ID FROM Seq ORDER BY ID"", conn))
            {
                var dt = new DataTable();
                int filled = da.Fill(dt);
                AddStep(flavor + "".OleDbDataAdapter.Fill-Seq"", ""OK"", ""filled="" + filled, Jw.TableJson(dt, 10, attemptDir));
            }

            if (doMutations)
            {
                // 5. OleDbParameter typed values & DBNull + OleDbTransaction commit & rollback
                using (var cmd = new OleDbCommand(""SELECT ID, Code, Txt FROM Items WHERE Code = ?"", conn))
                {
                    cmd.Parameters.Add(""@p1"", OleDbType.VarWChar, 10).Value = ""a1"";
                    using (var r = cmd.ExecuteReader())
                    {
                        bool has = r.Read();
                        AddStep(flavor + "".OleDbParameter.Select"", ""OK"", ""hasRow="" + has,
                            has ? (""{\""id\"":"" + Jw.V(r[0], attemptDir) + "",\""code\"":"" + Jw.V(r[1], attemptDir) + "",\""txt\"":"" + Jw.V(r[2], attemptDir) + ""}"") : ""{}"");
                    }
                }

                // Insert with DBNull parameter inside Rollback, then Commit
                int afterRb, afterCm;
                using (var tx = conn.BeginTransaction())
                {
                    using (var cmd = new OleDbCommand(""INSERT INTO Seq (ID) VALUES (?)"", conn, tx))
                    {
                        cmd.Parameters.Add(""@id"", OleDbType.Integer).Value = 961;
                        cmd.ExecuteNonQuery();
                    }
                    tx.Rollback();
                }
                using (var chk = new OleDbCommand(""SELECT COUNT(*) FROM Seq WHERE ID = 961"", conn))
                    afterRb = Convert.ToInt32(chk.ExecuteScalar());

                using (var tx = conn.BeginTransaction())
                {
                    using (var cmd = new OleDbCommand(""INSERT INTO Items (Code, Txt) VALUES (?, ?)"", conn, tx))
                    {
                        cmd.Parameters.Add(""@c"", OleDbType.VarWChar, 10).Value = ""NET48"";
                        cmd.Parameters.Add(""@t"", OleDbType.VarWChar, 50).Value = DBNull.Value;
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                using (var chk = new OleDbCommand(""SELECT COUNT(*) FROM Items WHERE Code = 'NET48' AND Txt IS NULL"", conn))
                    afterCm = Convert.ToInt32(chk.ExecuteScalar());

                AddStep(flavor + "".OleDbTransaction.Rollback-and-Commit-with-DBNull"", ""OK"", ""afterRb="" + afterRb + "", afterCm="" + afterCm,
                    ""{\""countAfterRollback961\"":"" + afterRb + "",\""countAfterCommitNullTxt\"":"" + afterCm + ""}"");

                // 6. OleDbException error collection & native error codes
                foreach (var errSql in new[]
                {
                    new { Name = ""invalid-table"", Sql = ""SELECT * FROM NoSuchNet48OleTable"" },
                    new { Name = ""duplicate-key"", Sql = ""INSERT INTO Seq (ID) VALUES (1)"" },
                })
                {
                    try
                    {
                        using (var cmd = new OleDbCommand(errSql.Sql, conn)) cmd.ExecuteNonQuery();
                        AddStep(flavor + "".OleDbException."" + errSql.Name, ""NO_ERROR"", null, ""{}"");
                    }
                    catch (OleDbException ex)
                    {
                        var esb = new StringBuilder();
                        esb.Append('[');
                        for (int i = 0; i < ex.Errors.Count; i++)
                        {
                            if (i > 0) esb.Append(',');
                            var e = ex.Errors[i];
                            esb.Append(""{\""sqlState\"":"").Append(Jw.S(e.SQLState))
                               .Append("",\""nativeError\"":"").Append(e.NativeError)
                               .Append("",\""source\"":"").Append(Jw.S(e.Source))
                               .Append("",\""message\"":"").Append(Jw.S(e.Message)).Append('}');
                        }
                        esb.Append(']');
                        AddStep(flavor + "".OleDbException."" + errSql.Name, ""EXCEPTION"", ""errors="" + ex.Errors.Count,
                            ""{\""errorCode\"":"" + ex.ErrorCode + "",\""hresult\"":"" + Jw.S(""0x"" + ex.ErrorCode.ToString(""X8"")) + "",\""errors\"":"" + esb + ""}"");
                    }
                }
            }
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        string attemptDir = args[0];
        string accdb = args[1];
        string mdb = args.Length > 2 ? args[2] : null;

        RunForFlavor(""accdb"", accdb, attemptDir, true);
        if (mdb != null) RunForFlavor(""mdb"", mdb, attemptDir, false);

        AddStep(""Net48.LoadedModules"", ""OK"", ""System.Data.OleDb"", Jw.RelevantModulesJson());
        Console.WriteLine(""{\""completed\"":true,\""steps\"":["" + string.Join("","", Steps.ToArray()) + ""]}"");
        Console.Out.Flush();
        return 0;
    }
}
" + SharedJsonHelperCSharp5;
}
