using System.Globalization;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;

namespace CalcDb.Oracle.Runner;

/// <summary>
/// <c>calcdb-oracle verify-ace --run &lt;name&gt; [--limit N] [--store &lt;path&gt;] [--repo &lt;path&gt;]</c>
/// (T-COMPACT-1 ACE-opener audit): samples deduplicated <c>.accdb</c>/<c>.mdb</c> artifacts produced by candidate
/// attempts in a compare-set run and verifies each read-only under ACE 16 (<c>DAO.DBEngine.120</c>) on the
/// private desktop (<see cref="OwnedWorker"/>, AGENTS.md Oracle Conduct).
/// </summary>
internal static class VerifyAceCommand
{
    internal const int DefaultLimit = 25;

    private static readonly string[] SupportedOptions = ["run", "limit", "store", "repo", "worker", "timeout", "desktop"];

    internal sealed record CandidateDbArtifact(
        string Folder,
        string CaseId,
        string AttemptId,
        string Role,
        string Kind,
        string RelativePath,
        string Sha256,
        long Length,
        string FilePath);

    internal sealed record AceProbeResult(
        bool OpenedCleanly,
        string? Summary,
        string? ErrorDetail);

    public static int Run(JobStore store, Options options, string repo)
    {
        if (options.Names.FirstOrDefault(n => !SupportedOptions.Contains(n)) is { } unknown)
        {
            Console.Error.WriteLine($"verify-ace: unknown option --{unknown}; options: {string.Join(" ", SupportedOptions.Select(o => "--" + o))}");
            return 2;
        }
        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("ACE 16 verification runs only on a Windows oracle host.");
        }

