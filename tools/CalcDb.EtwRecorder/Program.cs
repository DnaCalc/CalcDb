using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace CalcDb.EtwRecorder;

/// <summary>
/// <c>calcdb-etw-recorder --queue DIR</c>: record Microsoft-Windows-Kernel-File events for the files under one attempt
/// directory (R-CRASH-1 CRASH-ORDER, CRASH-OBS; R-TXN-1 TXN-FLUSH; R-LOCK-2 RO-NATIVE). Started elevated by the
/// owner-installed scheduled task; it reads one request (<c>DIR\request.json</c>: id, watchDir, out, maxSeconds),
/// writes <c>DIR\ready-ID</c> once its session is enabled, records until <c>DIR\stop-ID</c> appears or maxSeconds
/// pass, then writes <c>DIR\done-ID</c> with a one-line outcome.
/// It only ever writes <c>out</c>, which must lie inside <c>watchDir</c>, which must lie inside the allowed root
/// written by the installer next to this executable (<c>allowed-root.txt</c>, administrators only); no path component
/// may be a reparse point. Each recorded line is one event on a file under <c>watchDir</c>, from any process,
/// including the system's lazy-writer and paging writes to those files.
/// </summary>
internal static class Program
{
    private const string Provider = "Microsoft-Windows-Kernel-File";

    // KERNEL_FILE_KEYWORD_FILENAME 0x10, FILEIO 0x20, CREATE 0x80, READ 0x100, WRITE 0x200, DELETE_PATH 0x400,
    // RENAME_SETLINK_PATH 0x800.
    private const ulong Keywords = 0x10 | 0x20 | 0x80 | 0x100 | 0x200 | 0x400 | 0x800;

    private static readonly string[] Fields = ["FileObject", "FileKey", "ByteOffset", "IOSize", "IOFlags", "ExtraFlags", "CreateOptions", "CreateAttributes", "ShareAccess", "InfoClass", "IssuingThreadId", "Status"];

