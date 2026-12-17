using System.Collections.Concurrent;
using System.Diagnostics;
using CalcDb.Evidence.Effects;

namespace CalcDb.Evidence.Tests;

/// <summary>
/// Wave 120 evidence, broker endpoint, question validation, schedule explorer, and landing-check safety tests
/// (W-01, D-ORACLE-1, R-ORACLE-1, II-15 §§2–6, 18, T-EVID-01/25/26):
/// <list type="bullet">
/// <item><see cref="BrokerEndpoint"/> oversize-<see cref="EnvBody"/> and oversize-<see cref="BrokerAnswer"/> framing safety (never caches unsent <c>EnvId</c>, never emits dangling <c>Answer</c> or trailing <c>Done</c>, keeps pipe synchronized).</item>
/// <item><see cref="BrokerEndpoint.Dispose"/> tracking and tearing down active <c>NamedPipeServerStream</c> connections and <c>Serve</c> threads cleanly.</item>
/// <item><see cref="NativeOpen"/>, <see cref="SetReadOnly"/>, and <see cref="WriteFileBytes"/> rejecting <c>work:..</c>, <c>work:.</c>, path separators, and invalid filenames via <c>FileNames.RequireSimple</c>.</item>
/// <item><see cref="ScheduleExplorationResult.ModelFrontierCompleted"/> requiring <c>DivergentTrials.Count == 0</c> and <see cref="ScheduleExplorer.ExploreSchedules"/> validating <see cref="EnabledBranchPoint"/> consistency.</item>
/// <item><c>tools/landing-check.ps1</c> NativeAOT stamp safety when a tracked file is deleted from the working tree.</item>
/// </list>
/// </summary>
[Collection(NamedPipeBroker.Name)]
public sealed class Wave120EvidenceBrokerScheduleSafetyTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-w120-evid-" + Guid.NewGuid().ToString("N"));

    public Wave120EvidenceBrokerScheduleSafetyTests() => Directory.CreateDirectory(_root);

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
    }

    private static Question MakeQuestion(string name, string? effects = null) => new()
    {
        Probe = "test/" + name,
        BookRefs = ["R-ORACLE-1"],
        Description = "w120 broker test " + name,
        CallerSurface = "native-idispatch/x64",
        InvokeLcid = 0x0409,
        ObservationRecipe = [],
        Program = [new ObserveModules("m-" + name)],
        Effects = effects,
    };

    private static ModuleIdentity[] OversizedModules() =>
        [.. Enumerable.Range(0, 260).Select(i => new ModuleIdentity
        {
            Path = $@"C:\Program Files\Common Files\Microsoft Shared\Office16\module-{i:D4}-{new string('x', 80)}.dll",
            MappedPath = $@"C:\Program Files\Common Files\Microsoft Shared\Office16\mapped-{i:D4}-{new string('y', 80)}.dll",
            FileVersion = "16.0.20527.20196",
            ProductVersion = "16.0.20527.20196",
            FileVersionNumber = "16.0.20527.20196",
            ProductName = "Microsoft Access Database Engine",
            Length = 123456 + i,
            Sha256 = Hashing.Sha256Hex(System.Text.Encoding.UTF8.GetBytes($"mod-{i}")),
            Association = "mapped",
        })];

    private static Capture WriteCustomCapture(string dir, AttemptRecord attempt, ModuleIdentity[] modules, string[]? captureErrors = null)
    {
        var capture = new Capture
        {
            AttemptId = attempt.AttemptId,
            WorkerGeneration = attempt.WorkerGeneration,
            QuestionKey = attempt.QuestionKey,
            Environment = SealerTests.TestEnvironment(),
            Events =
            [
                new ModulesEvent
                {
                    Seq = 1,
                    ProgramPath = "0",
                    Label = "m",
                    Complete = true,
                    BytesNeeded = 8,
                    BytesProvided = 8,
                    ModulePaths = ["x"],
                    Identities = modules,
                },
                new ModulesEvent
                {
                    Seq = 2,
                    ProgramPath = "end",
                    Label = "deliberate-truncation",
                    Deliberate = true,
                    Complete = false,
                    BytesNeeded = 80,
                    BytesProvided = 8,
                    ModulePaths = ["x"],
                    Identities = [],
                },
            ],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = captureErrors ?? [],
            Session = null,
        };
        string path = Path.Combine(dir, "capture.json");
        File.WriteAllText(path, EvidenceJson.Serialize(capture));
        byte[] bytes = File.ReadAllBytes(path);
        EvidenceJson.TryCreateNew(
            Path.Combine(dir, "receipts", "returned.json"),
            new ReturnedReceipt(attempt.AttemptId, attempt.WorkerGeneration, Hashing.Sha256Hex(bytes), bytes.LongLength, DateTimeOffset.UtcNow));
        return capture;
    }

    [Fact]
    public void BrokerEndpoint_handles_oversized_EnvBody_and_BrokerAnswer_without_caching_unsent_env_or_desyncing_pipe()
    {
        ModuleIdentity[] hugeModules = OversizedModules();
        // Verify our fixture actually produces an EnvBody exceeding OracleFrames.MaxFrame (65,535 bytes).
        var probeCapture = new Capture
        {
            AttemptId = "p.a1",
            WorkerGeneration = 1,
            QuestionKey = "qk",
            Environment = SealerTests.TestEnvironment(),
            Events = [new ModulesEvent { Seq = 1, ProgramPath = "0", Label = "m", Complete = true, BytesNeeded = 8, BytesProvided = 8, ModulePaths = ["x"], Identities = hugeModules }],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
        EnvironmentEntry hugeEnv = EnvironmentEntry.Of(probeCapture);
        Assert.True(Frame.Of(FrameType.Env, new EnvBody(hugeEnv.Id(), hugeEnv)).Body.Length + 1 > OracleFrames.MaxFrame);

        var store = new JobStore(Path.Combine(_root, "store-oversize"));
        var host = new BrokerHost
        {
            Launch = _ => new FakeWorker(2000, () => Behaviour.Answer),
            Prepare = token => store.PrepareAttempt(token, "rev", "book"),
            Retain = attemptId => throw new InvalidOperationException(new string('E', 70_000)),
            RunOwned = token =>
            {
                AttemptRecord attempt = store.PrepareAttempt(token, "rev", "book");
                string probe = store.GetQuestion(attempt.QuestionKey).Probe;
                store.MarkRunning(token);
                string dir = store.AttemptDirectory(attempt.AttemptId);
                EvidenceJson.TryCreateNew(
                    Path.Combine(dir, "receipts", "started.json"),
                    new StartedReceipt(attempt.AttemptId, attempt.WorkerGeneration, 77, DateTimeOffset.UtcNow));
                if (probe.Contains("big-env", StringComparison.Ordinal))
                {
                    WriteCustomCapture(dir, attempt, hugeModules);
                }
                else
                {
                    WriteCustomCapture(dir, attempt, []);
                }
                return store.Seal(attempt, new OwnerReport { Launched = true, ProcessId = 77, Ownership = "fake", ExitCode = 0, ExitObserved = true });
            },
        };

        string pipe = "calcdb-w120-oversize-" + Guid.NewGuid().ToString("N")[..12];
        using var broker = new OracleBroker(store, new BrokerOptions
        {
            Workers = 1,
            CoolDown = TimeSpan.FromMilliseconds(50),
            HealthInterval = TimeSpan.FromMilliseconds(100),
            Name = "ov",
        }, host);
        using var endpoint = new BrokerEndpoint(broker, pipe);
        endpoint.Start();
        broker.Start();

        using BrokerClient client = BrokerClient.Connect(pipe, TimeSpan.FromSeconds(10), "w120-oversize");

        // 1. Oversized EnvBody on a 2-question submit: client receives ONE FrameType.Error ("protocol") with no
        //    dangling Answer referencing an unsent EnvId and no stray Done frame desynchronizing the pipe.
        client.Send(FrameType.Submit, new ClientSubmitBody("ov-env", 1, false,
        [
            new SubmitItem { Question = MakeQuestion("big-env-1") },
            new SubmitItem { Question = MakeQuestion("normal-2") },
        ]));

        Received first = client.Receive(Wait);
        Assert.Equal(ReceiveStatus.Frame, first.Status);
        Assert.Equal(FrameType.Error, first.Frame.Type);
        ErrorBody envErr = first.Frame.Parse<ErrorBody>();
        Assert.Equal("protocol", envErr.Code);
        Assert.Equal("ov-env", envErr.Id);
        Assert.Equal(1, envErr.Seq);

        // Immediately sending Status on the same connection must get FrameType.Status (zero stray Answer/Done frames!).
        BrokerStatus statusAfterEnvErr = client.Status(Wait);
        Assert.Equal(Environment.ProcessId, statusAfterEnvErr.ProcessId);

        // 2. Resubmitting the SAME oversized envId must STILL emit FrameType.Error (never cached in _envs after failed write!).
        client.Send(FrameType.Submit, new ClientSubmitBody("ov-env-repeat", 1, false,
        [
            new SubmitItem { Question = MakeQuestion("big-env-repeat") },
        ])
        { NoCache = true });

        Received repeat = client.Receive(Wait);
        Assert.Equal(ReceiveStatus.Frame, repeat.Status);
        Assert.Equal(FrameType.Error, repeat.Frame.Type);
        Assert.Equal("protocol", repeat.Frame.Parse<ErrorBody>().Code);
        Assert.Equal(Environment.ProcessId, client.Status(Wait).ProcessId);

        // 3. Oversized BrokerAnswer (Capture = "record" with Retain throwing >65KB message appended to Problems,
        //    alongside a normal EnvironmentEntry): emits ONE FrameType.Error, NO orphan Env, NO Answer, NO Done, and pipe stays synced.
        client.Send(FrameType.Submit, new ClientSubmitBody("ov-ans", 1, false,
        [
            new SubmitItem { Question = MakeQuestion("big-ans") },
        ])
        { Capture = "record" });

        Received ansErr = client.Receive(Wait);
        Assert.Equal(ReceiveStatus.Frame, ansErr.Status);
        Assert.Equal(FrameType.Error, ansErr.Frame.Type);
        Assert.Equal("protocol", ansErr.Frame.Parse<ErrorBody>().Code);
        Assert.Equal(Environment.ProcessId, client.Status(Wait).ProcessId);

        // 4. Subsequent normal submit on the same connection still completes cleanly (Env -> Answer -> Done).
        client.Send(FrameType.Submit, new ClientSubmitBody("ov-ok", 1, true,
        [
            new SubmitItem { Question = MakeQuestion("ok-after-oversize") },
        ]));
        var seenTypes = new List<FrameType>();
        while (true)
        {
            Received r = client.Receive(Wait);
            Assert.Equal(ReceiveStatus.Frame, r.Status);
            seenTypes.Add(r.Frame.Type);
            if (r.Frame.Type == FrameType.Done)
            {
                break;
            }
        }
        Assert.Equal([FrameType.Env, FrameType.Answer, FrameType.Done], seenTypes);
    }

    [Fact]
    public void BrokerEndpoint_Dispose_closes_active_connections_and_joins_serve_threads_cleanly()
    {
        var store = new JobStore(Path.Combine(_root, "store-dispose"));
        var host = new BrokerHost
        {
            Launch = _ => new FakeWorker(2100, () => Behaviour.Answer),
            Prepare = token => store.PrepareAttempt(token, "rev", "book"),
            RunOwned = token =>
            {
                AttemptRecord attempt = store.PrepareAttempt(token, "rev", "book");
                store.MarkRunning(token);
                string dir = store.AttemptDirectory(attempt.AttemptId);
                EvidenceJson.TryCreateNew(
                    Path.Combine(dir, "receipts", "started.json"),
                    new StartedReceipt(attempt.AttemptId, attempt.WorkerGeneration, 77, DateTimeOffset.UtcNow));
                WriteCustomCapture(dir, attempt, []);
                return store.Seal(attempt, new OwnerReport { Launched = true, ProcessId = 77, Ownership = "fake", ExitCode = 0, ExitObserved = true });
            },
        };

        string pipe = "calcdb-w120-dispose-" + Guid.NewGuid().ToString("N")[..12];
        using var broker = new OracleBroker(store, new BrokerOptions
        {
            Workers = 1,
            CoolDown = TimeSpan.FromMilliseconds(50),
            HealthInterval = TimeSpan.FromMilliseconds(100),
            Name = "disp",
        }, host);
        var endpoint = new BrokerEndpoint(broker, pipe);
        endpoint.Start();
        broker.Start();

        // Keep two idle clients open on the pipe without sending Done.
        using BrokerClient client1 = BrokerClient.Connect(pipe, TimeSpan.FromSeconds(10), "idle-1");
        using BrokerClient client2 = BrokerClient.Connect(pipe, TimeSpan.FromSeconds(10), "idle-2");
        Assert.Equal(Environment.ProcessId, client1.Status(Wait).ProcessId);
        Assert.Equal(Environment.ProcessId, client2.Status(Wait).ProcessId);

        var sw = Stopwatch.StartNew();
        endpoint.Dispose();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"BrokerEndpoint.Dispose took {sw.Elapsed.TotalSeconds:F2}s with idle connections.");

        // Both active clients must observe pipe closure promptly.
        Assert.Equal(ReceiveStatus.Closed, client1.Receive(TimeSpan.FromSeconds(5)).Status);
        Assert.Equal(ReceiveStatus.Closed, client2.Receive(TimeSpan.FromSeconds(5)).Status);

        // Dispose is idempotent and Start after Dispose throws ObjectDisposedException.
        endpoint.Dispose();
        Assert.Throws<ObjectDisposedException>(() => endpoint.Start());
    }

    [Theory]
    [InlineData("work:..")]
    [InlineData("work:.")]
    [InlineData("work:")]
    [InlineData("work:a/b.txt")]
    [InlineData(@"work:a\b.txt")]
    [InlineData("work:../escape.accdb")]
    [InlineData(@"work:..\escape.accdb")]
    [InlineData("work:bad\0name")]
    [InlineData("input:missing")]
    [InlineData("lock:missing")]
    [InlineData("other:file.accdb")]
    [InlineData("no-colon")]
    public void Question_Validate_rejects_traversal_and_invalid_work_references_across_native_file_ops(string badRef)
    {
        FixtureInput[] inputs = [new FixtureInput("main", "seed.accdb", new string('a', 64), 4096)];
        Operation[] ops =
        [
            new NativeOpen("h", badRef, 0x80000000, 7, 3),
            new SetReadOnly(badRef, true),
            new WriteFileBytes(badRef, "0102"),
        ];

        foreach (Operation op in ops)
        {
            Question q = MakeQuestion("bad-ref") with { Inputs = inputs, Program = [op] };
            Assert.Throws<EvidenceFormatException>(() => q.Validate());
        }
    }

    [Fact]
    public void Question_Validate_accepts_simple_work_and_known_input_and_lock_references()
    {
        FixtureInput[] inputs = [new FixtureInput("main", "seed.accdb", new string('a', 64), 4096)];
        Question q = MakeQuestion("good-ref") with
        {
            Inputs = inputs,
            Program =
            [
                new NativeOpen("h1", "work:scratch.accdb", 0x80000000, 7, 3),
                new SetReadOnly("input:main", true),
                new WriteFileBytes("lock:main", "0102"),
            ],
        };
        q.Validate();
    }

    [Fact]
    public void ScheduleExplorer_requires_zero_divergences_for_ModelFrontierCompleted_and_validates_EnabledBranchPoint()
    {
        var a = new ScheduleChoiceIdentity(1, "StepA", 1, "a");
        var b = new ScheduleChoiceIdentity(2, "StepB", 1, "b");
        var c = new ScheduleChoiceIdentity(3, "StepC", 1, "c");
        var scope = new ScheduleCampaignScope("case-w120", "model-1", "build-1", "healthy");
        var limits = new ScheduleExplorationLimits(MaxTrials: 8, MaxDepth: 4, MaxPreemptions: 2);

        // 1. Divergent trial makes ModelFrontierCompleted == false even when frontier is empty and no exclusions/failures occurred.
        ScheduleExplorationResult divRes = ScheduleExplorer.ExploreSchedules(
            scope,
            limits,
            requested => requested.Count == 0
                ? new ScheduleTrialResult
                {
                    ExecutedChoices = [a],
                    RecordedEnabledChoices = [new EnabledBranchPoint(0, a, [a, b])],
                }
                : new ScheduleTrialResult
                {
                    ExecutedChoices = [],
                    RecordedEnabledChoices = [],
                    Diverged = true,
                    DivergedAtStep = 0,
                    DivergenceReason = "b not enabled",
                });
        Assert.Empty(divRes.RemainingFrontier);
        Assert.Empty(divRes.ExcludedCombinations);
        Assert.False(divRes.HitTrialLimit);
        Assert.False(divRes.EvidenceFailed);
        Assert.Single(divRes.DivergentTrials);
        Assert.False(divRes.ModelFrontierCompleted);

        // 2. ParentExecutedCount == ExecutedChoices.Count (strict < violated) fails evidence and admits no alternatives.
        ScheduleExplorationResult atEnd = ScheduleExplorer.ExploreSchedules(
            scope,
            limits,
            _ => new ScheduleTrialResult
            {
                ExecutedChoices = [a],
                RecordedEnabledChoices = [new EnabledBranchPoint(ParentExecutedCount: 1, Chosen: b, EnabledSet: [b, c])],
            });
        Assert.True(atEnd.EvidenceFailed);
        Assert.False(atEnd.ModelFrontierCompleted);
        Assert.Empty(atEnd.RemainingFrontier);

        // 3. ExecutedChoices[ParentExecutedCount] != branch.Chosen fails evidence.
        ScheduleExplorationResult chosenMismatch = ScheduleExplorer.ExploreSchedules(
            scope,
            limits,
            _ => new ScheduleTrialResult
            {
                ExecutedChoices = [a, b],
                RecordedEnabledChoices = [new EnabledBranchPoint(ParentExecutedCount: 1, Chosen: c, EnabledSet: [b, c])],
            });
        Assert.True(chosenMismatch.EvidenceFailed);
        Assert.False(chosenMismatch.ModelFrontierCompleted);
        Assert.Contains("does not match ExecutedChoices[1]", chosenMismatch.EvidenceFailureReason, StringComparison.Ordinal);

        // 4. branch.Chosen absent from branch.EnabledSet fails evidence.
        ScheduleExplorationResult chosenNotEnabled = ScheduleExplorer.ExploreSchedules(
            scope,
            limits,
            _ => new ScheduleTrialResult
            {
                ExecutedChoices = [a, b],
                RecordedEnabledChoices = [new EnabledBranchPoint(ParentExecutedCount: 1, Chosen: b, EnabledSet: [c])],
            });
        Assert.True(chosenNotEnabled.EvidenceFailed);
        Assert.False(chosenNotEnabled.ModelFrontierCompleted);
        Assert.Contains("absent from EnabledSet", chosenNotEnabled.EvidenceFailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public void LandingCheck_script_handles_deleted_tracked_files_in_NativeAot_stamp()
    {
        string scriptPath = Path.Combine(QuestionKeyStabilityTests.Repo(), "tools", "landing-check.ps1");
        string content = File.ReadAllText(scriptPath);
        Assert.Contains("Test-Path -LiteralPath $full -PathType Leaf", content, StringComparison.Ordinal);
        Assert.Contains("<DELETED>", content, StringComparison.Ordinal);
    }

    [Fact]
    public void ConnectionSink_Close_disposes_stream_once_even_after_write_IOException()
    {
        Type sinkType = typeof(BrokerEndpoint).GetNestedType("ConnectionSink", System.Reflection.BindingFlags.NonPublic)!;
        using var failingStream = new FailingWriteStream();
        object sink = Activator.CreateInstance(sinkType, [failingStream])!;
        System.Reflection.MethodInfo sendMethod = sinkType.GetMethod("Send")!.MakeGenericMethod(typeof(SeqBody));
        System.Reflection.MethodInfo closeMethod = sinkType.GetMethod("Close")!;

        // Write fails with IOException -> marks sink closed for writes, but stream is not yet disposed.
        sendMethod.Invoke(sink, [FrameType.Pong, new SeqBody(1)]);
        Assert.Equal(0, failingStream.DisposeCount);

        // Close() must still dispose the underlying stream exactly once (no handle leak).
        closeMethod.Invoke(sink, null);
        closeMethod.Invoke(sink, null);
        Assert.Equal(1, failingStream.DisposeCount);
    }

    private sealed class FailingWriteStream : Stream
    {
        public int DisposeCount { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() => throw new IOException("broken pipe");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("broken pipe");

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
            }
            base.Dispose(disposing);
        }
    }
}
