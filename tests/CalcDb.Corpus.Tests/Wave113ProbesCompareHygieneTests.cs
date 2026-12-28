using System.Diagnostics;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Probes;
using Xunit;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// W-01 / R-ORACLE-1 / R-CRASH-1 (docs/work/landing-check.md): automated guards for wide compare-set
/// completeness, <c>calcdb-probes</c> CLI verb/card/validation/orphan hygiene, and deterministic build settings.
/// </summary>
public sealed class Wave113ProbesCompareHygieneTests
{
    private static readonly HashSet<string> ExcludedByConstructionFolders = new(StringComparer.Ordinal)
    {
        "r-access-host",
        "r-access-dialog",
        "r-access-udf-context",
        "r-access-reopen-preservation",
        "r-crash-1-midcall",
        "r-txn-flush",
        "r-odbc-1-dm",
        "r-oledb-1-native",
        "r-act-real-clients",
        "r-lock-mixed-engine",
        "r-crash-order-payload",
        "r-oleaut-locale-corpus",
    };

    [Fact]
    public void Compare_set_wide_covers_every_evidenced_probe_folder_outside_excluded_by_construction()
    {
        string repo = RepoRoot();
        string probesRoot = Path.Combine(repo, "probes");
        string evidenceRoot = Path.Combine(repo, "evidence");

        CompareSet.Definition def = EvidenceJson.Read<CompareSet.Definition>(
            Path.Combine(probesRoot, "compare-set-wide.json"));

        var wideSet = new HashSet<string>(def.Folders, StringComparer.Ordinal);
        Assert.Equal(def.Folders.Count, wideSet.Count);

        foreach (string folder in def.Folders)
        {
            string probeFolder = Path.Combine(probesRoot, folder);
            Assert.True(Directory.Exists(probeFolder), $"compare-set-wide.json folder probes/{folder} does not exist.");
            Assert.True(
                Directory.EnumerateFiles(probeFolder, "*.question.json", SearchOption.TopDirectoryOnly).Any(),
                $"compare-set-wide.json folder probes/{folder} has no .question.json files.");
            Assert.DoesNotContain(folder, ExcludedByConstructionFolders);
        }

        // Every probe folder with sealed evidence records must either be listed in compare-set-wide.json
        // or belong to the explicit 4-folder excluded-by-construction set.
        var missingFromWide = new List<string>();
        foreach (string probeFolder in Directory.EnumerateDirectories(probesRoot).OrderBy(p => p, StringComparer.Ordinal))
        {
            string folder = Path.GetFileName(probeFolder);
            string evidenceFolder = Path.Combine(evidenceRoot, folder);
            bool hasSealedEvidence = Directory.Exists(evidenceFolder)
                && Directory.EnumerateFiles(evidenceFolder, "*.json", SearchOption.AllDirectories).Any();
            if (!hasSealedEvidence)
            {
                continue;
            }
            if (!wideSet.Contains(folder) && !ExcludedByConstructionFolders.Contains(folder))
            {
                missingFromWide.Add(folder);
            }
        }
        Assert.True(
            missingFromWide.Count == 0,
            "Probe folders with sealed evidence missing from probes/compare-set-wide.json: " + string.Join(", ", missingFromWide));

        // Explicitly confirm the three landed probe folders restored to compare-set-wide.json.
        (string Folder, int ExpectedCount)[] restored =
        [
            ("r-q55-cat-pct", 14),
            ("r-q56-dao-ddl-props", 12),
            ("r-q57-ready-gate", 10),
        ];
        foreach ((string folder, int expectedCount) in restored)
        {
            Assert.Contains(folder, wideSet);
            int probeCount = Directory.EnumerateFiles(Path.Combine(probesRoot, folder), "*.question.json", SearchOption.TopDirectoryOnly).Count();
            int evidenceCount = Directory.EnumerateFiles(Path.Combine(evidenceRoot, folder), "*.json", SearchOption.AllDirectories).Count();
            Assert.Equal(expectedCount, probeCount);
            Assert.Equal(expectedCount, evidenceCount);
        }

        // Phase B Batch 5A keep-pages recapture folder for mutating r-ado-1b probes.
        Assert.Contains("r-ado-1b-keep", wideSet);
        Assert.Equal(22, Directory.EnumerateFiles(Path.Combine(probesRoot, "r-ado-1b-keep"), "*.question.json", SearchOption.TopDirectoryOnly).Count());
        Assert.Equal(22, Directory.EnumerateFiles(Path.Combine(evidenceRoot, "r-ado-1b-keep"), "*.json", SearchOption.AllDirectories).Count());
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("check")]
    [InlineData("--unknown")]
    [InlineData("--card")]
    public void ProbeGenerator_rejects_unknown_verbs_without_mutating_probes(string verb)
    {
        using var temp = new TempDir();
        string probesDir = Path.Combine(temp.Path, "probes");
        string cardDir = Path.Combine(probesDir, "r-sample");
        Directory.CreateDirectory(cardDir);
        string sentinel = Path.Combine(cardDir, "keep.question.json");
        File.WriteAllText(sentinel, "{\"sentinel\":true}");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exit = ProbeGenerator.Run(
            [verb],
            probesDir,
            Path.Combine(temp.Path, "evidence"),
            [ValidProbe("r-sample", "p1")],
            stdout,
            stderr);

        Assert.Equal(2, exit);
        Assert.Contains("unknown command", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("usage:", stderr.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(sentinel));
        Assert.False(File.Exists(Path.Combine(cardDir, "p1.question.json")));
    }

    [Fact]
    public void ProbeGenerator_help_and_invalid_options_behave_cleanly_without_mutating_probes()
    {
        using var temp = new TempDir();
        string probesDir = Path.Combine(temp.Path, "probes");
        Directory.CreateDirectory(probesDir);

        string[][] helpArgLists =
        [
            ["--help"],
            ["-h"],
            ["generate", "--help"],
            ["list", "-h"],
        ];
        foreach (string[] helpArgs in helpArgLists)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = ProbeGenerator.Run(
                helpArgs,
                probesDir,
                Path.Combine(temp.Path, "evidence"),
                [ValidProbe("r-sample", "p1")],
                stdout,
                stderr);

            Assert.Equal(0, exit);
            Assert.Contains("usage:", stdout.ToString(), StringComparison.Ordinal);
            Assert.Equal(string.Empty, stderr.ToString());
            Assert.False(Directory.Exists(Path.Combine(probesDir, "r-sample")));
        }

        string[][] badArgLists =
        [
            ["generate", "--card"],
            ["generate", "--card", "--other"],
            ["generate", "--unknown"],
            ["generate", "--card", "a", "--card", "b"],
            ["--help", "extra"],
            ["generate", "--help", "--card", "a"],
            ["generate", "--help", "--unknown"],
            ["generate", "--card", "a", "--help"],
            ["list", "-h", "extra"],
        ];
        foreach (string[] badArgs in badArgLists)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = ProbeGenerator.Run(
                badArgs,
                probesDir,
                Path.Combine(temp.Path, "evidence"),
                [ValidProbe("r-sample", "p1")],
                stdout,
                stderr);

            Assert.Equal(2, exit);
            Assert.Contains("usage:", stderr.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(probesDir, "r-sample")));
        }
    }

    [Theory]
    [InlineData("generate")]
    [InlineData("list")]
    public void ProbeGenerator_unknown_card_returns_nonzero_with_error(string command)
    {
        using var temp = new TempDir();
        string probesDir = Path.Combine(temp.Path, "probes");
        Directory.CreateDirectory(probesDir);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exit = ProbeGenerator.Run(
            [command, "--card", "r-nonexistent-card"],
            probesDir,
            Path.Combine(temp.Path, "evidence"),
            [ValidProbe("r-sample", "p1")],
            stdout,
            stderr);

        Assert.Equal(2, exit);
        Assert.Contains("r-nonexistent-card", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("0 probes", stderr.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(probesDir, "r-sample")));
    }

    [Fact]
    public void ProbeGenerator_validation_refusal_withdraws_stale_file_and_returns_nonzero()
    {
        using var temp = new TempDir();
        string probesDir = Path.Combine(temp.Path, "probes");
        string cardDir = Path.Combine(probesDir, "r-val");
        Directory.CreateDirectory(cardDir);

        string staleBad = Path.Combine(cardDir, "bad-probe.question.json");
        File.WriteAllText(staleBad, "{\"stale\":true}");

        Probe badProbe = new(
            "r-val",
            "bad-probe",
            ["W-01"],
            "Triggers Question.Validate failure via unbound input role",
            p => p.Call("eng", "OpenDatabase", A.In("unboundRole")));
        Probe goodProbe = ValidProbe("r-val", "good-probe");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exit = ProbeGenerator.Run(
            ["generate", "--card", "r-val"],
            probesDir,
            Path.Combine(temp.Path, "evidence"),
            [goodProbe, badProbe],
            stdout,
            stderr);

        Assert.Equal(1, exit);
        Assert.Contains("refused r-val/bad-probe", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("withdrew r-val/bad-probe", stdout.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(staleBad));
        Assert.True(File.Exists(Path.Combine(cardDir, "good-probe.question.json")));
    }

    [Fact]
    public void ProbeGenerator_orphan_cleanup_removes_unretained_orphans_only_in_generated_card()
    {
        using var temp = new TempDir();
        string probesDir = Path.Combine(temp.Path, "probes");
        string evidenceDir = Path.Combine(temp.Path, "evidence");
        string cardADir = Path.Combine(probesDir, "r-card-a");
        string cardBDir = Path.Combine(probesDir, "r-card-b");
        Directory.CreateDirectory(cardADir);
        Directory.CreateDirectory(cardBDir);

        // Metadata files in probes/ root that must never be touched.
        string fixturesJson = Path.Combine(probesDir, "fixtures.json");
        string compareSetJson = Path.Combine(probesDir, "compare-set.json");
        string compareSetWideJson = Path.Combine(probesDir, "compare-set-wide.json");
        File.WriteAllText(fixturesJson, "{}");
        File.WriteAllText(compareSetJson, "{}");
        File.WriteAllText(compareSetWideJson, "{}");

        // Inside generated card r-card-a:
        // - unretained orphan (no evidence) -> deleted
        // - retained probe (has sealed evidence json) -> preserved
        // - non-question sidecar -> preserved
        string orphanFile = Path.Combine(cardADir, "old-draft.question.json");
        string retainedFile = Path.Combine(cardADir, "retained-hand.question.json");
        string noteFile = Path.Combine(cardADir, "notes.txt");
        File.WriteAllText(orphanFile, "{\"orphan\":true}");
        File.WriteAllText(retainedFile, "{\"retained\":true}");
        File.WriteAllText(noteFile, "keep");

        string retainedEvidDir = Path.Combine(evidenceDir, "r-card-a", "retained-hand");
        Directory.CreateDirectory(retainedEvidDir);
        File.WriteAllText(Path.Combine(retainedEvidDir, "r-card-a-retained-hand.a1.json"), "{}");

        // Outside generated card r-card-a (belongs to r-card-b) -> preserved even without evidence.
        string otherCardFile = Path.Combine(cardBDir, "other-orphan.question.json");
        File.WriteAllText(otherCardFile, "{\"other\":true}");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exit = ProbeGenerator.Run(
            ["generate", "--card", "r-card-a"],
            probesDir,
            evidenceDir,
            [ValidProbe("r-card-a", "active"), ValidProbe("r-card-b", "b-active")],
            stdout,
            stderr);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains("removed orphan r-card-a/old-draft", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("1 orphaned removed", stdout.ToString(), StringComparison.Ordinal);

        Assert.True(File.Exists(Path.Combine(cardADir, "active.question.json")));
        Assert.False(File.Exists(orphanFile));
        Assert.True(File.Exists(retainedFile));
        Assert.True(File.Exists(noteFile));
        Assert.True(File.Exists(otherCardFile));
        Assert.True(File.Exists(fixturesJson));
        Assert.True(File.Exists(compareSetJson));
        Assert.True(File.Exists(compareSetWideJson));
    }

    [Fact]
    public void Calcdb_probes_cli_handles_help_unknown_verb_unknown_card_and_list_card()
    {
        string repo = RepoRoot();
        string dll = Path.Combine(AppContext.BaseDirectory, "calcdb-probes.dll");
        Assert.True(File.Exists(dll), $"Expected calcdb-probes.dll alongside test binary at {dll}");

        (int helpExit, string helpOut, string helpErr) = RunDotnet(dll, repo, "--help");
        Assert.Equal(0, helpExit);
        Assert.Contains("usage:", helpOut, StringComparison.Ordinal);
        Assert.Equal(string.Empty, helpErr);

        (int badVerbExit, _, string badVerbErr) = RunDotnet(dll, repo, "verify");
        Assert.Equal(2, badVerbExit);
        Assert.Contains("unknown command 'verify'", badVerbErr, StringComparison.Ordinal);

        (int badCardExit, _, string badCardErr) = RunDotnet(dll, repo, "list", "--card", "r-no-such-card-w113");
        Assert.Equal(2, badCardExit);
        Assert.Contains("matched 0 probes", badCardErr, StringComparison.Ordinal);

        (int listExit, string listOut, string listErr) = RunDotnet(dll, repo, "list", "--card", "r-cat-1");
        Assert.Equal(0, listExit);
        Assert.Contains("r-cat-1/", listOut, StringComparison.Ordinal);
        Assert.Equal(string.Empty, listErr);
    }

    [Fact]
    public void Deterministic_build_hygiene_pins_traceevent_and_scopes_source_state()
    {
        string repo = RepoRoot();

        string etwCsproj = File.ReadAllText(Path.Combine(repo, "tools", "CalcDb.EtwRecorder", "CalcDb.EtwRecorder.csproj"));
        Assert.Contains("Include=\"Microsoft.Diagnostics.Tracing.TraceEvent\" Version=\"3.1.30\"", etwCsproj, StringComparison.Ordinal);
        Assert.DoesNotContain("Version=\"3.1.*\"", etwCsproj, StringComparison.Ordinal);

        string buildProps = File.ReadAllText(Path.Combine(repo, "Directory.Build.props"));
        Assert.Contains(
            "-- src tests tools/CalcDb.Probes tools/CalcDb.EtwRecorder Directory.Build.props global.json CalcDb.slnx",
            buildProps,
            StringComparison.Ordinal);
        Assert.DoesNotContain("-- src tools tests", buildProps, StringComparison.Ordinal);
    }

    private static Probe ValidProbe(string card, string name) =>
        new(card, name, ["W-01"], $"Synthetic probe {card}/{name}", p => p.Create());

    private static (int ExitCode, string Stdout, string Stderr) RunDotnet(string dllPath, string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(dllPath);
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet process.");
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        string stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderrTask.GetAwaiter().GetResult());
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "calcdb-w113-probes-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of temp directory.
            }
        }
    }

    [Fact]
    public void ProbeGenerator_duplicate_probe_returns_exit_2_without_mutating_probes()
    {
        using var temp = new TempDir();
        string probesDir = Path.Combine(temp.Path, "probes");
        Directory.CreateDirectory(probesDir);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exit = ProbeGenerator.Run(
            ["generate", "--card", "r-dup"],
            probesDir,
            Path.Combine(temp.Path, "evidence"),
            [ValidProbe("r-dup", "same"), ValidProbe("r-dup", "same")],
            stdout,
            stderr);

        Assert.Equal(2, exit);
        Assert.Contains("duplicate probe r-dup/same", stderr.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(probesDir, "r-dup")));
    }
}
