using System.Globalization;
using CalcDb.Corpus;
using CalcDb.Evidence;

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
                Question question = BuildProbeQuestion(input, artifact);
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

    internal static Question BuildProbeQuestion(FixtureInput input, CandidateDbArtifact artifact) => new()
    {
        Probe = "verify-ace/" + artifact.CaseId,
        BookRefs = ["T-COMPACT-1"],
        Description = $"ACE 16 read-only opener audit for {artifact.CaseId} ({artifact.Role}, {artifact.Sha256[..Math.Min(12, artifact.Sha256.Length)]})",
        CallerSurface = "native-idispatch/x64",
        InvokeLcid = 1033,
        ObservationRecipe = ["clearErrorInfoBefore", "excepinfo", "deferredFill", "errorInfo"],
        Inputs = [input],
        Program =
        [
            new CreateObject("DAO.DBEngine.120", "eng"),
            new Invoke("eng", "OpenDatabase", DispatchKind.Method, [new InputPathArg("db"), new BoolArg(false), new BoolArg(true), new BstrArg("")]) { Bind = "db" },
            new Invoke("db", "TableDefs", DispatchKind.PropertyGet, []) { Bind = "tdfs" },
            new Invoke("tdfs", "Count", DispatchKind.PropertyGet, []),
            new ForEachItem("tdfs", "td", 512, [new Invoke("td", "Name", DispatchKind.PropertyGet, [])]),
            new Invoke("db", "QueryDefs", DispatchKind.PropertyGet, []) { Bind = "qdfs" },
            new Invoke("qdfs", "Count", DispatchKind.PropertyGet, []),
            new Invoke("db", "Close", DispatchKind.Method, []),
            new Release("qdfs"),
            new Release("tdfs"),
            new Release("db"),
            new Release("eng"),
        ],
    };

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
}
