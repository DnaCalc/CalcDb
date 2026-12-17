using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using CalcDb.Corpus;
using CalcDb.Oracle.Runner;

namespace CalcDb.Evidence.Tests;

/// <summary>
/// Wave 125 Track 2 Bundle 2 regression tests (<c>BUG-CRB-127</c>):
/// <list type="bullet">
///   <item><c>CalcDb.Evidence.Index</c> indexing of <see cref="EvidenceRecord.ParticipantCaptures"/> with a
///     <c>Participant</c> column and primary key member on <c>ErrorChannels</c> and <c>ModuleObservations</c>.</item>
///   <item><see cref="Program.CompareWithOracle"/> peer-participant comparison (catching peer call divergence,
///     peer native-DLL provenance violations, missing candidate peer captures, and unexpected extra peer captures).</item>
///   <item><see cref="PooledRun.AskOne"/> liveness check before <c>prepare(token)</c> so worker launch failures or
///     exited/unresponsive idle workers never create attempt directories or burn job tokens as <c>NotStarted</c>.</item>
///   <item><c>--isolation fresh-worker</c> zero-prehistory retention routing (<see cref="Program.BrokerRetentionPath"/>),
///     <see cref="OracleBroker"/> cache eligibility, and <see cref="Program.OracleRecord"/> acceptance.</item>
/// </list>
/// </summary>
public sealed class Wave125EvidencePoolIndexSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-w125-evid-" + Guid.NewGuid().ToString("N"));
    private static Assembly? s_indexAssembly;

    public Wave125EvidencePoolIndexSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string FindRepoRoot()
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

    private static Assembly LoadEvidenceIndexAssembly()
    {
        if (s_indexAssembly is not null)
        {
            return s_indexAssembly;
        }
        string baseDir = AppContext.BaseDirectory;
        string config = new DirectoryInfo(baseDir).Parent?.Name ?? "Debug";
        string binRoot = Path.Combine(FindRepoRoot(), "src", "CalcDb.Evidence.Index", "bin", config);
        string dllPath = Directory.EnumerateFiles(binRoot, "calcdb-evidence-index.dll", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .First();
        s_indexAssembly = Assembly.LoadFrom(dllPath);
        return s_indexAssembly;
    }

    // -------------------------------------------------------------------------
    // 1. CalcDb.Evidence.Index ParticipantCaptures indexing
    // -------------------------------------------------------------------------

    [Fact]
    public void EvidenceIndex_Derive_indexes_primary_and_peer_ParticipantCaptures_with_Participant_column_and_key()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly indexAsm = LoadEvidenceIndexAssembly();
        Type programType = indexAsm.GetType("CalcDb.Evidence.Index.Program", throwOnError: true)!;
        MethodInfo deriveMethod = programType.GetMethod("Derive", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        string repoDir = Path.Combine(_root, "idx-repo");
        string evidenceDir = Path.Combine(repoDir, "evidence", "r-lock-peer");
        Directory.CreateDirectory(evidenceDir);

        string json = """
            {
              "recordId": "r-lock-peer.lock-conflict.a1",
              "probe": "r-lock-peer/lock-conflict",
              "bookRefs": ["R-LOCK-1"],
              "description": "peer COM error 3218 and module observation",
              "questionKey": "qk1-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "token": "tok-peer-1",
              "manifest": { "execution": "ReturnedSuccess", "capture": "Complete", "problems": [] },
              "question": { "callerSurface": "native-idispatch/x64" },
              "artifacts": [],
              "capture": {
                "participant": "a",
                "environment": { "toolingRevision": "rev-1", "bookRevision": "book-v1.1" },
                "events": [
                  {
                    "event": "invoke",
                    "seq": 1,
                    "excepInfo": {
                      "scode": "0x800A0C74",
                      "source": { "text": "DAO.Recordset" },
                      "description": { "text": "Could not update; currently locked by another session." },
                      "helpContext": 5003188
                    }
                  },
                  {
                    "event": "modules",
                    "seq": 2,
                    "label": "a-loaded",
                    "complete": true,
                    "deliberate": false,
                    "identities": [{ "path": "C:\\ace\\ACEDAO.DLL", "fileVersionNumber": "16.0", "sha256": "aaaa" }]
                  }
                ]
              },
              "participantCaptures": {
                "A": {
                  "participant": "A",
                  "environment": { "toolingRevision": "rev-1", "bookRevision": "book-v1.1" },
                  "events": [
                    {
                      "event": "invoke",
                      "seq": 1,
                      "excepInfo": {
                        "scode": "0x800A0C74",
                        "source": { "text": "DAO.Recordset" },
                        "description": { "text": "Duplicate case-variant primary must be skipped." },
                        "helpContext": 5003188
                      }
                    }
                  ]
                },
                "b": {
                  "participant": "b",
                  "environment": { "toolingRevision": "rev-1", "bookRevision": "book-v1.1" },
                  "events": [
                    {
                      "event": "invoke",
                      "seq": 1,
                      "excepInfo": {
                        "scode": "0x800A0C92",
                        "source": { "text": "DAO.Recordset" },
                        "description": { "text": "Could not update; currently locked." },
                        "helpContext": 5003218
                      },
                      "errorInfo": {
                        "present": true,
                        "getErrorInfoHresult": "0x00000000",
                        "source": { "text": "DAO.Recordset" },
                        "description": { "text": "Could not update; currently locked." },
                        "helpContext": 5003218
                      }
                    },
                    {
                      "event": "modules",
                      "seq": 2,
                      "label": "b-loaded",
                      "complete": true,
                      "deliberate": false,
                      "identities": [{ "path": "C:\\ace\\ACEDAO.DLL", "fileVersionNumber": "16.0", "sha256": "aaaa" }]
                    }
                  ]
                }
              }
            }
            """;
        File.WriteAllText(Path.Combine(evidenceDir, "rec.json"), json, new UTF8Encoding(false));

        var tables = ((System.Collections.IEnumerable)deriveMethod.Invoke(null, [evidenceDir, repoDir])!).Cast<object>().ToList();
        object errorsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "ErrorChannels");
        object obsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "ModuleObservations");
        object setsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "ModuleSets");

        var errKeys = (IReadOnlyList<string>)errorsTable.GetType().GetProperty("Key")!.GetValue(errorsTable)!;
        var obsKeys = (IReadOnlyList<string>)obsTable.GetType().GetProperty("Key")!.GetValue(obsTable)!;
        Assert.Contains("Participant", errKeys);
        Assert.Contains("Participant", obsKeys);

        var errRows = (List<object?[]>)errorsTable.GetType().GetProperty("Rows")!.GetValue(errorsTable)!;
        Assert.Equal(3, errRows.Count);
        Assert.Contains(errRows, r => (string?)r[7] == "a" && (string?)r[3] == "0x800A0C74");
        Assert.Contains(errRows, r => (string?)r[7] == "b" && (string?)r[2] == "excepinfo" && (string?)r[3] == "0x800A0C92");
        Assert.Contains(errRows, r => (string?)r[7] == "b" && (string?)r[2] == "errorInfo" && (string?)r[5] == "Could not update; currently locked.");

        var obsRows = (List<object?[]>)obsTable.GetType().GetProperty("Rows")!.GetValue(obsTable)!;
        Assert.Equal(2, obsRows.Count);
        Assert.Contains(obsRows, r => (string?)r[5] == "a" && (string?)r[2] == "a-loaded");
        Assert.Contains(obsRows, r => (string?)r[5] == "b" && (string?)r[2] == "b-loaded");

        // Shared module set is deduplicated across participants "a" and "b".
        var setRows = (List<object?[]>)setsTable.GetType().GetProperty("Rows")!.GetValue(setsTable)!;
        Assert.Single(setRows);
    }

    // -------------------------------------------------------------------------
    // 2. CompareWithOracle peer-participant comparison
    // -------------------------------------------------------------------------

    private static Capture MakePeerCapture(string attemptId, string questionKey, string participant, bool candidate, string[] modules, string invokeHr, string member = "Edit")
    {
        EnvironmentReceipt env = SealerTests.TestEnvironment() with
        {
            AttemptDirectory = @"C:\runs\" + attemptId,
            Implementation = candidate ? "calcdb" : null,
        };
        return new Capture
        {
            AttemptId = attemptId,
            Participant = participant,
            WorkerGeneration = 1,
            QuestionKey = questionKey,
            Environment = env,
            Events =
            [
                new ModulesEvent { Seq = 0, ProgramPath = "0", Label = "m", Complete = true, BytesNeeded = 8, BytesProvided = 8, ModulePaths = modules, Identities = [] },
                new InvokeEvent { Seq = 1, ProgramPath = "1", Target = "rs", Member = member, Flags = 1, Args = [], InvokeHresult = invokeHr },
            ],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
    }

    [Fact]
    public void CompareWithOracle_compares_peer_ParticipantCaptures_and_catches_divergence_provenance_and_missing_peers()
    {
        var store = new JobStore(Path.Combine(_root, "peer-cmp-store"));
        string evidenceDir = Path.Combine(_root, "peer-cmp-evidence");
        var question = new Question
        {
            Probe = "r-lock/peer-case",
            BookRefs = ["R-LOCK-1"],
            Description = "two-participant comparison",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 0x0409,
            ObservationRecipe = [],
            Program = [new ObserveModules("a")],
            Participants = [new Participant("b", [new ObserveModules("b")])],
        };
        string qKey = question.Key();

        // Retain oracle record with primary "a" and peer "b".
        Capture oracleA = MakePeerCapture("ora.a1", qKey, "a", candidate: false, [@"C:\ace\ACEDAO.DLL"], EvidenceSlim.SOk, "OpenDatabase");
        Capture oracleB = MakePeerCapture("ora.a1", qKey, "b", candidate: false, [@"C:\ace\ACEDAO.DLL"], "0x80020009", "Edit");
        var oracleManifest = new CaptureManifest
        {
            AttemptId = "ora.a1",
            Token = "tok",
            QuestionKey = qKey,
            WorkerGeneration = 1,
            SealedUtc = DateTimeOffset.UtcNow,
            Execution = Execution.ReturnedSuccess,
            Capture = "Complete",
            Owner = new OwnerReport { Launched = true, Ownership = "test", ExitCode = 0, ExitObserved = true },
            Artifacts = [],
            Problems = [],
        };
        var oracleRecord = new EvidenceRecord
        {
            RecordId = "ora.a1",
            RetainedUtc = DateTimeOffset.UtcNow,
            Probe = question.Probe,
            BookRefs = question.BookRefs,
            Description = question.Description,
            Token = "tok",
            QuestionKey = qKey,
            Question = question,
            Manifest = oracleManifest,
            Capture = oracleA,
            ParticipantCaptures = new Dictionary<string, Capture>(StringComparer.Ordinal) { ["b"] = oracleB },
            Artifacts = [],
        };
        string recPath = Program.RecordPath(evidenceDir, question, "ora.a1");
        Directory.CreateDirectory(Path.GetDirectoryName(recPath)!);
        EvidenceJson.WriteAtomic(recPath, oracleRecord);

        (ComparisonRecord Verdict, Capture? Oracle, IReadOnlyDictionary<string, Capture>? Peers) RunCompare(
            string aid, Capture candA, Dictionary<string, Capture>? candPeers)
        {
            string dir = store.AttemptDirectory(aid);
            Directory.CreateDirectory(dir);
            EvidenceJson.WriteAtomic(Path.Combine(dir, "capture.json"), candA);
            if (candPeers is not null)
            {
                foreach ((string name, Capture peer) in candPeers)
                {
                    EvidenceJson.WriteAtomic(Path.Combine(dir, $"capture.{name}.json"), peer);
                }
            }
            var manifest = oracleManifest with { AttemptId = aid };
            return Program.CompareWithOracle(store, manifest, question, evidenceDir, CallTraceComparison.Rule);
        }

        // 1. Both "a" and "b" match -> Matched.
        (ComparisonRecord matched, _, IReadOnlyDictionary<string, Capture>? peers1) = RunCompare(
            "cand-ok.a1",
            MakePeerCapture("cand-ok.a1", qKey, "a", true, [@"C:\native\CalcDb.dll"], EvidenceSlim.SOk, "OpenDatabase"),
            new() { ["b"] = MakePeerCapture("cand-ok.a1", qKey, "b", true, [@"C:\native\CalcDb.dll"], "0x80020009", "Edit") });
        Assert.Equal(ComparisonStatus.Matched, matched.Status);
        Assert.NotNull(peers1);

        // 2. "a" matches, "b" diverges on call HRESULT -> Mismatched with "b:" prefix & StopAt resolves peer member "Edit"!
        (ComparisonRecord peerDiff, Capture? oCap, IReadOnlyDictionary<string, Capture>? oPeers) = RunCompare(
            "cand-diff.a1",
            MakePeerCapture("cand-diff.a1", qKey, "a", true, [@"C:\native\CalcDb.dll"], EvidenceSlim.SOk, "OpenDatabase"),
            new() { ["b"] = MakePeerCapture("cand-diff.a1", qKey, "b", true, [@"C:\native\CalcDb.dll"], EvidenceSlim.SOk, "Edit") });
        Assert.Equal(ComparisonStatus.Mismatched, peerDiff.Status);
        Assert.StartsWith("b:", peerDiff.FirstDifference!.Path, StringComparison.Ordinal);
        CompareSet.Entry entry = CompareSet.FromComparison("r-lock", peerDiff, oCap, oPeers);
        Assert.Equal("Edit", entry.Stop);

        // 3. "a" matches, "b" silently loads native ACEDAO.DLL -> Mismatched with b:modules provenance!
        (ComparisonRecord peerProv, _, _) = RunCompare(
            "cand-prov.a1",
            MakePeerCapture("cand-prov.a1", qKey, "a", true, [@"C:\native\CalcDb.dll"], EvidenceSlim.SOk, "OpenDatabase"),
            new() { ["b"] = MakePeerCapture("cand-prov.a1", qKey, "b", true, [@"C:\native\CalcDb.dll", @"C:\ace\ACEDAO.DLL"], "0x80020009", "Edit") });
        Assert.Equal(ComparisonStatus.Mismatched, peerProv.Status);
        Assert.Equal("provenance", peerProv.FirstDifference!.Kind);
        Assert.Equal("b:modules", peerProv.FirstDifference.Path);

        // 4. "a" matches, candidate capture.b.json is missing -> Mismatched!
        (ComparisonRecord missingPeer, _, _) = RunCompare(
            "cand-missing.a1",
            MakePeerCapture("cand-missing.a1", qKey, "a", true, [@"C:\native\CalcDb.dll"], EvidenceSlim.SOk, "OpenDatabase"),
            candPeers: null);
        Assert.Equal(ComparisonStatus.Mismatched, missingPeer.Status);
        Assert.Equal("b:capture", missingPeer.FirstDifference!.Path);
        Assert.Equal("(missing)", missingPeer.FirstDifference.Actual);

        // 5. Candidate has an unexpected extra capture.c.json -> Mismatched!
        (ComparisonRecord extraPeer, _, _) = RunCompare(
            "cand-extra.a1",
            MakePeerCapture("cand-extra.a1", qKey, "a", true, [@"C:\native\CalcDb.dll"], EvidenceSlim.SOk, "OpenDatabase"),
            new()
            {
                ["b"] = MakePeerCapture("cand-extra.a1", qKey, "b", true, [@"C:\native\CalcDb.dll"], "0x80020009", "Edit"),
                ["c"] = MakePeerCapture("cand-extra.a1", qKey, "c", true, [@"C:\native\CalcDb.dll"], EvidenceSlim.SOk, "Edit"),
            });
        Assert.Equal(ComparisonStatus.Mismatched, extraPeer.Status);
        Assert.Equal("c:capture", extraPeer.FirstDifference!.Path);
        Assert.Equal("(absent)", extraPeer.FirstDifference.Expected);
    }

    // -------------------------------------------------------------------------
    // 3. PooledRun.AskOne liveness-before-prepare
    // -------------------------------------------------------------------------

    [Fact]
    public void PooledRun_AskOne_checks_and_launches_worker_before_prepare_so_launch_failure_and_idle_exit_never_burn_tokens()
    {
        var store = new JobStore(Path.Combine(_root, "pool-liveness-store"));
        Question q0 = BrokerTests.Read("q0", effects: "none");
        Question q1 = BrokerTests.Read("q1", effects: "none");
        store.SubmitOrQuery("tok-0", q0, PooledAdmission.NativeEnvironment);
        store.SubmitOrQuery("tok-1", q1, PooledAdmission.NativeEnvironment);

        // 1. Launch failure: prepare MUST NOT be called, no attempt dir created, job stays Submitted (0 attempts).
        int prepareCalls = 0;
        var failingRun = new PooledRun(
            store,
            _ => throw new IOException("worker binary missing"),
            token =>
            {
                prepareCalls++;
                return store.PrepareAttempt(token, "rev", "book");
            },
            TimeSpan.FromSeconds(2));
        PooledResult failed = failingRun.AskOne("tok-0");
        Assert.Equal(0, prepareCalls);
        Assert.NotNull(failed.Refusal);
        Assert.Contains("worker binary missing", failed.Refusal, StringComparison.Ordinal);
        Assert.Null(failed.AttemptId);
        Assert.Null(failed.Manifest);
        Assert.Empty(store.GetJob("tok-0").Attempts);
        Assert.Equal(JobState.Accepted, store.GetJob("tok-0").State);

        // 2. Idle worker crashes between q0 and q1: EnsureWorker detects exit BEFORE prepare("tok-1"),
        //    restarts a fresh worker, and completes q1 with zero burned NotStarted attempts!
        var launched = new List<FakeWorker>();
        var liveRun = new PooledRun(
            store,
            _ =>
            {
                var w = new FakeWorker(2000 + launched.Count, () => Behaviour.Answer);
                launched.Add(w);
                return w;
            },
            token => store.PrepareAttempt(token, "rev", "book"),
            TimeSpan.FromSeconds(2))
        { RunId = "live" };

        try
        {
            PooledResult r0 = liveRun.AskOne("tok-0");
            Assert.True(r0.Manifest!.IsComplete);
            Assert.Equal(0, r0.Session!.Position);
            Assert.Single(launched);

            // Simulate idle worker dying externally before tok-1 arrives.
            launched[0].Crash();

            PooledResult r1 = liveRun.AskOne("tok-1");
            Assert.True(r1.Manifest!.IsComplete, string.Join("; ", r1.Manifest.Problems));
            Assert.Equal(2, launched.Count);
            Assert.Equal(0, r1.Session!.Position);
            Assert.Single(store.GetJob("tok-1").Attempts);
        }
        finally
        {
            liveRun.Retire();
        }
    }

    // -------------------------------------------------------------------------
    // 4. --isolation fresh-worker retention routing & OracleRecord acceptance
    // -------------------------------------------------------------------------

    [Fact]
    public void FreshWorker_zero_prehistory_retains_into_card_folder_is_cache_eligible_and_accepted_by_OracleRecord()
    {
        var store = new JobStore(Path.Combine(_root, "fresh-worker-store"));
        string evidenceDir = Path.Combine(_root, "fresh-worker-evidence");
        string artifactsDir = Path.Combine(evidenceDir, "artifacts");

        Question qFresh = BrokerTests.Read("fw-q1", effects: "none", isolation: "fresh-worker");
        var launched = new List<FakeWorker>();
        var host = new BrokerHost
        {
            Launch = _ =>
            {
                lock (launched)
                {
                    var w = new FakeWorker(3000 + launched.Count, () => Behaviour.Answer);
                    launched.Add(w);
                    return w;
                }
            },
            Prepare = token => store.PrepareAttempt(token, "rev", "book"),
            RunOwned = _ => throw new InvalidOperationException("fresh-worker must not use tier-2 RunOwned"),
            Retain = attemptId =>
            {
                string attemptDir = store.AttemptDirectory(attemptId);
                Capture cap = EvidenceJson.Read<Capture>(Path.Combine(attemptDir, "capture.json"));
                string? isolation = EvidenceJson.Read<Question>(Path.Combine(attemptDir, "question.json")).Isolation;
                return Program.RetainAttempt(
                    store,
                    attemptId,
                    "broker fresh-worker test",
                    evidenceDir,
                    artifactsDir,
                    Program.BrokerRetentionPath(evidenceDir, attemptId, cap, isolation));
            },
        };

        using var broker = new OracleBroker(store, new BrokerOptions
        {
            Workers = 1,
            CoolDown = TimeSpan.FromMilliseconds(50),
            HealthInterval = TimeSpan.FromMilliseconds(200),
            Name = "fw",
        }, host);
        broker.Start();

        var sink = new CollectSink();
        Assert.Null(broker.Submit(new ClientSubmitBody("fwreq", 1, false, [new SubmitItem { Question = qFresh }]) { Capture = "record" }, sink));
        Assert.True(sink.DoneEvent.Wait(TimeSpan.FromSeconds(15)));

        BrokerAnswer ans = Assert.Single(sink.Answers);
        Assert.Equal("fresh-worker", ans.Route);
        Assert.Equal("Complete", ans.Capture);
        Assert.True(ans.CacheEligible);
        Assert.Equal(0, ans.Position);
        Assert.NotNull(ans.Record);

        // Must retain into card folder (evidence/test/fw-q1/...), NOT evidence/r-oracle-1/or-reuse/...!
        string normalizedRecordPath = ans.Record!.Replace('\\', '/');
        Assert.DoesNotContain("/r-oracle-1/or-reuse/", normalizedRecordPath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/test/fw-q1/", normalizedRecordPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(ans.Record));

        // OracleRecord MUST accept the zero-prehistory fresh-worker retained record!
        EvidenceRecord? resolved = Program.OracleRecord(evidenceDir, qFresh);
        Assert.NotNull(resolved);
        Assert.Equal(ans.AttemptId, resolved!.RecordId);

        // Contrast 1: a position-0 capture with isolation null / "pooled" (e.g. --purpose or-reuse) MUST still route to or-reuse AND be rejected by OracleRecord!
        Capture pos0Capture = EvidenceJson.Read<Capture>(Path.Combine(store.AttemptDirectory(ans.AttemptId!), "capture.json"));
        string? pooledPos0Path = Program.BrokerRetentionPath(evidenceDir, "pooled0.a1", pos0Capture, isolation: null);
        Assert.NotNull(pooledPos0Path);
        Assert.Contains(Path.Combine("r-oracle-1", "or-reuse"), pooledPos0Path!, StringComparison.OrdinalIgnoreCase);

        string pooledOnlyEvidence = Path.Combine(_root, "pooled-pos0-evidence");
        Question qPooled = qFresh with { Isolation = "pooled" };
        EvidenceRecord pooledPos0Rec = EvidenceJson.Read<EvidenceRecord>(ans.Record) with
        {
            QuestionKey = qPooled.Key(),
            Question = qPooled,
            Manifest = EvidenceJson.Read<EvidenceRecord>(ans.Record).Manifest with { QuestionKey = qPooled.Key() },
        };
        string pooledPos0RecPath = Program.RecordPath(pooledOnlyEvidence, qPooled, "pooled0.a1");
        Directory.CreateDirectory(Path.GetDirectoryName(pooledPos0RecPath)!);
        EvidenceJson.WriteAtomic(pooledPos0RecPath, pooledPos0Rec);
        Assert.Null(Program.OracleRecord(pooledOnlyEvidence, qPooled));

        // Contrast 2: a capture with prehistory (Position == 1) routes to or-reuse AND is rejected by OracleRecord!
        Capture reusedCapture = pos0Capture with
        {
            Session = new WorkerSession
            {
                SessionId = "s1.w1",
                ProcessId = 3000,
                Position = 1,
                Reset = WorkerReset.ReleaseBindings,
                Prehistory = [new PriorQuestion(0, "prev.a1", "qk1-prev", Execution.ReturnedSuccess, new ResetReport(WorkerReset.ReleaseBindings, 0, "0x00000000", 1033, 1033))],
            },
        };
        string? reusedPath = Program.BrokerRetentionPath(evidenceDir, "reused.a1", reusedCapture, isolation: "fresh-worker");
        Assert.NotNull(reusedPath);
        Assert.Contains(Path.Combine("r-oracle-1", "or-reuse"), reusedPath!, StringComparison.OrdinalIgnoreCase);

        string reusedOnlyEvidence = Path.Combine(_root, "reused-only-evidence");
        EvidenceRecord reusedRec = EvidenceJson.Read<EvidenceRecord>(ans.Record) with { Capture = reusedCapture };
        string reusedRecPath = Program.RecordPath(reusedOnlyEvidence, qFresh, "reused.a1");
        Directory.CreateDirectory(Path.GetDirectoryName(reusedRecPath)!);
        EvidenceJson.WriteAtomic(reusedRecPath, reusedRec);
        Assert.Null(Program.OracleRecord(reusedOnlyEvidence, qFresh));
    }

    [Fact]
    public void OracleBroker_refreshes_slot_Session_ProcessId_and_RestartsInWindow_when_AskOne_replaces_dead_idle_worker()
    {
        var store = new JobStore(Path.Combine(_root, "broker-idle-replace-store"));
        var launched = new List<FakeWorker>();
        var host = new BrokerHost
        {
            Launch = _ =>
            {
                lock (launched)
                {
                    var w = new FakeWorker(4000 + launched.Count, () => Behaviour.Answer);
                    launched.Add(w);
                    return w;
                }
            },
            Prepare = token => store.PrepareAttempt(token, "rev", "book"),
            RunOwned = _ => throw new InvalidOperationException("pooled test must not hit tier 2"),
        };
        using var broker = new OracleBroker(store, new BrokerOptions
        {
            Workers = 1,
            CoolDown = TimeSpan.FromMilliseconds(50),
            HealthInterval = TimeSpan.FromMinutes(10), // long interval so RunBatch -> AskOne detects the dead idle worker!
            QualifiedCards = new HashSet<string>(StringComparer.Ordinal) { "test" },
            Name = "bir",
        }, host);
        broker.Start();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (broker.Status().State != "OK")
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
            Thread.Sleep(20);
        }
        SlotStatus before = Assert.Single(broker.Status().Slots);
        Assert.Equal(4000, before.ProcessId);

        // Crash idle worker externally before submitting a pooled request.
        launched[0].Crash();

        var sink = new CollectSink();
        Assert.Null(broker.Submit(new ClientSubmitBody("rep", 1, false, [new SubmitItem { Question = BrokerTests.Read("r-after-crash", effects: "none") }]), sink));
        Assert.True(sink.DoneEvent.Wait(TimeSpan.FromSeconds(10)));

        BrokerAnswer ans = Assert.Single(sink.Answers);
        Assert.Equal("Complete", ans.Capture);
        Assert.Equal(4001, ans.ProcessId);

        SlotStatus after = Assert.Single(broker.Status().Slots);
        Assert.Equal(ans.Worker, after.Worker);
        Assert.Equal(4001, after.ProcessId);
        Assert.Equal(1, after.RestartsInWindow);
    }

    private sealed class CollectSink : IAnswerSink
    {
        public ConcurrentBag<BrokerAnswer> Answers { get; } = [];
        public ManualResetEventSlim DoneEvent { get; } = new();
        public void Answer(BrokerAnswer answer, EnvironmentEntry? environment) => Answers.Add(answer);
        public void Wait(WaitBody wait) { }
        public void Done(DoneBody done) => DoneEvent.Set();
    }
}