    private static int Main(string[] args)
    {
        if (args.Contains("--selftest"))
        {
            // Needs no elevation and no kernel session: file-naming and path/writer safety self-tests.
            string? failure = FileNames.SelfTest() ?? SelfTest();
            Console.Error.WriteLine(failure ?? "selftest ok");
            return failure is null ? 0 : 1;
        }
        int q = Array.IndexOf(args, "--queue");
        if (q < 0 || q + 1 >= args.Length)
        {
            return 2;
        }
        string queue = args[q + 1];
        string requestPath = Path.Combine(queue, "request.json");
        if (!File.Exists(requestPath))
        {
            return 3;
        }
        Request request;
        try
        {
            request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestPath), JsonOptions) ?? throw new InvalidDataException("empty request");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
        {
            return 4;
        }
        string safeId = Safe(request.Id);
        if (safeId.Length == 0)
        {
            return 4;
        }
        string done = Path.Combine(queue, "done-" + safeId);
        try
        {
            if (string.IsNullOrWhiteSpace(request.WatchDir))
            {
                throw new InvalidDataException("request.watchDir is missing or empty.");
            }
            if (string.IsNullOrWhiteSpace(request.Out))
            {
                throw new InvalidDataException("request.out is missing or empty.");
            }
            string allowedRoot = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "allowed-root.txt")).Trim();
            string watch = Validate(allowedRoot, request.WatchDir);
            string output = Validate(watch, request.Out);
            string devicePrefix = NormalizeDevicePrefix(DevicePath(watch));
            int written;
            string unnamed;
            // Dispose (flush + close handle + reject late ETW callbacks) before writing done-<id>, so the runner
            // and Sealer never race against an open StreamWriter handle or late post-timeout writes.
            using (var writer = new SynchronizedTraceWriter(output))
            {
                (_, unnamed) = Record(safeId, request, queue, devicePrefix, writer);
                writer.Dispose();
                written = writer.Written;
            }
            File.WriteAllText(done, $"ok {written} events ({unnamed})");
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(done, "failed: " + ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
    }

    private static (int Written, string Unnamed) Record(string safeId, Request request, string queue, string devicePrefix, SynchronizedTraceWriter writer)
    {
        var names = new FileNames();
        using var session = new TraceEventSession("CalcDbEtwRecorder-" + safeId);
        session.StopOnDispose = true;
        session.EnableProvider(Provider, TraceEventLevel.Verbose, Keywords);
        session.Source.Dynamic.All += e =>
        {
            ulong fileObject = Ulong(e, "FileObject");
            ulong fileKey = Ulong(e, "FileKey");
            string? name = e.PayloadIndex("FileName") >= 0 ? e.PayloadByName("FileName") as string : null;
            string? known = names.Resolve(e.EventName, fileObject, fileKey, name);
            if (known is null || !known.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            var line = new Dictionary<string, object?>
            {
                ["ms"] = Math.Round(e.TimeStampRelativeMSec, 4),
                ["pid"] = e.ProcessID,
                ["tid"] = e.ThreadID,
                ["event"] = e.EventName,
                ["file"] = known[devicePrefix.Length..].TrimStart('\\'),
            };
            foreach (string field in Fields)
            {
                if (e.PayloadIndex(field) >= 0)
                {
                    object? v = e.PayloadByName(field);
                    line[char.ToLowerInvariant(field[0]) + field[1..]] = v is ulong or long or int or uint ? Convert.ToString(v, CultureInfo.InvariantCulture) : v?.ToString();
                }
            }
            _ = writer.TryWriteLine(JsonSerializer.Serialize(line));
        };
        var processing = Task.Run(() => session.Source.Process());
        File.WriteAllText(Path.Combine(queue, "ready-" + safeId), "ready");
        string stop = Path.Combine(queue, "stop-" + safeId);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(stop) && clock.Elapsed.TotalSeconds < Math.Clamp(request.MaxSeconds, 1, 3600))
        {
            Thread.Sleep(50);
        }
        // Let the lazy writer's last writes arrive before the session stops.
        Thread.Sleep(Math.Clamp(request.SettleMs, 0, 30000));
        session.Stop();
        _ = processing.Wait(TimeSpan.FromSeconds(30));
        writer.Flush();
        // How many events (of any file, any process) never got a name: a trace where this is high is missing writes.
        string unnamed = $"{names.Unnamed} events unnamed, {names.UnnamedWrites} of them writes";
        return (writer.Written, unnamed);
    }

    private static ulong Ulong(TraceEvent e, string field)
    {
        if (e.PayloadIndex(field) < 0)
        {
            return 0;
        }
        object? v = e.PayloadByName(field);
        return v switch { ulong u => u, long l => unchecked((ulong)l), int i => unchecked((ulong)i), uint u => u, _ => 0 };
    }

    /// <summary>
    /// The full path, if it lies strictly inside <paramref name="root"/> and neither the target nor any directory
    /// component from the drive root through <paramref name="root"/> down to its parent is a reparse point.
    /// </summary>
    internal static string Validate(string root, string path, Func<string, bool>? isReparsePoint = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new UnauthorizedAccessException("Allowed root path is empty.");
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidDataException("Target path is empty.");
        }
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"{full} is outside {fullRoot}.");
        }
        Func<string, bool> checkReparse = isReparsePoint ?? HasReparsePointAttribute;
        if (checkReparse(full))
        {
            throw new UnauthorizedAccessException($"{full} is a reparse point.");
        }
        string? driveRoot = Path.GetPathRoot(full);
        for (string? dir = Path.GetDirectoryName(full); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (driveRoot is not null && string.Equals(dir, driveRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (checkReparse(dir))
            {
                throw new UnauthorizedAccessException($"{dir} is a reparse point.");
            }
        }
        return full;
    }

    private static bool HasReparsePointAttribute(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal static string NormalizeDevicePrefix(string devicePath) =>
        devicePath.TrimEnd('\\') + "\\";

    /// <summary>The NT device form of a path (\Device\HarddiskVolumeN\...), as Kernel-File events name files.</summary>
    private static string DevicePath(string path)
    {
        string drive = Path.GetPathRoot(path)!.TrimEnd('\\');
        var buffer = new char[1024];
        uint n = QueryDosDeviceW(drive, buffer, (uint)buffer.Length);
        if (n == 0)
        {
            throw new IOException("QueryDosDevice failed for " + drive);
        }
        string device = new string(buffer, 0, Array.IndexOf(buffer, '\0'));
        return device + path[drive.Length..];
    }

    internal static string Safe(string? id) =>
        string.IsNullOrEmpty(id) ? "" : string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));

    internal static string? SelfTest()
    {
        // 1. Safe(id) rejects null, empty, and punctuation-only ids.
        if (Safe(null).Length != 0 || Safe("").Length != 0 || Safe("!!!").Length != 0 || Safe("abc-1_2!").Length != 7)
        {
            return "Safe(id) failed";
        }

        // 2. NormalizeDevicePrefix prevents sibling directory prefix bleed (attempt-1 vs attempt-10).
        string prefix = NormalizeDevicePrefix(@"\Device\HarddiskVolume3\store\attempts\attempt-1");
        if (prefix != @"\Device\HarddiskVolume3\store\attempts\attempt-1\")
        {
            return "NormalizeDevicePrefix trailing slash missing";
        }
        if (@"\Device\HarddiskVolume3\store\attempts\attempt-10\a.accdb".StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return "sibling attempt-10 matched attempt-1 prefix";
        }
        if (!@"\Device\HarddiskVolume3\store\attempts\attempt-1\a.accdb".StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return "child file did not match attempt-1 prefix";
        }

        // 3. Validate checks every component from drive root through fullRoot down to parent AND target itself.
        string tempRoot = Path.Combine(Path.GetTempPath(), "calcdb-etw-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            string realBase = Path.Combine(tempRoot, "real");
            string realSub = Path.Combine(realBase, "sub");
            string realAttempt = Path.Combine(realSub, "attempt-1");
            string realArtifacts = Path.Combine(realAttempt, "artifacts");
            Directory.CreateDirectory(realArtifacts);
            string validOut = Path.Combine(realArtifacts, "etw-file-io.jsonl");

            if (!string.Equals(Validate(realSub, validOut), validOut, StringComparison.OrdinalIgnoreCase))
            {
                return "valid path rejected";
            }

            // Outside root must throw UnauthorizedAccessException.
            try
            {
                _ = Validate(realSub, Path.Combine(realBase, "escape.jsonl"));
                return "outside-root path was not rejected";
            }
            catch (UnauthorizedAccessException)
            {
            }

            // Synthetic target file reparse point must throw UnauthorizedAccessException.
            try
            {
                _ = Validate(realSub, validOut, p => string.Equals(p, validOut, StringComparison.OrdinalIgnoreCase));
                return "target file reparse point was not rejected";
            }
            catch (UnauthorizedAccessException)
            {
            }

            // Real NTFS directory junctions (unelevated mklink /J): ancestor above root, fullRoot itself, intermediate, and target.
            string ancestorLink = Path.Combine(tempRoot, "ancestor-link");
            string rootLink = Path.Combine(tempRoot, "root-link");
            string childLink = Path.Combine(realAttempt, "linked-artifacts");
            CreateJunction(ancestorLink, realBase);
            CreateJunction(rootLink, realSub);
            CreateJunction(childLink, realArtifacts);

            string[] mustReject =
            [
                // Ancestor above fullRoot is a junction
                Path.Combine(ancestorLink, "sub", "attempt-1", "artifacts", "etw.jsonl"),
                // fullRoot itself is a junction
                Path.Combine(rootLink, "attempt-1", "artifacts", "etw.jsonl"),
                // Intermediate component below fullRoot is a junction
                Path.Combine(childLink, "etw.jsonl"),
                // Target itself is a junction (watchDir = junction)
                childLink,
            ];
            string[] roots =
            [
                Path.Combine(ancestorLink, "sub"),
                rootLink,
                realSub,
                realSub,
            ];
            for (int i = 0; i < mustReject.Length; i++)
            {
                try
                {
                    _ = Validate(roots[i], mustReject[i]);
                    return $"reparse case {i} ({mustReject[i]}) was not rejected";
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }

        // 4. SynchronizedTraceWriter never throws ObjectDisposedException if callback writes after Dispose.
        using var backing = new StringWriter();
        var syncWriter = new SynchronizedTraceWriter(backing);
        if (!syncWriter.TryWriteLine("line-1") || syncWriter.Written != 1)
        {
            return "SynchronizedTraceWriter failed before dispose";
        }
        syncWriter.Dispose();
        if (syncWriter.TryWriteLine("line-after-dispose") || syncWriter.Written != 1)
        {
            return "SynchronizedTraceWriter wrote after dispose";
        }
        syncWriter.Flush();
        return null;
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        if (!proc.WaitForExit(10000) || proc.ExitCode != 0)
        {
            throw new IOException($"mklink /J failed: {proc.StandardError.ReadToEnd()}");
        }
    }

    internal sealed class SynchronizedTraceWriter : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly TextWriter _writer;
        private bool _disposed;
        private int _written;

        public SynchronizedTraceWriter(string outputPath)
            : this(new StreamWriter(outputPath, append: false, new UTF8Encoding(false)) { AutoFlush = false })
        {
        }

        internal SynchronizedTraceWriter(TextWriter writer) => _writer = writer;

        public int Written
        {
            get
            {
                lock (_gate)
                {
                    return _written;
                }
            }
        }

        public bool TryWriteLine(string line)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }
                _writer.WriteLine(line);
                _written++;
                return true;
            }
        }

        public void Flush()
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    _writer.Flush();
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                _writer.Flush();
                _writer.Dispose();
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed record Request(string? Id, string? WatchDir, string? Out, int MaxSeconds = 600, int SettleMs = 3000);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string device, [Out] char[] target, uint max);
}