        string runRef = options.Require("run");
        int limit = DefaultLimit;
        if (options.Get("limit") is { } limitRaw)
        {
            if (!int.TryParse(limitRaw, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit < 0)
            {
                throw new ArgumentException($"--limit '{limitRaw}': expected a non-negative integer (0 = all).");
            }
        }

        string runsDir = Path.Combine(store.Root, "compare-sets");
        CompareSet.Run run = Program.ResolveRun(runRef, repo, runsDir)
            ?? throw new ArgumentException($"--run {runRef}: no such run.");

        IReadOnlyList<CandidateDbArtifact> allArtifacts = CollectCandidateArtifacts(store, run);
        IReadOnlyList<CandidateDbArtifact> sampled = SampleCandidateArtifacts(allArtifacts, limit);
        if (sampled.Count == 0)
        {
            Console.WriteLine($"verify-ace: 0 / 0 opened cleanly (no candidate .accdb/.mdb artifacts found in store for run '{run.Name}')");
            return 0;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "calcdb-verify-ace-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tempStore = new JobStore(tempRoot);
            var aceSetup = new Program.AttemptSetup(Program.ToolingRevision(repo), Program.BookRevision(repo), Implementation: null);
            int openedCleanly = 0;
            int failed = 0;

            for (int i = 0; i < sampled.Count; i++)
            {
                CandidateDbArtifact artifact = sampled[i];
                string shortSha = artifact.Sha256[..Math.Min(12, artifact.Sha256.Length)];
                string fileName = Path.GetFileName(artifact.RelativePath);
                FixtureInput input = tempStore.ImportContent(
                    artifact.FilePath,
                    "db",
                    fileName,
                    $"verify-ace {artifact.AttemptId} {artifact.Role}");
                ProbeTargets targets = ResolveProbeTargets(store, artifact);
                Question question = BuildProbeQuestion(input, artifact, targets.Password, targets.UserTableNames, targets.HasLinkedTables);
                string token = $"verify-ace.{i + 1}.{shortSha}";
                tempStore.SubmitOrQuery(token, question, "windows-x64-ace-local");

                CaptureManifest manifest = Program.RunAttempt(tempStore, token, options, repo, aceSetup, keepObservedDbFiles: false);
                string capturePath = Path.Combine(tempStore.AttemptDirectory(manifest.AttemptId), "capture.json");
                Capture? capture = File.Exists(capturePath) ? EvidenceJson.Read<Capture>(capturePath) : null;
                AceProbeResult result = EvaluateCapture(manifest, capture);
                if (result.OpenedCleanly)
                {
                    openedCleanly++;
                    Console.WriteLine($"OK   {artifact.CaseId} ({artifact.Role}, {shortSha}): {result.Summary}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"FAIL {artifact.CaseId} ({artifact.Role}, {shortSha}): {result.ErrorDetail}");
                }
            }

            Console.WriteLine($"verify-ace: {openedCleanly} / {sampled.Count} opened cleanly ({allArtifacts.Count} total artifacts in store, limit={(limit == 0 ? "all" : limit.ToString(CultureInfo.InvariantCulture))})");
            return failed == 0 ? 0 : 1;
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                foreach (string file in Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    /// <summary>
    /// Collect all <c>.accdb</c>/<c>.mdb</c> artifacts (<c>file-snapshot</c>, <c>observed-db-snapshot</c>, or
    /// <c>output:*</c>) still readable on disk for candidate attempts matched to <paramref name="run"/>.
    /// </summary>
    internal static IReadOnlyList<CandidateDbArtifact> CollectCandidateArtifacts(JobStore store, CompareSet.Run run)
    {
        Dictionary<string, List<string>> jobsByPrefix = CompareStops.IndexCalcDbJobs(store.Root);
        var found = new List<CandidateDbArtifact>();
        foreach (CompareSet.Entry entry in run.Entries)
        {
            string? attemptId = CompareStops.FindCandidateAttempt(store, run, entry.CaseId, jobsByPrefix);
            if (attemptId is null)
            {
                continue;
            }
            CaptureManifest? manifest = store.GetManifest(attemptId);
            if (manifest is null)
            {
                continue;
            }
            string attemptDir = store.AttemptDirectory(attemptId);
            foreach (ArtifactRef a in manifest.Artifacts)
            {
                if (!IsEligibleDatabaseArtifact(a))
                {
                    continue;
                }
                string localPath = Path.Combine(attemptDir, a.RelativePath);
                string? filePath = File.Exists(localPath) ? localPath : store.FindContent(a.Sha256);
                if (filePath is null)
                {
                    continue;
                }
                found.Add(new CandidateDbArtifact(
                    entry.Folder,
                    entry.CaseId,
                    attemptId,
                    a.Role,
                    a.Kind,
                    a.RelativePath,
                    a.Sha256,
                    a.Length,
                    filePath));
            }
        }
        return found;
    }

    internal static bool IsEligibleDatabaseArtifact(ArtifactRef artifact) =>
        (artifact.Kind is "file-snapshot" or "observed-db-snapshot" or "output-file" or "changed-input" or "new-file-beside-input"
            || artifact.Role.StartsWith("output:", StringComparison.Ordinal))
        && (artifact.RelativePath.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
            || artifact.RelativePath.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Deduplicate candidate database artifacts by <c>Sha256</c> and sample up to <paramref name="limit"/>
    /// (<c>0</c> = all) distributed round-robin across distinct folders, prioritizing final output/changed-input
    /// artifacts ahead of mid-session snapshots within each folder.
    /// </summary>
    internal static IReadOnlyList<CandidateDbArtifact> SampleCandidateArtifacts(IReadOnlyList<CandidateDbArtifact> candidates, int limit)
    {
        if (limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be non-negative.");
        }
        if (candidates.Count == 0)
        {
            return [];
        }

        var seenSha = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<CandidateDbArtifact>();
        foreach (CandidateDbArtifact c in candidates
            .OrderBy(c => c.Folder, StringComparer.Ordinal)
            .ThenBy(c => c.Kind is "output-file" or "changed-input" or "new-file-beside-input" || c.Role.StartsWith("output:", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(c => c.CaseId, StringComparer.Ordinal)
            .ThenBy(c => c.AttemptId, StringComparer.Ordinal)
            .ThenBy(c => c.Role, StringComparer.Ordinal)
            .ThenBy(c => c.Sha256, StringComparer.Ordinal))
        {
            if (seenSha.Add(c.Sha256))
            {
                deduped.Add(c);
            }
        }

        if (limit == 0 || deduped.Count <= limit)
        {
            return deduped;
        }

        List<Queue<CandidateDbArtifact>> queues =
        [
            .. deduped
                .GroupBy(c => c.Folder, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new Queue<CandidateDbArtifact>(g)),
        ];

        var sampled = new List<CandidateDbArtifact>(limit);
        while (sampled.Count < limit && queues.Count > 0)
        {
            for (int i = 0; i < queues.Count && sampled.Count < limit;)
            {
                sampled.Add(queues[i].Dequeue());
                if (queues[i].Count == 0)
                {
                    queues.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }
        }
        return sampled;
    }

    internal sealed record ProbeTargets(string? Password, IReadOnlyList<string> UserTableNames, bool HasLinkedTables);

    private const int MaxForwardOnlyReadTables = 16;

    /// <summary>
    /// Resolve any trace password from the candidate attempt's <c>capture.json</c> (verified against page 0 via
    /// <see cref="DatabaseProtection.TryAuthenticate"/> so unrelated passwords are never passed to unprotected
    /// databases) and collect local user table names for lightweight forward-only reads.
    /// </summary>
    internal static ProbeTargets ResolveProbeTargets(JobStore store, CandidateDbArtifact artifact)
    {
        IReadOnlyList<string> tracePasswords = ReadAttemptTracePasswords(store, artifact.AttemptId);
        if (!File.Exists(artifact.FilePath))
        {
            return new ProbeTargets(tracePasswords.Count > 0 ? tracePasswords[0] : null, [], HasLinkedTables: false);
        }

        byte[] bytes = File.ReadAllBytes(artifact.FilePath);
        string? password = SelectMatchingPassword(bytes, tracePasswords);
        NativeImageReport report = NativeImageInspector.VerifyStandalone(
            bytes,
            options: new NativeImageInspectionOptions(Passwords: password is null ? null : [password]));

        List<string> userTables =
        [
            .. report.UserTables
                .Where(t => (t.Entry.Flags & unchecked((int)0x80000008)) == 0
                    && !IsGeneratedComplexFlatTableName(t.Entry.Name))
                .Select(t => t.Entry.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxForwardOnlyReadTables),
        ];
        return new ProbeTargets(password, userTables, report.LinkedTables.Count > 0);
    }

    internal static IReadOnlyList<string> ReadAttemptTracePasswords(JobStore store, string attemptId)
    {
        string capturePath = Path.Combine(store.AttemptDirectory(attemptId), "capture.json");
        if (!File.Exists(capturePath))
        {
            return [];
        }
        try
        {
            Capture capture = EvidenceJson.Read<Capture>(capturePath);
            return CallTraceComparison.ExtractTracePasswords(capture);
        }
        catch (Exception ex) when (ex is EvidenceFormatException or IOException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    internal static string? SelectMatchingPassword(ReadOnlySpan<byte> imageBytes, IReadOnlyList<string> tracePasswords)
    {
        if (tracePasswords.Count == 0 || imageBytes.Length < 8)
        {
            return null;
        }
        // CFBF-encrypted ACCDB container: page 0 is wrapped in CFBF so DatabaseProtection.Inspect cannot verify it offline.
        if (imageBytes.Slice(0, 8).SequenceEqual((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
        {
            return tracePasswords[0];
        }
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        if (imageBytes.Length < d.PageSize)
        {
            return null;
        }
        ReadOnlySpan<byte> page0 = imageBytes[..d.PageSize];
        DatabaseProtectionInfo? protInfo = DatabaseProtection.Inspect(page0, d);
        if (protInfo is null || !protInfo.RequiresPassword)
        {
            return null;
        }
        foreach (string pwd in tracePasswords)
        {
            if (string.IsNullOrEmpty(pwd))
            {
                continue;
            }
            if (DatabaseProtection.TryAuthenticate(page0, pwd, out _, out _, out _, d))
            {
                return pwd;
            }
        }
        return tracePasswords[0];
    }

    internal static Question BuildProbeQuestion(
        FixtureInput input,
        CandidateDbArtifact artifact,
        string? password = null,
        IReadOnlyList<string>? userTableNames = null,
        bool hasLinkedTables = false)
    {
        string connect = string.IsNullOrEmpty(password) ? "" : $";PWD={password}";
        var program = new List<Operation>
        {
            new CreateObject("DAO.DBEngine.120", "eng"),
            new Invoke("eng", "OpenDatabase", DispatchKind.Method, [new InputPathArg("db"), new BoolArg(false), new BoolArg(true), new BstrArg(connect)]) { Bind = "db" },
            new Invoke("db", "TableDefs", DispatchKind.PropertyGet, []) { Bind = "tdfs" },
            new Invoke("tdfs", "Count", DispatchKind.PropertyGet, []),
        };

        // Enumerate all TableDef names without calling TableDef.Indexes on MSys* system tables (which ACE 16
        // rejects with DAO 3110 under default Admin, r-cat-1b/tabledef-members-ddl) or resolving absent external
        // linked-table targets, then inspect Fields.Count and Indexes.Count on each local user table explicitly.
        _ = hasLinkedTables;
        program.Add(new ForEachItem("tdfs", "td", 512, [new Invoke("td", "Name", DispatchKind.PropertyGet, [])]));
        foreach (string tableName in (userTableNames ?? []).Take(MaxForwardOnlyReadTables))
        {
            program.Add(new Invoke("tdfs", "Item", DispatchKind.MethodOrGet, [new BstrArg(tableName)]) { Bind = "ltd" });
            program.Add(new Invoke("ltd", "Fields", DispatchKind.PropertyGet, []) { Bind = "tdFields" });
            program.Add(new Invoke("tdFields", "Count", DispatchKind.PropertyGet, []));
            program.Add(new Release("tdFields"));
            program.Add(new Invoke("ltd", "Indexes", DispatchKind.PropertyGet, []) { Bind = "tdIndexes" });
            program.Add(new Invoke("tdIndexes", "Count", DispatchKind.PropertyGet, []));
            program.Add(new Release("tdIndexes"));
            program.Add(new Release("ltd"));
        }

        program.Add(new Invoke("db", "QueryDefs", DispatchKind.PropertyGet, []) { Bind = "qdfs" });
        program.Add(new Invoke("qdfs", "Count", DispatchKind.PropertyGet, []));
        program.Add(new ForEachItem("qdfs", "qd", 512,
        [
            new Invoke("qd", "Name", DispatchKind.PropertyGet, []),
            new Invoke("qd", "SQL", DispatchKind.PropertyGet, []),
        ]));

        // Exercise data pages via a lightweight forward-only Recordset open + EOF check on local user tables.
        foreach (string tableName in (userTableNames ?? []).Take(MaxForwardOnlyReadTables))
        {
            program.Add(new Invoke("db", "OpenRecordset", DispatchKind.Method, [new BstrArg(tableName), new I4Arg(8)]) { Bind = "rs" });
            program.Add(new Invoke("rs", "EOF", DispatchKind.PropertyGet, []));
            program.Add(new Invoke("rs", "Close", DispatchKind.Method, []));
            program.Add(new Release("rs"));
        }

        program.Add(new Invoke("db", "Close", DispatchKind.Method, []));
        program.Add(new Release("qdfs"));
        program.Add(new Release("tdfs"));
        program.Add(new Release("db"));
        program.Add(new Release("eng"));

        return new()
        {
            Probe = "verify-ace/" + artifact.CaseId,
            BookRefs = ["T-COMPACT-1"],
            Description = $"ACE 16 read-only opener audit for {artifact.CaseId} ({artifact.Role}, {artifact.Sha256[..Math.Min(12, artifact.Sha256.Length)]})",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 1033,
            ObservationRecipe = ["clearErrorInfoBefore", "excepinfo", "deferredFill", "errorInfo"],
            Inputs = [input],
            Program = program,
        };
    }

    internal static AceProbeResult EvaluateCapture(CaptureManifest manifest, Capture? capture)
    {
        if (!manifest.IsComplete || capture is null)
        {
            string problem = manifest.Problems.Count > 0 ? string.Join("; ", manifest.Problems) : manifest.Execution;
            return new AceProbeResult(false, null, $"incomplete ACE probe ({manifest.Execution}): {problem}");
        }
        if (manifest.Artifacts.Any(a => a.Kind == "changed-input"))
        {
            return new AceProbeResult(false, null, "input file bytes changed during read-only OpenDatabase");
        }
        foreach (CreateEvent create in capture.Events.OfType<CreateEvent>())
        {
            if (IsFailureHresult(create.ClsidFromProgIdHresult) || IsFailureHresult(create.CoCreateInstanceHresult) || create.Bind is null)
            {
                string hr = create.CoCreateInstanceHresult ?? create.ClsidFromProgIdHresult;
                return new AceProbeResult(false, null, $"CreateObject {create.ProgId} failed ({hr})");
            }
        }
        foreach (InvokeEvent invoke in capture.Events.OfType<InvokeEvent>())
        {
            if (IsFailureHresult(invoke.GetIdsOfNamesHresult) || invoke.InvokeHresult is null || IsFailureHresult(invoke.InvokeHresult))
            {
                string hr = invoke.ExcepInfo?.Scode ?? invoke.InvokeHresult ?? invoke.GetIdsOfNamesHresult;
                string desc = !string.IsNullOrEmpty(invoke.ExcepInfo?.Description?.Text)
                    ? invoke.ExcepInfo.Description.Text!
                    : !string.IsNullOrEmpty(invoke.ErrorInfo?.Description?.Text)
                        ? invoke.ErrorInfo.Description.Text!
                        : "(no description)";
                return new AceProbeResult(false, null, $"{invoke.Target}.{invoke.Member} failed ({hr}): {desc}");
            }
        }
        if (capture.Events.OfType<SkippedEvent>().FirstOrDefault() is { } skipped)
        {
            return new AceProbeResult(false, null, $"skipped step at {skipped.ProgramPath}: {skipped.Reason}");
        }
        if (capture.Execution != Execution.ReturnedSuccess)
        {
            return new AceProbeResult(false, null, $"unexpected execution '{capture.Execution}'");
        }

        string? tableCount = capture.Events.OfType<InvokeEvent>().FirstOrDefault(e => e.Target == "tdfs" && e.Member == "Count")?.Result?.Integer;
        string? queryCount = capture.Events.OfType<InvokeEvent>().FirstOrDefault(e => e.Target == "qdfs" && e.Member == "Count")?.Result?.Integer;
        return new AceProbeResult(true, $"TableDefs.Count={tableCount ?? "?"}, QueryDefs.Count={queryCount ?? "?"}", null);
    }

    private static bool IsFailureHresult(string? hr) =>
        hr is { Length: >= 3 }
        && hr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        && hr[2] is >= '8' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private static bool IsGeneratedComplexFlatTableName(string tableName)
    {
        if (tableName.Length <= 35 || tableName.Length > 64 || !tableName.StartsWith("f_", StringComparison.Ordinal) || tableName[34] != '_')
        {
            return false;
        }
        for (int i = 2; i < 34; i++)
        {
            if (!Uri.IsHexDigit(tableName[i]))
            {
                return false;
            }
        }
        return true;
    }
}
