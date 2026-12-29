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

    [WindowsOnlyFact("Requires Windows pwsh to execute tools/landing-check.ps1.")]
    public void LandingCheck_ResolveProbeEvidenceSuites_scopes_new_probes_fixtures_collating_and_referenced_folders()
    {
        string scriptPath = Path.Combine(QuestionKeyStabilityTests.Repo(), "tools", "landing-check.ps1");
        string scriptContent = File.ReadAllText(scriptPath);
        // Guard against regressing $everything back to running all 10 suites on every probe/evidence change.
        Assert.Contains("$everything = $buildFilesChanged", scriptContent, StringComparison.Ordinal);
        Assert.DoesNotContain("$everything = $buildFilesChanged -or ($probesOrEvidenceChanged", scriptContent, StringComparison.Ordinal);

        string fakeWork = Path.Combine(_root, "fake-work-probe-suites");
        Directory.CreateDirectory(Path.Combine(fakeWork, "evidence", "r-fake-999-ready-gate", "q1"));
        Directory.CreateDirectory(Path.Combine(fakeWork, "evidence", "r-fake-998-collating", "q1"));
        Directory.CreateDirectory(Path.Combine(fakeWork, "evidence", "r-fake-ref-1", "q1"));
        Directory.CreateDirectory(Path.Combine(fakeWork, "tests", "CalcDb.Sql.Tests"));
        Directory.CreateDirectory(Path.Combine(fakeWork, "tests", "CalcDb.Expressions.Tests"));
        Directory.CreateDirectory(Path.Combine(fakeWork, "tests", "CalcDb.Isam.Tests"));
        Directory.CreateDirectory(Path.Combine(fakeWork, "tests", "CalcDb.Format.Tests"));
        Directory.CreateDirectory(Path.Combine(fakeWork, "tests", "CalcDb.Storage.Tests"));

        File.WriteAllText(Path.Combine(fakeWork, "evidence", "r-fake-999-ready-gate", "q1", "q1.a1.json"), "{\"member\":\"OpenRecordset\"}");
        File.WriteAllText(Path.Combine(fakeWork, "evidence", "r-fake-998-collating", "q1", "q1.a1.json"), "{\"member\":\"CollatingOrder\"}");
        File.WriteAllText(Path.Combine(fakeWork, "evidence", "r-fake-ref-1", "q1", "q1.a1.json"), "{\"member\":\"Execute\"}");
        File.WriteAllText(Path.Combine(fakeWork, "tests", "CalcDb.Sql.Tests", "SelectReplayTests.cs"), "private static readonly string[] Folders = [\"r-fake-ref-1\"];");
        File.WriteAllText(Path.Combine(fakeWork, "tests", "CalcDb.Expressions.Tests", "OtherTests.cs"), "// cites r-fake-ref-1b only (must not false-match sibling prefix)");
        File.WriteAllText(Path.Combine(fakeWork, "tests", "CalcDb.Isam.Tests", "RollbackReplayTests.cs"), "private const string RoundDir = \"r-fake-ref-2\";");
        File.WriteAllText(Path.Combine(fakeWork, "tests", "CalcDb.Storage.Tests", "LinuxTests.cs"), "private const string Fix = \"0123456789abcdef0123456789abcdef\";");

        string psFile = Path.Combine(_root, "test-probe-suites.ps1");
        File.WriteAllText(psFile, """
            param([string] $ScriptPath, [string] $FakeWork)
            $ErrorActionPreference = 'Stop'
            $tokens = $null; $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$errors)
            if ($errors.Count -gt 0) { throw "Parse errors: $($errors -join '; ')" }
            foreach ($fn in $ast.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) {
                if ($fn.Name -eq 'Resolve-ProbeEvidenceSuites') {
                    . ([scriptblock]::Create($fn.Extent.Text))
                }
            }
            $avail = @('Com', 'Corpus', 'Evidence', 'Expressions', 'Format', 'Isam', 'Perf', 'Sql', 'Storage', 'Values')
            $cases = [ordered]@{
                newProbe    = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('probes/r-fake-999-ready-gate/q1.question.json', 'evidence/r-fake-999-ready-gate/q1/q1.a1.json', 'probes/compare-set-wide.json') -AvailableSuites $avail)
                fixtures    = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('probes/fixtures.json') -AvailableSuites $avail)
                artifacts   = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('evidence/artifacts/0123456789abcdef0123456789abcdef.gz') -AvailableSuites $avail)
                collating   = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('evidence/r-fake-998-collating/q1/q1.a1.json') -AvailableSuites $avail)
                referenced  = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('evidence/r-fake-ref-1/q1/q1.a1.json') -AvailableSuites $avail)
                folderArg   = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('probes/r-fake-ref-2') -AvailableSuites $avail)
                deletedFile = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('evidence/r-fake-999-ready-gate/gone/q1.a1.json') -AvailableSuites $avail)
                deletedDir  = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('evidence/r-fake-deleted-dir') -AvailableSuites $avail)
                emptyAvail  = @(Resolve-ProbeEvidenceSuites -WorkRoot $FakeWork -Changed @('probes/compare-set-wide.json') -AvailableSuites @('Sql'))
            }
            $cases | ConvertTo-Json -Compress
            """);

        using var doc = System.Text.Json.JsonDocument.Parse(RunPwshScript(psFile, scriptPath, fakeWork));
        static string[] ReadArr(System.Text.Json.JsonElement root, string prop) =>
            [.. root.GetProperty(prop).EnumerateArray().Select(e => e.GetString()!)];

        Assert.Equal(["Corpus", "Evidence"], ReadArr(doc.RootElement, "newProbe"));
        Assert.Equal(["Corpus", "Evidence", "Format", "Isam", "Sql"], ReadArr(doc.RootElement, "fixtures"));
        Assert.Equal(["Corpus", "Evidence", "Format", "Isam", "Sql", "Storage"], ReadArr(doc.RootElement, "artifacts"));
        Assert.Equal(["Corpus", "Evidence", "Format"], ReadArr(doc.RootElement, "collating"));
        Assert.Equal(["Corpus", "Evidence", "Sql"], ReadArr(doc.RootElement, "referenced"));
        Assert.Equal(["Corpus", "Evidence", "Isam"], ReadArr(doc.RootElement, "folderArg"));
        Assert.Equal(["Corpus", "Evidence", "Format"], ReadArr(doc.RootElement, "deletedFile"));
        Assert.Equal(["Corpus", "Evidence", "Format"], ReadArr(doc.RootElement, "deletedDir"));
        Assert.Empty(ReadArr(doc.RootElement, "emptyAvail"));
    }

    [WindowsOnlyFact("Requires Windows pwsh to execute tools/landing-check.ps1.")]
    public void LandingCheck_GetScopedBuildProjects_scopes_by_default_and_falls_back_to_full_solution_when_required()
    {
        string scriptPath = Path.Combine(QuestionKeyStabilityTests.Repo(), "tools", "landing-check.ps1");
        string psFile = Path.Combine(_root, "test-scoped-build.ps1");
        File.WriteAllText(psFile, """
            param([string] $ScriptPath)
            $ErrorActionPreference = 'Stop'
            $tokens = $null; $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$errors)
            if ($errors.Count -gt 0) { throw "Parse errors: $($errors -join '; ')" }
            foreach ($fn in $ast.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) {
                if ($fn.Name -eq 'Get-ScopedBuildProjects') {
                    . ([scriptblock]::Create($fn.Extent.Text))
                }
            }
            $projects = @{
                'CalcDb.Foundation'     = [pscustomobject]@{ Proj = 'src/CalcDb.Foundation/CalcDb.Foundation.csproj'; Refs = @() }
                'CalcDb.Sql'            = [pscustomobject]@{ Proj = 'src/CalcDb.Sql/CalcDb.Sql.csproj'; Refs = @('CalcDb.Foundation') }
                'CalcDb.Com.Dao'        = [pscustomobject]@{ Proj = 'src/CalcDb.Com.Dao/CalcDb.Com.Dao.csproj'; Refs = @('CalcDb.Sql') }
                'CalcDb.Com.Tests'      = [pscustomobject]@{ Proj = 'tests/CalcDb.Com.Tests/CalcDb.Com.Tests.csproj'; Refs = @('CalcDb.Com.Dao') }
                'CalcDb.Evidence'       = [pscustomobject]@{ Proj = 'src/CalcDb.Evidence/CalcDb.Evidence.csproj'; Refs = @() }
                'CalcDb.Oracle.Worker'  = [pscustomobject]@{ Proj = 'src/CalcDb.Oracle.Worker/CalcDb.Oracle.Worker.csproj'; Refs = @('CalcDb.Evidence') }
                'CalcDb.Oracle.Dialogs' = [pscustomobject]@{ Proj = 'src/CalcDb.Oracle.Dialogs/CalcDb.Oracle.Dialogs.csproj'; Refs = @('CalcDb.Evidence') }
                'CalcDb.Evidence.Tests' = [pscustomobject]@{ Proj = 'tests/CalcDb.Evidence.Tests/CalcDb.Evidence.Tests.csproj'; Refs = @('CalcDb.Evidence') }
                'CalcDb.Corpus'         = [pscustomobject]@{ Proj = 'src/CalcDb.Corpus/CalcDb.Corpus.csproj'; Refs = @('CalcDb.Evidence') }
                'CalcDb.Corpus.Tests'   = [pscustomobject]@{ Proj = 'tests/CalcDb.Corpus.Tests/CalcDb.Corpus.Tests.csproj'; Refs = @('CalcDb.Corpus') }
                'CalcDb.Perf'           = [pscustomobject]@{ Proj = 'src/CalcDb.Perf/CalcDb.Perf.csproj'; Refs = @('CalcDb.Foundation') }
                'CalcDb.Perf.Tests'     = [pscustomobject]@{ Proj = 'tests/CalcDb.Perf.Tests/CalcDb.Perf.Tests.csproj'; Refs = @('CalcDb.Perf') }
            }
            $closureFn = {
                param([string] $start)
                $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                $todo = [System.Collections.Generic.Stack[string]]::new(); $todo.Push($start)
                while ($todo.Count) {
                    $n = $todo.Pop()
                    if ($seen.Add($n) -and $projects.ContainsKey($n)) {
                        foreach ($r in $projects[$n].Refs) { $todo.Push($r) }
                    }
                }
                $seen
            }
            $cases = [ordered]@{
                comDefault   = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $false -Snapshot $false -QuestionCount 0 -PublishNative $false -ChangedProjects @('CalcDb.Com.Dao') -Tests @('Com') -Projects $projects -ClosureFn $closureFn
                probeDefault = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $false -Snapshot $false -QuestionCount 0 -PublishNative $false -ChangedProjects @() -Tests @('Corpus', 'Evidence') -Projects $projects -ClosureFn $closureFn
                evidDefault  = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $false -Snapshot $false -QuestionCount 0 -PublishNative $false -ChangedProjects @('CalcDb.Evidence') -Tests @('Corpus', 'Evidence') -Projects $projects -ClosureFn $closureFn -IncludeReverseDependents $true
                evidFast     = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $false -Snapshot $false -QuestionCount 0 -PublishNative $false -ChangedProjects @('CalcDb.Evidence') -Tests @('Evidence') -Projects $projects -ClosureFn $closureFn -IncludeReverseDependents $false
                everything   = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $true  -Snapshot $false -QuestionCount 0 -PublishNative $false -ChangedProjects @('CalcDb.Com.Dao') -Tests @('Com') -Projects $projects -ClosureFn $closureFn
                snapshot     = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $false -Snapshot $true  -QuestionCount 0 -PublishNative $false -ChangedProjects @('CalcDb.Com.Dao') -Tests @('Com') -Projects $projects -ClosureFn $closureFn
                questions    = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $false -Snapshot $false -QuestionCount 1 -PublishNative $false -ChangedProjects @('CalcDb.Com.Dao') -Tests @('Com') -Projects $projects -ClosureFn $closureFn
                publish      = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $false -Snapshot $false -QuestionCount 0 -PublishNative $true  -ChangedProjects @('CalcDb.Com.Dao') -Tests @('Com') -Projects $projects -ClosureFn $closureFn
                docsOnly     = Get-ScopedBuildProjects -Solution 'CalcDb.slnx' -Everything $false -Snapshot $false -QuestionCount 0 -PublishNative $false -ChangedProjects @() -Tests @() -Projects $projects -ClosureFn $closureFn
                areaFilter   = Get-ScopedBuildProjects -Solution 'CalcDb.Sql.slnf' -Everything $false -Snapshot $false -QuestionCount 0 -PublishNative $false -ChangedProjects @('CalcDb.Sql') -Tests @('Sql') -Projects $projects -ClosureFn $closureFn
            }
            $cases | ConvertTo-Json -Depth 4 -Compress
            """);

        using var doc = System.Text.Json.JsonDocument.Parse(RunPwshScript(psFile, scriptPath));
        static (bool Scoped, string[] Projects) ReadPlan(System.Text.Json.JsonElement root, string prop)
        {
            var el = root.GetProperty(prop);
            return (
                el.GetProperty("Scoped").GetBoolean(),
                [.. el.GetProperty("Projects").EnumerateArray().Select(e => e.GetString()!)]);
        }

        var comPlan = ReadPlan(doc.RootElement, "comDefault");
        Assert.True(comPlan.Scoped);
        Assert.Equal(
            [
                "src/CalcDb.Com.Dao/CalcDb.Com.Dao.csproj",
                "src/CalcDb.Foundation/CalcDb.Foundation.csproj",
                "src/CalcDb.Sql/CalcDb.Sql.csproj",
                "tests/CalcDb.Com.Tests/CalcDb.Com.Tests.csproj",
            ],
            comPlan.Projects);

        // Evidence/Corpus tests load CalcDb.Oracle.Worker dynamically by path/reflection, so probeDefault includes it.
        var probePlan = ReadPlan(doc.RootElement, "probeDefault");
        Assert.True(probePlan.Scoped);
        Assert.Equal(
            [
                "src/CalcDb.Corpus/CalcDb.Corpus.csproj",
                "src/CalcDb.Evidence/CalcDb.Evidence.csproj",
                "src/CalcDb.Oracle.Worker/CalcDb.Oracle.Worker.csproj",
                "tests/CalcDb.Corpus.Tests/CalcDb.Corpus.Tests.csproj",
                "tests/CalcDb.Evidence.Tests/CalcDb.Evidence.Tests.csproj",
            ],
            probePlan.Projects);

        // Non--Fast default landing includes unreferenced leaf executables (CalcDb.Oracle.Dialogs) depending on CalcDb.Evidence.
        var evidDefaultPlan = ReadPlan(doc.RootElement, "evidDefault");
        Assert.True(evidDefaultPlan.Scoped);
        Assert.Contains("src/CalcDb.Oracle.Worker/CalcDb.Oracle.Worker.csproj", evidDefaultPlan.Projects);
        Assert.Contains("src/CalcDb.Oracle.Dialogs/CalcDb.Oracle.Dialogs.csproj", evidDefaultPlan.Projects);
        Assert.DoesNotContain("src/CalcDb.Perf/CalcDb.Perf.csproj", evidDefaultPlan.Projects);

        // -Fast iteration (-IncludeReverseDependents:$false) still builds reflection-loaded CalcDb.Oracle.Worker
        // for Evidence.Tests, while omitting unreferenced leaf executables such as CalcDb.Oracle.Dialogs.
        var evidFastPlan = ReadPlan(doc.RootElement, "evidFast");
        Assert.True(evidFastPlan.Scoped);
        Assert.Contains("src/CalcDb.Oracle.Worker/CalcDb.Oracle.Worker.csproj", evidFastPlan.Projects);
        Assert.DoesNotContain("src/CalcDb.Oracle.Dialogs/CalcDb.Oracle.Dialogs.csproj", evidFastPlan.Projects);

        foreach (string fullCase in new[] { "everything", "snapshot", "questions", "publish", "docsOnly", "areaFilter" })
        {
            var plan = ReadPlan(doc.RootElement, fullCase);
            Assert.False(plan.Scoped, $"Expected full-solution fallback for '{fullCase}'.");
            Assert.Equal(12, plan.Projects.Length);
        }
    }

    private static string RunPwshScript(string psFile, params string[] args)
    {
        var psi = new ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(psFile);
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start pwsh.");
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            Assert.Fail("pwsh helper test timed out.");
        }
        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();
        Assert.True(proc.ExitCode == 0, $"pwsh exited {proc.ExitCode}: {stderr}\n{stdout}");
        return stdout.Trim();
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
