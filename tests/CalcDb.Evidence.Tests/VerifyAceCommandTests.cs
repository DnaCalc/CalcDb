using CalcDb.Corpus;
using CalcDb.Oracle.Runner;

namespace CalcDb.Evidence.Tests;

/// <summary>
/// Unit tests for <see cref="VerifyAceCommand"/> candidate artifact collection, deduplication, round-robin folder
/// sampling, ACE probe construction/evaluation, and <see cref="Program.NeedsRerunForMissingObservedDbSnapshots"/>.
/// </summary>
public sealed class VerifyAceCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-verify-ace-tests-" + Guid.NewGuid().ToString("N"));

    public VerifyAceCommandTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void SampleCandidateArtifacts_deduplicates_by_sha256_and_distributes_across_folders()
    {
        static VerifyAceCommand.CandidateDbArtifact Art(string folder, string caseId, string role, string sha) =>
            new(folder, caseId, caseId + ".a1", role, role.StartsWith("output:", StringComparison.Ordinal) ? "output-file" : "observed-db-snapshot",
                "artifacts/" + role.Replace(':', '_'), sha, 4096, @"C:\fake\" + sha);

        string sharedSha = new('a', 64);
        VerifyAceCommand.CandidateDbArtifact[] candidates =
        [
            Art("f-b", "f-b/q1", "observed:1:mid:a.accdb", sharedSha),
            Art("f-a", "f-a/q1", "output:a.accdb", sharedSha),
            Art("f-a", "f-a/q2", "output:a2.accdb", new('b', 64)),
            Art("f-a", "f-a/q3", "output:a3.accdb", new('c', 64)),
            Art("f-b", "f-b/q2", "output:b2.accdb", new('d', 64)),
            Art("f-c", "f-c/q1", "observed:2:open:c1.mdb", new('e', 64)),
            Art("f-c", "f-c/q2", "output:c2.accdb", new('f', 64)),
        ];

        // Limit 4 should deduplicate sharedSha (keeping f-a/q1 output) and sample round-robin across f-a, f-b, f-c.
        IReadOnlyList<VerifyAceCommand.CandidateDbArtifact> sampled = VerifyAceCommand.SampleCandidateArtifacts(candidates, limit: 4);
        Assert.Equal(4, sampled.Count);
        Assert.Equal(4, sampled.Select(s => s.Sha256).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        // Round 1 picks 1 from each folder (f-a, f-b, f-c); round 2 picks 2nd from f-a.
        Assert.Equal(["f-a", "f-b", "f-c", "f-a"], sampled.Select(s => s.Folder));
        Assert.Equal("f-c/q2", sampled[2].CaseId); // output:* prioritized over observed:* within f-c

        // Limit 0 returns all deduplicated artifacts (6 unique hashes out of 7 entries).
        IReadOnlyList<VerifyAceCommand.CandidateDbArtifact> all = VerifyAceCommand.SampleCandidateArtifacts(candidates, limit: 0);
        Assert.Equal(6, all.Count);
    }

    [Fact]
    public void CollectCandidateArtifacts_reads_eligible_db_artifacts_from_store_and_ignores_locks_and_non_dbs()
    {
        var store = new JobStore(_root);
        const string moduleSha = "1111222233334444555566667777888899990000aaaabbbbccccddddeeeeffff";
        DateTimeOffset runAt = new(2026, 12, 4, 3, 30, 0, TimeSpan.Zero);

        string token = "f-ddl.q1.0123456789.calcdb";
        string attemptId = token + ".a1";
        File.WriteAllText(Path.Combine(store.Root, "jobs", token + ".json"),
            $$"""
            {
              "schema": "calcdb.job/1",
              "token": "{{token}}",
              "questionKey": "qk1-01234567890000000000000000000000000000000000000000000000000000",
              "requestedEnvironment": "windows-x64-calcdb-local",
              "acceptedUtc": "{{runAt.AddSeconds(-10):O}}",
              "state": "complete",
              "attempts": ["{{attemptId}}"]
            }
            """);

        string attemptDir = store.AttemptDirectory(attemptId);
        Directory.CreateDirectory(Path.Combine(attemptDir, "artifacts"));
        File.WriteAllText(Path.Combine(attemptDir, "attempt.json"),
            $$"""
            {
              "schema": "calcdb.attempt/1",
              "attemptId": "{{attemptId}}",
              "token": "{{token}}",
              "questionKey": "qk1-01234567890000000000000000000000000000000000000000000000000000",
              "workerGeneration": 1,
              "toolingRevision": "test",
              "bookRevision": "book-v1.1",
              "preparedUtc": "{{runAt.AddSeconds(-5):O}}",
              "implementation": { "name": "calcdb", "deploymentDirectory": "C:\\fake", "moduleSha256": "{{moduleSha}}" }
            }
            """);

        File.WriteAllBytes(Path.Combine(attemptDir, "artifacts", "obs.accdb"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(attemptDir, "artifacts", "out.mdb"), [4, 5, 6]);
        File.WriteAllBytes(Path.Combine(attemptDir, "artifacts", "changed.accdb"), [11, 12, 13]);
        File.WriteAllBytes(Path.Combine(attemptDir, "artifacts", "sibling.mdb"), [14, 15, 16]);
        File.WriteAllBytes(Path.Combine(attemptDir, "artifacts", "lock.laccdb"), [7, 8]);
        File.WriteAllBytes(Path.Combine(attemptDir, "artifacts", "trace.txt"), [9, 10]);

        var manifest = new CaptureManifest
        {
            AttemptId = attemptId,
            Token = token,
            QuestionKey = "qk1-01234567890000000000000000000000000000000000000000000000000000",
            WorkerGeneration = 1,
            Execution = Execution.ReturnedSuccess,
            Capture = "Complete",
            Problems = [],
            Artifacts =
            [
                new ArtifactRef("observed:2:mid:obs.accdb", "observed-db-snapshot", "artifacts/obs.accdb", 3, new('1', 64)),
                new ArtifactRef("output:out.mdb", "output-file", "artifacts/out.mdb", 3, new('2', 64)),
                new ArtifactRef("input-final:changed.accdb", "changed-input", "artifacts/changed.accdb", 3, new('5', 64)),
                new ArtifactRef("input-sibling:sibling.mdb", "new-file-beside-input", "artifacts/sibling.mdb", 3, new('6', 64)),
                new ArtifactRef("lockfile:mid:lock.laccdb", "lock-file", "artifacts/lock.laccdb", 2, new('3', 64)),
                new ArtifactRef("etw:status", "etw-status", "artifacts/trace.txt", 2, new('4', 64)),
            ],
            Owner = new OwnerReport { Ownership = "test" },
            SealedUtc = runAt,
        };
        EvidenceJson.TryCreateNew(Path.Combine(attemptDir, "manifest.json"), manifest);

        var run = new CompareSet.Run("r1", CallTraceComparison.StructuralRule.Key, moduleSha, "src", runAt,
            [new("f-ddl", "f-ddl/q1", nameof(ComparisonStatus.Mismatched), 1, CompareSet.ValidStandaloneStop, "first")]);

        IReadOnlyList<VerifyAceCommand.CandidateDbArtifact> found = VerifyAceCommand.CollectCandidateArtifacts(store, run);
        Assert.Equal(4, found.Count);
        Assert.Contains(found, f => f.Role == "observed:2:mid:obs.accdb" && f.Kind == "observed-db-snapshot");
        Assert.Contains(found, f => f.Role == "output:out.mdb" && f.Kind == "output-file");
        Assert.Contains(found, f => f.Role == "input-final:changed.accdb" && f.Kind == "changed-input");
        Assert.Contains(found, f => f.Role == "input-sibling:sibling.mdb" && f.Kind == "new-file-beside-input");

        // Sampling limit 3 should prioritize final artifacts (changed-input, new-file-beside-input, output-file) ahead of observed-db-snapshot.
        IReadOnlyList<VerifyAceCommand.CandidateDbArtifact> top3 = VerifyAceCommand.SampleCandidateArtifacts(found, limit: 3);
        Assert.Equal(3, top3.Count);
        Assert.DoesNotContain(top3, f => f.Kind == "observed-db-snapshot");
    }

    [Fact]
    public void BuildProbeQuestion_and_EvaluateCapture_enforce_readonly_ace_probe_contract()
    {
        var input = new FixtureInput("db", "out.accdb", new('a', 64), 4096);
        var artifact = new VerifyAceCommand.CandidateDbArtifact("f-ddl", "f-ddl/q1", "a1", "output:out.accdb", "output-file", "artifacts/out.accdb", new('a', 64), 4096, @"C:\fake\out.accdb");
        Question q = VerifyAceCommand.BuildProbeQuestion(input, artifact);
        q.Validate();
        Assert.Contains("T-COMPACT-1", q.BookRefs);
        Invoke open = Assert.IsType<Invoke>(q.Program[1]);
        Assert.Equal("OpenDatabase", open.Member);
        Assert.Equal([new InputPathArg("db"), new BoolArg(false), new BoolArg(true), new BstrArg("")], open.Args);

        var env = (EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt));
        var okManifest = new CaptureManifest
        {
            AttemptId = "v1.a1",
            Token = "v1",
            QuestionKey = q.Key(),
            WorkerGeneration = 1,
            Execution = Execution.ReturnedSuccess,
            Capture = "Complete",
            Problems = [],
            Artifacts = [],
            Owner = new OwnerReport { Ownership = "test" },
            SealedUtc = DateTimeOffset.UtcNow,
        };
        var okCapture = new Capture
        {
            AttemptId = "v1.a1",
            WorkerGeneration = 1,
            QuestionKey = q.Key(),
            Environment = env,
            Events =
            [
                new CreateEvent { Seq = 1, ProgramPath = "0", ProgId = "DAO.DBEngine.120", ClsidFromProgIdHresult = "0x00000000", CoCreateInstanceHresult = "0x00000000", Bind = "eng", Registration = new RegistrationView("HKCR (read-only)") },
                new InvokeEvent { Seq = 2, ProgramPath = "1", Target = "eng", Member = "OpenDatabase", Flags = 1, Args = [], GetIdsOfNamesHresult = "0x00000000", InvokeHresult = "0x00000000", Bind = "db" },
                new InvokeEvent { Seq = 3, ProgramPath = "3", Target = "tdfs", Member = "Count", Flags = 2, Args = [], GetIdsOfNamesHresult = "0x00000000", InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 3, Integer = "7" } },
                new InvokeEvent { Seq = 4, ProgramPath = "6", Target = "qdfs", Member = "Count", Flags = 2, Args = [], GetIdsOfNamesHresult = "0x00000000", InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 3, Integer = "2" } },
            ],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };

        VerifyAceCommand.AceProbeResult ok = VerifyAceCommand.EvaluateCapture(okManifest, okCapture);
        Assert.True(ok.OpenedCleanly);
        Assert.Equal("TableDefs.Count=7, QueryDefs.Count=2", ok.Summary);

        var failCapture = okCapture with
        {
            Execution = Execution.ReturnedFailure,
            Events =
            [
                new CreateEvent { Seq = 1, ProgramPath = "0", ProgId = "DAO.DBEngine.120", ClsidFromProgIdHresult = "0x00000000", CoCreateInstanceHresult = "0x00000000", Bind = "eng", Registration = new RegistrationView("HKCR (read-only)") },
                new InvokeEvent
                {
                    Seq = 2, ProgramPath = "1", Target = "eng", Member = "OpenDatabase", Flags = 1, Args = [],
                    GetIdsOfNamesHresult = "0x00000000", InvokeHresult = "0x80020009",
                    ExcepInfo = new ExcepInfoObservation { WCode = 0, HelpContext = 0, DeferredFillPresent = false, Scode = "0x800A0D0F", Description = new CapturedValue { Vt = 8, Text = "Unrecognized database format." } },
                },
            ],
        };
        VerifyAceCommand.AceProbeResult fail = VerifyAceCommand.EvaluateCapture(okManifest with { Execution = Execution.ReturnedFailure }, failCapture);
        Assert.False(fail.OpenedCleanly);
        Assert.Contains("0x800A0D0F", fail.ErrorDetail, StringComparison.Ordinal);
        Assert.Contains("Unrecognized database format.", fail.ErrorDetail, StringComparison.Ordinal);
    }

    [Fact]
    public void NeedsRerunForMissingObservedDbSnapshots_detects_missing_mid_session_snapshot_and_clears_when_present()
    {
        string storeRoot = Path.Combine(_root, "store-obs");
        string retainedDir = Path.Combine(_root, "retained");
        Directory.CreateDirectory(retainedDir);
        var store = new JobStore(storeRoot);
        var retained = new ArtifactStore(retainedDir, Path.Combine(storeRoot, "cas"));

        const string attemptId = "obs-reuse.a1";
        string attemptDir = store.AttemptDirectory(attemptId);
        Directory.CreateDirectory(Path.Combine(attemptDir, "artifacts"));

        string obsSha = new('b', 64);
        string obsRel = "artifacts/observed_2_mid_work.accdb";
        File.WriteAllText(Path.Combine(attemptDir, "capture.json"),
            $$"""
            {
              "schema": "calcdb.capture/1",
              "attemptId": "{{attemptId}}",
              "workerGeneration": 1,
              "questionKey": "qk1-0000000000000000000000000000000000000000000000000000000000000000",
              "events": [
                {
                  "event": "files",
                  "seq": 2,
                  "programPath": "1",
                  "label": "mid",
                  "files": [
                    { "relativePath": "work/work.accdb", "length": 4096, "sha256": "{{obsSha}}" }
                  ]
                }
              ],
              "artifacts": [],
              "execution": "ReturnedSuccess",
              "captureErrors": []
            }
            """);

        var manifestWithoutSnapshot = new CaptureManifest
        {
            AttemptId = attemptId,
            Token = "obs-reuse",
            QuestionKey = "qk1-0000000000000000000000000000000000000000000000000000000000000000",
            WorkerGeneration = 1,
            Execution = Execution.ReturnedSuccess,
            Capture = "Complete",
            Problems = [],
            Artifacts = [],
            Owner = new OwnerReport { Ownership = "test" },
            SealedUtc = DateTimeOffset.UtcNow,
        };

        Assert.True(Program.NeedsRerunForMissingObservedDbSnapshots(store, retained, manifestWithoutSnapshot));

        // Once the observed-db-snapshot artifact exists on disk and in manifest.Artifacts, reuse is allowed.
        File.WriteAllBytes(Path.Combine(attemptDir, obsRel), [1, 2, 3, 4]);
        var manifestWithSnapshot = manifestWithoutSnapshot with
        {
            Artifacts = [new ArtifactRef("observed:2:mid:work.accdb", "observed-db-snapshot", obsRel, 4, obsSha)],
        };
        Assert.False(Program.NeedsRerunForMissingObservedDbSnapshots(store, retained, manifestWithSnapshot));
    }
}
