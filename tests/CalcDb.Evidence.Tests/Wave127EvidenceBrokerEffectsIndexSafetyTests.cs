using System.Buffers.Binary;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence.Effects;

namespace CalcDb.Evidence.Tests;

/// <summary>
/// Wave 127 Track 1 regression tests covering:
/// <list type="bullet">
///   <item>Bundle A: <see cref="BrokerAdmission"/> <see cref="BstrBytesArg"/> / quoted / <c>$</c>-suffixed deny checks,
///     <see cref="OracleBroker"/> atomic <c>Admit</c>, monotonic <c>LastSeq</c>, atomic/corrupt <c>dir/last</c>,
///     duplicate-<c>Resume</c> counter honesty, worker-thread exception resilience, <c>Put</c> stale-<c>.part</c> reset
///     and per-SHA256 locking, <see cref="BrokerEndpoint"/> <see cref="JobConflictException"/> handling,
///     <see cref="JobStore.PrepareAttempt"/> staging/cleanup/orphan recovery, and <see cref="BrokerClient"/> connect/get
///     safety (<c>BUG-CRB-058</c> items 1–2, <c>BUG-CRB-082</c> item 1, <c>BUG-CRB-100</c> item 3,
///     <c>BUG-CRB-109</c> item 2, <c>BUG-CRB-118</c> items 1–2).</item>
///   <item>Bundle B: <see cref="EffectTraceCodec"/> / <see cref="EffectTraceBuffer"/> validation and overflow guards,
///     <see cref="StorageEffectModel"/> shrink/extend/flush honesty and trace emission,
///     <see cref="ScheduleExplorer"/> ownership violation handling, <see cref="FaultCampaign"/> baseline/verdict
///     classification, constraint merging, and <c>Continuing</c>-subsumed <c>Once</c> skipping, and
///     <c>CalcDb.Evidence.Index</c> atomic staging, <c>Table.Key</c> enforcement, and unsigned <c>uint</c>
///     <c>HelpContext</c> preservation (<c>BUG-CRB-058</c> items 3–4, <c>BUG-CRB-100</c> item 2,
///     <c>BUG-CRB-109</c> item 1).</item>
/// </list>
/// </summary>
[Collection(NamedPipeBroker.Name)]
public sealed class Wave127EvidenceBrokerEffectsIndexSafetyTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-w127-evid-" + Guid.NewGuid().ToString("N"));
    private static Assembly? s_indexAssembly;

    public Wave127EvidenceBrokerEffectsIndexSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static Question MakeQuestion(string name, string? effects = "none", IReadOnlyList<Operation>? program = null, IReadOnlyList<Participant>? participants = null) => new()
    {
        Probe = "test/" + name,
        BookRefs = ["R-ORACLE-1"],
        Description = "w127 " + name,
        CallerSurface = "native-idispatch/x64",
        InvokeLcid = 0x0409,
        ObservationRecipe = [],
        Program = program ?? [new ObserveModules("m-" + name)],
        Effects = effects,
        Participants = participants,
    };

    private static string ToUtf16LeHex(string text) => Convert.ToHexStringLower(Encoding.Unicode.GetBytes(text));

    private static CaptureManifest SealCompleteAttempt(JobStore store, AttemptRecord attempt, int pid = 77)
    {
        string dir = store.AttemptDirectory(attempt.AttemptId);
        EvidenceJson.TryCreateNew(
            Path.Combine(dir, "receipts", "started.json"),
            new StartedReceipt(attempt.AttemptId, attempt.WorkerGeneration, pid, DateTimeOffset.UtcNow));
        var capture = new Capture
        {
            AttemptId = attempt.AttemptId,
            WorkerGeneration = attempt.WorkerGeneration,
            QuestionKey = attempt.QuestionKey,
            Environment = SealerTests.TestEnvironment(),
            Events = [new ModulesEvent { Seq = 1, ProgramPath = "0", Label = "m", Complete = true, BytesNeeded = 8, BytesProvided = 8, ModulePaths = ["x"], Identities = [] }],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
        string path = Path.Combine(dir, "capture.json");
        File.WriteAllText(path, EvidenceJson.Serialize(capture));
        byte[] bytes = File.ReadAllBytes(path);
        EvidenceJson.TryCreateNew(
            Path.Combine(dir, "receipts", "returned.json"),
            new ReturnedReceipt(attempt.AttemptId, attempt.WorkerGeneration, Hashing.Sha256Hex(bytes), bytes.LongLength, DateTimeOffset.UtcNow));
        return store.Seal(attempt, new OwnerReport { Launched = true, ProcessId = pid, Ownership = "fake", ExitCode = 0, ExitObserved = true });
    }

    private sealed class CollectingSink : IAnswerSink, IDisposable
    {
        private readonly ManualResetEventSlim _done = new();

        public List<BrokerAnswer> Answers { get; } = [];

        public DoneBody? DoneFrame { get; private set; }

        public void Answer(BrokerAnswer answer, EnvironmentEntry? environment)
        {
            lock (Answers)
            {
                Answers.Add(answer);
            }
        }

        public void Wait(WaitBody wait)
        {
        }

        public void Done(DoneBody done)
        {
            DoneFrame = done;
            _done.Set();
        }

        public List<BrokerAnswer> AwaitOrdered()
        {
            Assert.True(_done.Wait(Wave127EvidenceBrokerEffectsIndexSafetyTests.Wait), "timed out waiting for broker Done");
            lock (Answers)
            {
                return [.. Answers.OrderBy(a => a.Index)];
            }
        }

        public void Dispose() => _done.Dispose();
    }

    private static void WaitFor(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }
            Thread.Sleep(20);
        }
        Assert.Fail("timed out waiting for " + what);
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
    // Bundle A Item 1: BrokerAdmission external-effect deny bypasses
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("SELECT [Shell]('calc.exe')", "Shell")]
    [InlineData("SELECT [ Shell ] ('calc.exe')", "Shell")]
    [InlineData("SELECT `Shell`('calc.exe')", "Shell")]
    [InlineData("SELECT Shell$('calc.exe')", "Shell")]
    [InlineData("SELECT [Shell]$('calc.exe')", "Shell")]
    [InlineData("SELECT [CreateObject]('WScript.Shell')", "CreateObject")]
    [InlineData("SELECT `CreateObject$`('WScript.Shell')", "CreateObject")]
    [InlineData("SELECT VBA.[Kill]('c:\\tmp\\x')", "Kill")]
    [InlineData("SELECT DDE$('Excel', 'System')", "DDE")]
    public void BrokerAdmission_denies_bracketed_backtick_and_dollar_suffixed_calls(string expr, string expectedFn)
    {
        Question q = MakeQuestion("expr", effects: "none", program:
        [
            new Invoke("db", "Execute", DispatchKind.Method, [new BstrArg(expr)]),
        ]);
        Assert.Equal(expectedFn, BrokerAdmission.DeniedFunction(q));
        Admission admission = BrokerAdmission.Admit(q, PooledAdmission.NativeEnvironment, null, new HashSet<string> { "test" });
        Assert.Equal(BrokerRoute.Refused, admission.Route);
        Assert.Contains(expectedFn, admission.Reason);
    }

    [Fact]
    public void BrokerAdmission_decodes_BstrBytesArg_in_primary_ByRef_and_participants_without_false_positives()
    {
        Question directBytes = MakeQuestion("bstrbytes-direct", effects: "none", program:
        [
            new Invoke("db", "Execute", DispatchKind.Method, [new BstrBytesArg(ToUtf16LeHex("SELECT [Shell]('cmd')"))]),
        ]);
        Assert.Equal("Shell", BrokerAdmission.DeniedFunction(directBytes));

        Question byRefBytes = MakeQuestion("bstrbytes-byref", effects: "none", program:
        [
            new Invoke("db", "Execute", DispatchKind.Method, [new ByRefArg(new BstrBytesArg(ToUtf16LeHex("SELECT CreateObject$('WScript.Shell')")), Typed: false)]),
        ]);
        Assert.Equal("CreateObject", BrokerAdmission.DeniedFunction(byRefBytes));

        Question participantBytes = MakeQuestion("bstrbytes-peer", effects: "none",
            program: [new ObserveModules("ok")],
            participants:
            [
                new Participant("b", [new Invoke("db", "Execute", DispatchKind.Method, [new BstrBytesArg(ToUtf16LeHex("SELECT `FileCopy`('a','b')"))])]),
            ]);
        Assert.Equal("FileCopy", BrokerAdmission.DeniedFunction(participantBytes));

        // Benign look-alike identifiers must not be refused.
        Question benign = MakeQuestion("benign", effects: "none", program:
        [
            new Invoke("db", "Execute", DispatchKind.Method,
            [
                new BstrArg("SELECT MyShell('a'), Shell_Custom('b'), [NotShell]('c')"),
                new BstrBytesArg(ToUtf16LeHex("SELECT CustomCreateObject('ok')")),
            ]),
        ]);
        Assert.Null(BrokerAdmission.DeniedFunction(benign));
    }

    // -------------------------------------------------------------------------
    // Bundle A Item 2: OracleBroker atomicity, monotonic LastSeq, corrupt last,
    // duplicate Resume counters, worker resilience, Put .part & per-SHA locks
    // -------------------------------------------------------------------------

    [Fact]
    public void OracleBroker_Admit_is_atomic_on_JobConflictException_and_BrokerEndpoint_maps_conflict_cleanly()
    {
        var store = new JobStore(Path.Combine(_root, "store-atomic"));
        Question q0 = MakeQuestion("atomic-0");
        Question q1 = MakeQuestion("atomic-1");
        Question conflicting = MakeQuestion("conflicting-other");

        // Pre-occupy the second item's job token with a different question to trigger a mid-batch JobConflictException.
        store.SubmitOrQuery("atom.s1.q1", conflicting, PooledAdmission.NativeEnvironment);

        var host = new BrokerHost
        {
            Launch = _ => new FakeWorker(3100, () => Behaviour.Answer),
            Prepare = token => store.PrepareAttempt(token, "rev", "book"),
            RunOwned = token => SealCompleteAttempt(store, store.PrepareAttempt(token, "rev", "book")),
        };

        string pipe = "calcdb-w127-conflict-" + Guid.NewGuid().ToString("N")[..12];
        using var broker = new OracleBroker(store, new BrokerOptions
        {
            Workers = 1,
            CoolDown = TimeSpan.FromMilliseconds(50),
            HealthInterval = TimeSpan.FromMilliseconds(100),
            QualifiedCards = new HashSet<string> { "test" },
            Name = "at",
        }, host);
        using var endpoint = new BrokerEndpoint(broker, pipe);
        endpoint.Start();
        broker.Start();
        WaitFor(() => broker.Status().State == "OK", "worker up");

        using BrokerClient client = BrokerClient.Connect(pipe, Wait, "w127-atom");
        client.Send(FrameType.Submit, new ClientSubmitBody("atom", 1, true,
        [
            new SubmitItem { Question = q0 },
            new SubmitItem { Question = q1 },
        ]));

        Received errFrame = client.Receive(Wait);
        Assert.Equal(ReceiveStatus.Frame, errFrame.Status);
        Assert.Equal(FrameType.Error, errFrame.Frame.Type);
        ErrorBody err = errFrame.Frame.Parse<ErrorBody>();
        Assert.Equal("conflict", err.Code);
        Assert.Equal("atom", err.Id);
        Assert.Equal(1, err.Seq);

        // Neither s1.json nor last nor atom.s1.q0 was persisted, so nothing is wedged.
        Assert.False(File.Exists(Path.Combine(store.Root, "broker", "requests", "atom", "s1.json")));
        Assert.False(File.Exists(Path.Combine(store.Root, "broker", "requests", "atom", "last")));
        Assert.Throws<FileNotFoundException>(() => store.GetJob("atom.s1.q0"));

        // Connection thread stayed alive: subsequent requests on the same pipe succeed cleanly.
        Assert.Equal(Environment.ProcessId, client.Status(Wait).ProcessId);
        client.Send(FrameType.Submit, new ClientSubmitBody("atom-ok", 1, true, [new SubmitItem { Question = q0 }]));
        var types = new List<FrameType>();
        while (true)
        {
            Received r = client.Receive(Wait);
            Assert.Equal(ReceiveStatus.Frame, r.Status);
            types.Add(r.Frame.Type);
            if (r.Frame.Type == FrameType.Done)
            {
                break;
            }
        }
        Assert.Contains(FrameType.Answer, types);
        Assert.Equal(FrameType.Done, types[^1]);
    }

    [Fact]
    public void OracleBroker_enforces_monotonic_LastSeq_handles_corrupt_last_marker_and_does_not_double_count_Resume()
    {
        var store = new JobStore(Path.Combine(_root, "store-seq"));
        var host = new BrokerHost
        {
            Launch = _ => new FakeWorker(3200, () => Behaviour.Answer),
            Prepare = token => store.PrepareAttempt(token, "rev", "book"),
            RunOwned = token => SealCompleteAttempt(store, store.PrepareAttempt(token, "rev", "book")),
        };
        using var broker = new OracleBroker(store, new BrokerOptions
        {
            Workers = 1,
            CoolDown = TimeSpan.FromMilliseconds(50),
            HealthInterval = TimeSpan.FromMilliseconds(100),
            QualifiedCards = new HashSet<string> { "test" },
            Name = "sq",
        }, host);
        broker.Start();
        WaitFor(() => broker.Status().State == "OK", "worker up");

        // 1. Admit seq 2 with Last = true FIRST -> ANY new unrecorded seq (even seq 1 < 2!) must be refused.
        Question q2 = MakeQuestion("seq-2");
        var sink2 = new CollectingSink();
        Assert.Null(broker.Submit(new ClientSubmitBody("closed-id", 2, Last: true, [new SubmitItem { Question = q2 }]), sink2));
        _ = sink2.AwaitOrdered();

        ErrorBody? lowerAfterLast = broker.Submit(new ClientSubmitBody("closed-id", 1, Last: false, [new SubmitItem { Question = MakeQuestion("seq-1") }]), new CollectingSink());
        Assert.NotNull(lowerAfterLast);
        Assert.Equal("refused", lowerAfterLast!.Code);

        ErrorBody? higherAfterLast = broker.Submit(new ClientSubmitBody("closed-id", 3, Last: false, [new SubmitItem { Question = MakeQuestion("seq-3") }]), new CollectingSink());
        Assert.NotNull(higherAfterLast);
        Assert.Equal("refused", higherAfterLast!.Code);

        // 2. Corrupt dir/last marker (empty or non-numeric) must NOT throw FormatException and falls back to s*.json.
        string lastPath = Path.Combine(store.Root, "broker", "requests", "closed-id", "last");
        File.WriteAllText(lastPath, "   ");
        ErrorBody? afterEmptyMarker = broker.Submit(new ClientSubmitBody("closed-id", 4, Last: false, [new SubmitItem { Question = MakeQuestion("seq-4") }]), new CollectingSink());
        Assert.NotNull(afterEmptyMarker);
        Assert.Equal("refused", afterEmptyMarker!.Code);

        File.WriteAllText(lastPath, "corrupt-not-int");
        ErrorBody? afterCorruptMarker = broker.Submit(new ClientSubmitBody("closed-id", 5, Last: false, [new SubmitItem { Question = MakeQuestion("seq-5") }]), new CollectingSink());
        Assert.NotNull(afterCorruptMarker);
        Assert.Equal("refused", afterCorruptMarker!.Code);

        // Missing dir/last after a hard crash between writing s2.json (Last=true) and dir/last still refuses new seqs.
        File.Delete(lastPath);
        ErrorBody? afterDeletedMarker = broker.Submit(new ClientSubmitBody("closed-id", 6, Last: false, [new SubmitItem { Question = MakeQuestion("seq-6") }]), new CollectingSink());
        Assert.NotNull(afterDeletedMarker);
        Assert.Equal("refused", afterDeletedMarker!.Code);

        // 3. Admit seq 3 (Last = false) first -> closing with seq 2 (Last = true) < highest admitted seq 3 is refused.
        var sink3 = new CollectingSink();
        Assert.Null(broker.Submit(new ClientSubmitBody("mono-id", 3, Last: false, [new SubmitItem { Question = MakeQuestion("m-3") }]), sink3));
        _ = sink3.AwaitOrdered();

        ErrorBody? closeBelowHighest = broker.Submit(new ClientSubmitBody("mono-id", 2, Last: true, [new SubmitItem { Question = MakeQuestion("m-2") }]), new CollectingSink());
        Assert.NotNull(closeBelowHighest);
        Assert.Equal("refused", closeBelowHighest!.Code);
        Assert.False(File.Exists(Path.Combine(store.Root, "broker", "requests", "mono-id", "last")));

        // 4. Duplicate Resume retries of an already-completed (Id, Seq) do NOT double-count Answered / FromCache.
        BrokerStatus beforeRetries = broker.Status();
        for (int i = 0; i < 3; i++)
        {
            var retrySink = new CollectingSink();
            Assert.Null(broker.Submit(new ClientSubmitBody("closed-id", 2, Last: true, [new SubmitItem { Question = q2 }]), retrySink));
            List<BrokerAnswer> replayed = retrySink.AwaitOrdered();
            Assert.Single(replayed);
            Assert.True(replayed[0].FromCache);
        }
        BrokerStatus afterRetries = broker.Status();
        Assert.Equal(beforeRetries.Answered, afterRetries.Answered);
        Assert.Equal(beforeRetries.FromCache, afterRetries.FromCache);
    }

    [Fact]
    public void OracleBroker_worker_loops_survive_JsonException_and_JobConflictException_and_Put_resets_corrupt_part()
    {
        var store = new JobStore(Path.Combine(_root, "store-resilience"));
        int pooledPrepCall = 0;
        int soloCall = 0;
        var host = new BrokerHost
        {
            Launch = _ => new FakeWorker(3300, () => Behaviour.Answer),
            Prepare = token =>
            {
                int n = Interlocked.Increment(ref pooledPrepCall);
                if (n == 1)
                {
                    throw new JsonException("corrupt job json");
                }
                if (n == 2)
                {
                    throw new JobConflictException("late conflict during prepare");
                }
                return store.PrepareAttempt(token, "rev", "book");
            },
            RunOwned = token =>
            {
                int n = Interlocked.Increment(ref soloCall);
                if (n == 1)
                {
                    throw new JsonException("corrupt capture json in tier 2");
                }
                if (n == 2)
                {
                    throw new JobConflictException("conflict in tier 2");
                }
                return SealCompleteAttempt(store, store.PrepareAttempt(token, "rev", "book"));
            },
        };

        using var broker = new OracleBroker(store, new BrokerOptions
        {
            Workers = 1,
            CoolDown = TimeSpan.FromMilliseconds(50),
            HealthInterval = TimeSpan.FromMilliseconds(100),
            QualifiedCards = new HashSet<string> { "test" },
            Name = "res",
        }, host);
        broker.Start();
        WaitFor(() => broker.Status().State == "OK", "worker up");

        // Pooled worker loop survives JsonException & JobConflictException and answers the 3rd question cleanly.
        var pooledSink = new CollectingSink();
        Assert.Null(broker.Submit(new ClientSubmitBody("p-res", 1, true,
        [
            new SubmitItem { Question = MakeQuestion("p1") },
            new SubmitItem { Question = MakeQuestion("p2") },
            new SubmitItem { Question = MakeQuestion("p3") },
        ]), pooledSink));
        List<BrokerAnswer> pooledAns = pooledSink.AwaitOrdered();
        Assert.Equal("not-run", pooledAns[0].Error);
        Assert.Equal("not-run", pooledAns[1].Error);
        Assert.Null(pooledAns[2].Error);
        Assert.Equal(Execution.ReturnedSuccess, pooledAns[2].Execution);
        Assert.Equal("OK", broker.Status().State);

        // SoloLoop survives JsonException & JobConflictException (tier-2 route via undeclared effects) and answers the 3rd cleanly.
        var soloSink = new CollectingSink();
        Assert.Null(broker.Submit(new ClientSubmitBody("s-res", 1, true,
        [
            new SubmitItem { Question = MakeQuestion("s1", effects: null) },
            new SubmitItem { Question = MakeQuestion("s2", effects: null) },
            new SubmitItem { Question = MakeQuestion("s3", effects: null) },
        ]), soloSink));
        List<BrokerAnswer> soloAns = soloSink.AwaitOrdered();
        Assert.Equal("tier2-failed", soloAns[0].Error);
        Assert.Equal("tier2-failed", soloAns[1].Error);
        Assert.Null(soloAns[2].Error);
        Assert.Equal(Execution.ReturnedSuccess, soloAns[2].Execution);

        // Put resets stale/corrupt .part on Offset == 0 (both prefix-mismatched and oversized .part).
        byte[] payloadA = [.. Enumerable.Range(0, 64_000).Select(i => (byte)(i * 13 + 5))];
        string shaA = Hashing.Sha256Hex(payloadA);
        string uploadsDir = Path.Combine(store.Root, "broker", "uploads");
        File.WriteAllBytes(Path.Combine(uploadsDir, shaA + ".part"), new byte[] { 0xFF, 0xFE, 0xFD, 0xFC });

        PutAck a1 = broker.Put(new PutBody(shaA, 0, payloadA.Length, Convert.ToBase64String(payloadA, 0, 30_000)));
        Assert.Equal(30_000, a1.Received);
        Assert.False(a1.Complete);
        PutAck a2 = broker.Put(new PutBody(shaA, 30_000, payloadA.Length, Convert.ToBase64String(payloadA, 30_000, 34_000)));
        Assert.True(a2.Complete);
        Assert.NotNull(store.FindContent(shaA));

        // Oversized stale .part (have > Total) is also reset cleanly at Offset == 0.
        byte[] payloadB = Encoding.UTF8.GetBytes("clean-small-payload");
        string shaB = Hashing.Sha256Hex(payloadB);
        File.WriteAllBytes(Path.Combine(uploadsDir, shaB + ".part"), new byte[payloadB.Length + 100]);
        PutAck b1 = broker.Put(new PutBody(shaB, 0, payloadB.Length, Convert.ToBase64String(payloadB)));
        Assert.True(b1.Complete);
        Assert.NotNull(store.FindContent(shaB));

        // Concurrent uploads of distinct SHA-256 blobs succeed independently via per-SHA locking.
        byte[][] blobs = [.. Enumerable.Range(0, 4).Select(k => Enumerable.Range(0, 20_000).Select(i => (byte)(i + k * 31)).ToArray())];
        Parallel.ForEach(blobs, blob =>
        {
            string sha = Hashing.Sha256Hex(blob);
            PutAck ack1 = broker.Put(new PutBody(sha, 0, blob.Length, Convert.ToBase64String(blob, 0, 10_000)));
            Assert.Equal(10_000, ack1.Received);
            PutAck ack2 = broker.Put(new PutBody(sha, 10_000, blob.Length, Convert.ToBase64String(blob, 10_000, 10_000)));
            Assert.True(ack2.Complete);
        });
    }

    // -------------------------------------------------------------------------
    // Bundle A Item 3: JobStore.PrepareAttempt staging/cleanup & BrokerClient
    // -------------------------------------------------------------------------

    [Fact]
    public void JobStore_PrepareAttempt_cleans_up_on_missing_input_and_recovers_orphan_without_deleting_started_evidence()
    {
        var store = new JobStore(Path.Combine(_root, "store-prep"));
        byte[] inputBytes = Encoding.UTF8.GetBytes("fixture-content-w127");
        string inputSha = Hashing.Sha256Hex(inputBytes);
        Question q = MakeQuestion("prep-retry") with
        {
            Inputs = [new FixtureInput("main", "seed.accdb", inputSha, inputBytes.Length)],
        };
        store.SubmitOrQuery("tok-prep", q, PooledAdmission.NativeEnvironment);

        // Missing input fails with FileNotFoundException and leaves NO attempt dir or staging dir behind.
        Assert.Throws<FileNotFoundException>(() => store.PrepareAttempt("tok-prep", "rev", "book"));
        string attemptDir = store.AttemptDirectory("tok-prep.a1");
        Assert.False(Directory.Exists(attemptDir));
        Assert.Empty(Directory.GetDirectories(Path.Combine(store.Root, "attempts"), ".staging-*"));
        Assert.Equal(JobState.Accepted, store.GetJob("tok-prep").State);

        // Import content and also simulate an uncommitted orphan attempt dir (without receipts/started.json or manifest.json).
        string srcFile = Path.Combine(_root, "seed.accdb");
        File.WriteAllBytes(srcFile, inputBytes);
        store.ImportContent(srcFile, "main", "seed.accdb", "test");
        Directory.CreateDirectory(attemptDir);
        File.WriteAllText(Path.Combine(attemptDir, "attempt.json"), "{}");

        // Retry clears the uncommitted orphan and succeeds cleanly!
        AttemptRecord prepared = store.PrepareAttempt("tok-prep", "rev", "book");
        Assert.Equal("tok-prep.a1", prepared.AttemptId);
        Assert.Equal(JobState.Prepared, store.GetJob("tok-prep").State);

        // An orphan with execution evidence (primary or peer receipt like receipts/started.b.json) must NEVER be deleted.
        store.SubmitOrQuery("tok-started", q, PooledAdmission.NativeEnvironment);
        string startedOrphan = store.AttemptDirectory("tok-started.a1");
        Directory.CreateDirectory(Path.Combine(startedOrphan, "receipts"));
        File.WriteAllText(Path.Combine(startedOrphan, "receipts", "started.b.json"), "{}");
        Assert.Throws<InvalidOperationException>(() => store.PrepareAttempt("tok-started", "rev", "book"));
        Assert.True(File.Exists(Path.Combine(startedOrphan, "receipts", "started.b.json")));
    }

    [Fact]
    public async Task BrokerClient_Connect_validates_TimeSpan_disposes_on_handshake_failure_and_Get_rejects_negative_total()
    {
        // 1. Over-int.MaxValue-ms TimeSpan is rejected cleanly by NamedPipeClientStream.Connect(TimeSpan)
        //    instead of silently wrapping via (int)timeout.TotalMilliseconds.
        Assert.Throws<ArgumentOutOfRangeException>(() => BrokerClient.Connect("calcdb-w127-unused", TimeSpan.FromDays(30), "w127"));

        // 2. Handshake failure disposes pipe & pump cleanly (server observes closure promptly).
        string badPipe = "calcdb-w127-badhello-" + Guid.NewGuid().ToString("N")[..12];
        using var serverClosed = new ManualResetEventSlim();
        using var badServer = new NamedPipeServerStream(badPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Task badTask = Task.Run(() =>
        {
            badServer.WaitForConnection();
            _ = OracleFrames.Read(badServer);
            OracleFrames.Write(badServer, FrameType.Hello, new HelloBody("calcdb-oracle/999", "rogue"));
            // Once client disposes on protocol mismatch, Dispose sends Done and closes the pipe (EOF).
            Frame? next = OracleFrames.Read(badServer);
            if (next is { Type: FrameType.Done })
            {
                next = OracleFrames.Read(badServer);
            }
            if (next is null)
            {
                serverClosed.Set();
            }
        });
        Assert.Throws<OracleProtocolException>(() => BrokerClient.Connect(badPipe, Wait, "w127"));
        Assert.True(serverClosed.Wait(Wait), "client did not dispose pipe after failed Hello handshake");
        await badTask.WaitAsync(Wait);

        // 3. Get rejects negative chunk.Total immediately instead of looping infinitely.
        string negPipe = "calcdb-w127-negtotal-" + Guid.NewGuid().ToString("N")[..12];
        string validSha = new('a', 64);
        using var negServer = new NamedPipeServerStream(negPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Task negTask = Task.Run(() =>
        {
            negServer.WaitForConnection();
            _ = OracleFrames.Read(negServer);
            OracleFrames.Write(negServer, FrameType.Hello, new HelloBody(OracleFrames.Protocol, "mock") { ProcessId = 1 });
            Frame? req = OracleFrames.Read(negServer);
            if (req is { Type: FrameType.Get })
            {
                OracleFrames.Write(negServer, FrameType.Get, new GetChunk(validSha, 0, -5, ""));
            }
            // Wait for client disconnect.
            _ = OracleFrames.Read(negServer);
        });
        using (BrokerClient client = BrokerClient.Connect(negPipe, Timeout.InfiniteTimeSpan, "w127-neg"))
        {
            Assert.Throws<OracleProtocolException>(() => client.Get(validSha, Wait));
        }
        await negTask.WaitAsync(Wait);
    }

    // -------------------------------------------------------------------------
    // Bundle B Item 4: EffectTraceCodec & EffectTraceBuffer validation/overflow
    // -------------------------------------------------------------------------

    [Fact]
    public void EffectTraceCodec_rejects_undefined_Empty_nonempty_and_misplaced_TerminalSummary_and_buffer_avoids_int_overflow()
    {
        byte[] terminal = EffectTraceCodec.EncodeRecordBytes(
            EffectTraceEventKind.Terminal,
            EffectTraceOptions.None,
            streamSequence: 1,
            operationId: 0,
            ownerId: 0,
            resourceId: 0,
            generation: 0,
            causalEventId: 0,
            virtualTick: 2,
            EffectPayloadKind.TerminalSummary,
            EffectTraceCodec.EncodeTerminalPayload(new TerminalTraceSummary(2, 0, false, [], "ok")));

        // 1. Undefined EffectPayloadKind (999u) -> InvalidPayloadFormat, IsQualifiedForExactReplay == false.
        byte[] undefinedKind =
        [
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 0, 1, 1, 1, 1, 0, 1, (EffectPayloadKind)999u, []),
            .. terminal,
        ];
        EffectTraceDecodeResult r1 = EffectTraceCodec.DecodeStream(undefinedKind);
        Assert.False(r1.Succeeded);
        Assert.False(r1.IsQualifiedForExactReplay);
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, r1.Error!.Status);

        // 2. EffectPayloadKind.Empty with payloadBytes > 0 -> InvalidPayloadFormat, IsQualifiedForExactReplay == false.
        byte[] nonEmptyEmpty =
        [
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 0, 1, 1, 1, 1, 0, 1, EffectPayloadKind.Empty, new byte[] { 1, 2, 3, 4 }),
            .. terminal,
        ];
        EffectTraceDecodeResult r2 = EffectTraceCodec.DecodeStream(nonEmptyEmpty);
        Assert.False(r2.Succeeded);
        Assert.False(r2.IsQualifiedForExactReplay);
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, r2.Error!.Status);

        // 3. EffectPayloadKind.TerminalSummary on a non-Terminal event -> InvalidPayloadFormat, IsQualifiedForExactReplay == false.
        byte[] misplacedTerminal =
        [
            .. EffectTraceCodec.EncodeRecordBytes(
                EffectTraceEventKind.Acquire,
                EffectTraceOptions.None,
                0,
                1,
                1,
                1,
                1,
                0,
                1,
                EffectPayloadKind.TerminalSummary,
                EffectTraceCodec.EncodeTerminalPayload(new TerminalTraceSummary(1, 0, false, [], "fake"))),
            .. terminal,
        ];
        EffectTraceDecodeResult r3 = EffectTraceCodec.DecodeStream(misplacedTerminal);
        Assert.False(r3.Succeeded);
        Assert.False(r3.IsQualifiedForExactReplay);
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, r3.Error!.Status);

        // 4. EffectTraceBuffer.TryReserveDiagnosticBytes performs long arithmetic (near-int.MaxValue never wraps negative).
        var buf = new EffectTraceBuffer(512, 160, diagnosticBudgetBytes: 100);
        Assert.True(buf.TryReserveDiagnosticBytes(20, out string? okFail));
        Assert.Null(okFail);
        Assert.False(buf.TryReserveDiagnosticBytes(int.MaxValue, out string? overflowFail));
        Assert.NotNull(overflowFail);
        Assert.True(buf.DiagnosticBudgetExhausted);
        Assert.Throws<ArgumentOutOfRangeException>(() => buf.TryReserveDiagnosticBytes(-1, out _));
    }

    // -------------------------------------------------------------------------
    // Bundle B Item 5: StorageEffectModel, ScheduleExplorer, FaultCampaign
    // -------------------------------------------------------------------------

    [Fact]
    public void StorageEffectModel_SetExtent_prevents_resurrection_clamps_flushedRanges_and_emits_trace_records()
    {
        // Case 1: Unflushed write -> shrink -> extend -> Flush -> SimulatePowerLoss must NOT resurrect truncated bytes.
        var trace = new EffectTraceBuffer(4096, 256);
        var model = new StorageEffectModel([], traceBuffer: trace);
        model.WriteAt(0, [0xAA, 0xBB, 0xCC, 0xDD]);
        Assert.True(model.SetExtent(2).Succeeded);
        Assert.True(model.SetExtent(4).Succeeded);
        Assert.True(model.Flush().Succeeded);
        model.SimulatePowerLoss();
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0x00, 0x00 }, model.SnapshotVisibleBytes());
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0x00, 0x00 }, model.SnapshotStableBytes());

        // TraceBuffer recorded valid CDT1 events for WriteAt, SetExtent, and Flush and decodes cleanly.
        Assert.True(trace.TryWriteTerminal([], "ok", virtualTick: 99));
        EffectTraceDecodeResult decoded = EffectTraceCodec.DecodeStream(trace.WrittenSpan);
        Assert.True(decoded.Succeeded);
        Assert.True(decoded.IsQualifiedForExactReplay);
        Assert.Contains(decoded.Records, r => r.Prefix.PayloadKind == EffectPayloadKind.DecisionWitness
            && EffectTraceCodec.TryDecodeDecisionWitnessPayload(r.Payload.Span, out DecisionWitnessPayload? dw)
            && dw!.KindLabel == "ModelSetExtent");
        Assert.Contains(decoded.Records, r => r.Prefix.PayloadKind == EffectPayloadKind.DecisionWitness
            && EffectTraceCodec.TryDecodeDecisionWitnessPayload(r.Payload.Span, out DecisionWitnessPayload? dw)
            && dw!.KindLabel == "ModelFlush");

        // Case 2: Unflushed write -> shrink -> Flush -> flushedRanges never claims bytes beyond Extent.
        var model2 = new StorageEffectModel([]);
        model2.WriteAt(0, [0x10, 0x20, 0x30, 0x40]);
        model2.WriteAt(4, [0x50, 0x60]);
        Assert.True(model2.SetExtent(3).Succeeded);
        Assert.True(model2.Flush().Succeeded);
        ModelPersistenceEvent flushEvt = Assert.Single(model2.PersistenceEvents);
        Assert.All(flushEvt.StableRanges, r => Assert.True(r.End <= 3, $"Range {r} exceeds Extent 3"));
        Assert.Equal(new byte[] { 0x10, 0x20, 0x30 }, model2.SnapshotStableBytes());

        // Case 3: Previously durable bytes -> shrink -> extend -> Flush -> SimulatePowerLoss zeroes truncated tail.
        var model3 = new StorageEffectModel([0x11, 0x22, 0x33, 0x44]);
        Assert.True(model3.SetExtent(2).Succeeded);
        Assert.True(model3.SetExtent(4).Succeeded);
        Assert.True(model3.Flush().Succeeded);
        model3.SimulatePowerLoss();
        Assert.Equal(new byte[] { 0x11, 0x22, 0x00, 0x00 }, model3.SnapshotStableBytes());

        // Case 3b (W127-F1): Durable bytes -> unflushed shrink -> sparse WriteAt beyond Extent -> Flush -> SimulatePowerLoss
        // must zero-fill the gap [2..3) instead of resurrecting truncated byte 0x33.
        var model3b = new StorageEffectModel([0x11, 0x22, 0x33, 0x44]);
        Assert.True(model3b.SetExtent(2).Succeeded);
        Assert.True(model3b.WriteAt(3, [0x99]).CompletedCleanly);
        Assert.True(model3b.Flush().Succeeded);
        model3b.SimulatePowerLoss();
        Assert.Equal(new byte[] { 0x11, 0x22, 0x00, 0x99 }, model3b.SnapshotStableBytes());
        Assert.Equal(new byte[] { 0x11, 0x22, 0x00, 0x99 }, model3b.SnapshotVisibleBytes());

        // Case 4: Failed Flush and failed SetExtent also emit Fault trace records.
        var faultTrace = new EffectTraceBuffer(4096, 256);
        var model4 = new StorageEffectModel([1, 2, 3, 4], traceBuffer: faultTrace)
        {
            FailNextFlush = true,
            FailNextExtent = true,
        };
        Assert.False(model4.Flush().Succeeded);
        Assert.False(model4.SetExtent(8).Succeeded);
        Assert.True(faultTrace.TryWriteTerminal([], "faults", virtualTick: 99));
        EffectTraceDecodeResult faultDecoded = EffectTraceCodec.DecodeStream(faultTrace.WrittenSpan);
        Assert.True(faultDecoded.Succeeded);
        Assert.Equal(2, faultDecoded.Records.Count(r => r.Prefix.EventKind == EffectTraceEventKind.Fault));
    }

    [Fact]
    public void ScheduleExplorer_marks_OwnershipPassed_false_or_OwnershipViolations_as_EvidenceFailed()
    {
        var scope = new ScheduleCampaignScope("c1", "m1", "b1", "f1");
        var limits = new ScheduleExplorationLimits(MaxTrials: 4, MaxDepth: 4);
        var c1 = new ScheduleChoiceIdentity(1, "Write", 1, "d1");

        ScheduleExplorationResult r1 = ScheduleExplorer.ExploreSchedules(scope, limits, _ => new ScheduleTrialResult
        {
            ExecutedChoices = [c1],
            RecordedEnabledChoices = [],
            OwnershipPassed = false,
            OwnershipViolations = [],
        });
        Assert.True(r1.EvidenceFailed);
        Assert.False(r1.ModelFrontierCompleted);
        Assert.Contains("OwnershipPassed", r1.EvidenceFailureReason!, StringComparison.Ordinal);

        ScheduleExplorationResult r2 = ScheduleExplorer.ExploreSchedules(scope, limits, _ => new ScheduleTrialResult
        {
            ExecutedChoices = [c1],
            RecordedEnabledChoices = [],
            OwnershipPassed = true,
            OwnershipViolations = ["Leaked page pin on page 7"],
        });
        Assert.True(r2.EvidenceFailed);
        Assert.False(r2.ModelFrontierCompleted);
        Assert.Contains("Leaked page pin on page 7", r2.EvidenceFailureReason!, StringComparison.Ordinal);
    }

    [Fact]
    public void FaultCampaign_classifies_baseline_and_verdict_failures_merges_constraints_and_skips_Once_under_Continuing()
    {
        var siteA = new FaultSite("site-a", FaultResourceClass.StorageIo, FaultActionKind.ShortProgress, "Write", 1, "a1");
        var siteB = new FaultSite("site-b", FaultResourceClass.Flush, FaultActionKind.FlushFailure, "Flush", 1, "b1");
        var step0 = new ScheduleConstraint(0, new ScheduleChoiceIdentity(1, "Write", 1, "d0"));
        var step1 = new ScheduleConstraint(1, new ScheduleChoiceIdentity(2, "Flush", 1, "d1"));

        // 1. FaultPlan.Extend merges prerequisite ScheduleConstraints by StepIndex instead of overwriting.
        FaultPlan p1 = FaultPlan.CreateSingleton(siteA, FaultMode.Once, [step0]);
        FaultPlan p2 = p1.Extend([step1], siteB, FaultMode.Once);
        Assert.Equal([step0, step1], p2.ScheduleConstraints);

        // 2. Unhealthy baseline (failing Conservation) -> EvidenceFailedContexts non-empty and IsExhaustive == false.
        FaultCampaignReport badBaseline = FaultCampaign.SweepFaults(
            new FaultCampaignLimits(MaxTrials: 8, MaxFaultDepth: 1, EnableOnceMode: true, EnableContinuingMode: false),
            _ => new FaultTrialResult
            {
                Status = FaultTrialStatus.ReachedAndExecuted,
                DiscoveredSites = [],
                Conservation = new ConservationSnapshot { UnexplainedPins = 1 },
            });
        Assert.Single(badBaseline.EvidenceFailedContexts);
        Assert.True(badBaseline.EvidenceFailedContexts[0].Plan.IsHealthyBaseline);
        Assert.False(badBaseline.IsExhaustive);

        // 3. Fault trial with Status == ReachedAndExecuted but failing Conservation or Survival -> EvidenceFailedContexts, IsExhaustive == false.
        FaultCampaignReport badTrial = FaultCampaign.SweepFaults(
            new FaultCampaignLimits(MaxTrials: 8, MaxFaultDepth: 1, EnableOnceMode: true, EnableContinuingMode: false),
            plan =>
            {
                if (plan.IsHealthyBaseline)
                {
                    return new FaultTrialResult { Status = FaultTrialStatus.ReachedAndExecuted, DiscoveredSites = [siteA] };
                }
                return new FaultTrialResult
                {
                    Status = FaultTrialStatus.ReachedAndExecuted,
                    DiscoveredSites = [],
                    Survival = new CommitSurvivalEvidence
                    {
                        ProposedRelationVersion = "v1",
                        RequiredSurvivors = ["row-1"],
                        ObservedAfterOrdinaryOpen = [],
                        ObservedAfterRepair = ["row-1"],
                    },
                };
            });
        Assert.Single(badTrial.EvidenceFailedContexts);
        Assert.False(badTrial.EvidenceFailedContexts[0].SurvivalVerdict!.Passes);
        Assert.False(badTrial.IsExhaustive);

        // 4. Continuing fault on (siteA, occ=1) rediscovering (siteA, occ=1) skips Once (and Continuing) extension cleanly.
        FaultCampaignReport continuingReport = FaultCampaign.SweepFaults(
            new FaultCampaignLimits(MaxTrials: 16, MaxFaultDepth: 2, MaxRepeatedSiteOccurrences: 2, EnableOnceMode: true, EnableContinuingMode: true),
            plan =>
            {
                if (plan.IsHealthyBaseline)
                {
                    return new FaultTrialResult { Status = FaultTrialStatus.ReachedAndExecuted, DiscoveredSites = [siteA] };
                }
                if (plan.PrerequisiteFaults.Count == 0 && plan.NextTarget?.Mode == FaultMode.Continuing)
                {
                    // Rediscovers same (siteA, occ=1) while Continuing is already active.
                    return new FaultTrialResult { Status = FaultTrialStatus.ReachedAndExecuted, DiscoveredSites = [siteA] };
                }
                return new FaultTrialResult { Status = FaultTrialStatus.ReachedAndExecuted, DiscoveredSites = [] };
            });
        Assert.True(continuingReport.IsExhaustive);
        Assert.DoesNotContain(continuingReport.VisitedPlans, v =>
            v.Plan.PrerequisiteFaults.Count == 1
            && v.Plan.PrerequisiteFaults[0].Mode == FaultMode.Continuing
            && v.Plan.NextTarget?.Site.SiteId == "site-a"
            && v.Plan.NextTarget?.Mode == FaultMode.Once);
    }

    // -------------------------------------------------------------------------
    // Bundle B Item 6: CalcDb.Evidence.Index atomic staging, Table.Key, HelpContext
    // -------------------------------------------------------------------------

    [Fact]
    public void EvidenceIndex_preserves_uint_HelpContext_enforces_Table_Key_and_stages_Build_atomically()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly indexAsm = LoadEvidenceIndexAssembly();
        Type programType = indexAsm.GetType("CalcDb.Evidence.Index.Program", throwOnError: true)!;
        Type tableType = programType.GetNestedType("Table", BindingFlags.NonPublic | BindingFlags.Public)!;
        Type colType = programType.GetNestedType("Column", BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo deriveMethod = programType.GetMethod("Derive", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo validateKeysMethod = programType.GetMethod("ValidateKeys", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo buildDdlMethod = programType.GetMethod("BuildCreateTableDdl", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo buildMethod = programType.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo verifyMethod = programType.GetMethod("Verify", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        // 1. Unsigned uint HelpContext (0xFFFFFFFFu and 0x80000001u) is preserved as DOUBLE without wrapping negative.
        string repoDir = Path.Combine(_root, "idx-repo");
        string evDir = Path.Combine(repoDir, "evidence", "r-w127");
        Directory.CreateDirectory(evDir);
        string recJson = """
            {
              "recordId": "r-w127.q1.a1",
              "probe": "r-w127/q1",
              "bookRefs": ["R-ERR-1"],
              "description": "unsigned helpContext",
              "questionKey": "qk1-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "token": "tok-hc",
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
                      "scode": "0x800A0C5B",
                      "source": { "text": "DAO" },
                      "description": { "text": "max uint helpContext" },
                      "helpContext": 4294967295
                    },
                    "errorInfo": {
                      "present": true,
                      "getErrorInfoHresult": "0x00000000",
                      "source": { "text": "DAO" },
                      "description": { "text": "high-bit uint helpContext" },
                      "helpContext": 2147483649
                    }
                  }
                ]
              }
            }
            """;
        File.WriteAllText(Path.Combine(evDir, "rec1.json"), recJson, new UTF8Encoding(false));

        object derivedTablesObj = deriveMethod.Invoke(null, [evDir, repoDir])!;
        List<object> tables = [.. ((System.Collections.IEnumerable)derivedTablesObj).Cast<object>()];
        object errorsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "ErrorChannels");
        var errRows = (List<object?[]>)errorsTable.GetType().GetProperty("Rows")!.GetValue(errorsTable)!;
        Assert.Equal(2, errRows.Count);
        Assert.Equal(4294967295.0, errRows[0][6]);
        Assert.Equal(2147483649.0, errRows[1][6]);

        // 2. BuildCreateTableDdl emits PRIMARY KEY when all key columns are ACE-indexable, and omits it for LONGTEXT keys.
        object MakeCol(string name, string ddl) => Activator.CreateInstance(colType, [name, ddl])!;
        Array MakeColArray(params object[] cols)
        {
            Array arr = Array.CreateInstance(colType, cols.Length);
            for (int i = 0; i < cols.Length; i++)
            {
                arr.SetValue(cols[i], i);
            }
            return arr;
        }
        object indexableTable = Activator.CreateInstance(tableType,
        [
            "IndexableT",
            MakeColArray(MakeCol("Id", "TEXT(64)"), MakeCol("Seq", "LONG"), MakeCol("Val", "LONGTEXT")),
            IndexableKeyColumns,
            new List<object?[]> { new object?[] { "k1", 1, "hello" } },
        ])!;
        string indexableDdl = (string)buildDdlMethod.Invoke(null, [indexableTable])!;
        Assert.Contains("PRIMARY KEY ([Id], [Seq])", indexableDdl);

        string recordsDdl = (string)buildDdlMethod.Invoke(null, [tables[0]])!;
        Assert.DoesNotContain("PRIMARY KEY", recordsDdl);

        // 3. Build + Verify round-trips unsigned HelpContext and indexable PK table cleanly.
        string dbPath = Path.Combine(_root, "index-out", "evidence-index.accdb");
        buildMethod.Invoke(null, [dbPath, derivedTablesObj]);
        Assert.True(File.Exists(dbPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(dbPath)!, "*.tmp.*"));
        int verifyExit = (int)verifyMethod.Invoke(null, [dbPath, derivedTablesObj])!;
        Assert.Equal(0, verifyExit);

        // Also build & verify the indexable PRIMARY KEY table against real ACE DAO.
        Array oneIndexableList = Array.CreateInstance(tableType, 1);
        oneIndexableList.SetValue(indexableTable, 0);
        string pkDbPath = Path.Combine(_root, "index-out", "pk-test.accdb");
        buildMethod.Invoke(null, [pkDbPath, oneIndexableList]);
        Assert.Equal(0, (int)verifyMethod.Invoke(null, [pkDbPath, oneIndexableList])!);

        // 4. Duplicate PK is refused loudly by ValidateKeys / Build, AND failed Build preserves existing .accdb at path.
        byte[] originalDbBytes = File.ReadAllBytes(dbPath);
        object dupTable = Activator.CreateInstance(tableType,
        [
            "DupT",
            MakeColArray(MakeCol("RecordId", "LONGTEXT"), MakeCol("Val", "LONG")),
            RecordIdKeyColumns,
            new List<object?[]> { new object?[] { "dup-1", 1 }, new object?[] { "dup-1", 2 } },
        ])!;
        TargetInvocationException valEx = Assert.Throws<TargetInvocationException>(() => validateKeysMethod.Invoke(null, [dupTable]));
        Assert.IsType<InvalidOperationException>(valEx.InnerException);
        Assert.Contains("Duplicate primary key", valEx.InnerException!.Message);

        Array dupList = Array.CreateInstance(tableType, 1);
        dupList.SetValue(dupTable, 0);
        TargetInvocationException buildDupEx = Assert.Throws<TargetInvocationException>(() => buildMethod.Invoke(null, [dbPath, dupList]));
        Assert.IsType<InvalidOperationException>(buildDupEx.InnerException);
        Assert.Equal(originalDbBytes, File.ReadAllBytes(dbPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(dbPath)!, "*.tmp.*"));

        // Also verify mid-build ACE SQL failure cleans up temp file and leaves existing dbPath untouched.
        object badDdlTable = Activator.CreateInstance(tableType,
        [
            "BadT",
            MakeColArray(MakeCol("C", "NOT_A_VALID_ACE_TYPE_XYZ")),
            Array.Empty<string>(),
            new List<object?[]>(),
        ])!;
        Array badList = Array.CreateInstance(tableType, 1);
        badList.SetValue(badDdlTable, 0);
        Assert.Throws<TargetInvocationException>(() => buildMethod.Invoke(null, [dbPath, badList]));
        Assert.Equal(originalDbBytes, File.ReadAllBytes(dbPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(dbPath)!, "*.tmp.*"));

        // Duplicate RecordId in JSON evidence is caught in Derive.
        File.WriteAllText(Path.Combine(evDir, "rec2.json"), recJson, new UTF8Encoding(false));
        TargetInvocationException deriveDupEx = Assert.Throws<TargetInvocationException>(() => deriveMethod.Invoke(null, [evDir, repoDir]));
        Assert.IsType<InvalidOperationException>(deriveDupEx.InnerException);
        Assert.Contains("Duplicate primary key", deriveDupEx.InnerException!.Message);
    }

    private static readonly string[] IndexableKeyColumns = ["Id", "Seq"];

    private static readonly string[] RecordIdKeyColumns = ["RecordId"];
}
