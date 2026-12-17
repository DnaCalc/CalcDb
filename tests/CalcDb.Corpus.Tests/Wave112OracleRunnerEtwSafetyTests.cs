using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Oracle.Runner;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Phase 4 safety tests for Oracle Runner, Dialogs, and ETW Recorder
/// (I-15, II-15, W-01/capture-core, D-ORACLE-1, R-ORACLE-1, OR-OWN, OR-DESKTOP, OR-SEAL, OR-REUSE, R-CRASH-1).
/// </summary>
public sealed class Wave112OracleRunnerEtwSafetyTests : IDisposable
{
    // Retained empty ACE ACCDB images differing only in ACE clock fields (r-fmt-1/create-accdb-empty, r-cat-1/create-accdb-empty).
    private const string FmtEmptySha = "c1e6c777efb0a240a6929e3d9d410e7ef32152e60cd01e620b0b0cfa71d44559";
    private const string CatEmptySha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-w112-runner-" + Guid.NewGuid().ToString("N"));

    public Wave112OracleRunnerEtwSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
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

    private static string FindEtwRecorderExe(string repoRoot)
    {
        string preferredConfig = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string otherConfig = preferredConfig == "Release" ? "Debug" : "Release";
        foreach (string config in new[] { preferredConfig, otherConfig })
        {
            string candidate = Path.Combine(repoRoot, "tools", "CalcDb.EtwRecorder", "bin", config, "net11.0-windows", "win-x64", "calcdb-etw-recorder.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException("calcdb-etw-recorder.exe not found under tools/CalcDb.EtwRecorder/bin.");
    }

    [SupportedOSPlatform("windows")]
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("", "\"\"")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("a\tb", "\"a\tb\"")]
    [InlineData(@"C:\dir\", @"C:\dir\")]
    [InlineData(@"C:\Program Files\", "\"C:\\Program Files\\\\\"")]
    [InlineData(@"C:\Program Files\\", "\"C:\\Program Files\\\\\\\\\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    [InlineData("a\\\\\"b\\", "\"a\\\\\\\\\\\"b\\\\\"")]
    [InlineData("\\\"", "\"\\\\\\\"\"")]
    [InlineData("\"\"", "\"\\\"\\\"\"")]
    public void PrivateDesktop_Quote_matches_exact_CommandLineToArgvW_rules(string input, string expectedQuoted)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string quoted = PrivateDesktop.Quote(input);
        Assert.Equal(expectedQuoted, quoted);

        string[] parsed = ParseWindowsCommandLine("worker.exe " + quoted);
        Assert.Equal(2, parsed.Length);
        Assert.Equal("worker.exe", parsed[0]);
        Assert.Equal(input, parsed[1]);
    }

    [SupportedOSPlatform("windows")]
    [Fact]
    public void PrivateDesktop_Quote_roundtrips_multi_argument_command_line_through_CommandLineToArgvW()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string[] args =
        [
            "",
            @"C:\Users\Test User\Attempt Dir\",
            @"--note=say ""hello\"" world\\",
            "tab\there",
            @"plain\path\",
            "\"quoted\"",
        ];
        string[] all = [@"C:\Program Files\CalcDb\worker.exe", .. args];
        string commandLine = string.Join(' ', all.Select(PrivateDesktop.Quote));
        string[] parsed = ParseWindowsCommandLine(commandLine);
        Assert.Equal(args.Length + 1, parsed.Length);
        Assert.Equal(@"C:\Program Files\CalcDb\worker.exe", parsed[0]);
        for (int i = 0; i < args.Length; i++)
        {
            Assert.Equal(args[i], parsed[i + 1]);
        }
    }

    [SupportedOSPlatform("windows")]
    [Fact]
    public void JobObject_CreateKillOnClose_succeeds_and_QueryProcessIds_grows_on_ERROR_MORE_DATA()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var job = OwnedWorker.JobObject.CreateKillOnClose();
        Assert.Empty(job.ProcessIds());

        // Simulate a job containing 300 processes where the first buffer (256) returns ERROR_MORE_DATA (234).
        var capacities = new List<int>();
        HashSet<int> expected = [.. Enumerable.Range(1000, 300)];
        HashSet<int> result = OwnedWorker.JobObject.QueryProcessIds(256, capacity =>
        {
            capacities.Add(capacity);
            if (capacity < expected.Count)
            {
                return (false, OwnedWorker.JobObject.ErrorMoreData, expected.Count, null);
            }
            return (true, 0, expected.Count, expected);
        });
        Assert.Equal([256, 512], capacities);
        Assert.Equal(expected, result);

        // Non-ERROR_MORE_DATA failures return empty without looping.
        int calls = 0;
        HashSet<int> denied = OwnedWorker.JobObject.QueryProcessIds(256, _ =>
        {
            calls++;
            return (false, 5 /* ERROR_ACCESS_DENIED */, 0, null);
        });
        Assert.Equal(1, calls);
        Assert.Empty(denied);
    }

    [SupportedOSPlatform("windows")]
    [Fact]
    public void PooledConnection_state_helpers_refresh_active_pids_and_reset_described_dialogs()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var pids = new HashSet<int> { 100, 200, 300 };
        // Child 200 exited, child 400 started; worker 100 stays active.
        OwnedWorker.PooledConnection.RefreshActivePids(pids, workerProcessId: 100, jobProcessIds: [100, 400]);
        Assert.Equal([100, 400], pids);

        // ResetQuestionState clears per-question state including _described and resets _pids to the worker alone.
        var onUser = new Dictionary<int, SortedSet<string>> { [100] = ["w1"] };
        var onPrivate = new Dictionary<int, SortedSet<string>> { [400] = ["w2"] };
        var described = new HashSet<(nint, string)> { ((nint)0x1234, "Microsoft Access") };
        var dialogs = new List<DialogObservation>
        {
            new() { Window = "0x1234", ProcessId = 400, Title = "Microsoft Access", ClassName = "#32770", Elements = [], Outcome = "described", SeenUtc = DateTimeOffset.UtcNow },
        };
        OwnedWorker.PooledConnection.ResetQuestionState(pids, workerProcessId: 100, onUser, onPrivate, described, dialogs);
        Assert.Equal([100], pids);
        Assert.Empty(onUser);
        Assert.Empty(onPrivate);
        Assert.Empty(described);
        Assert.Empty(dialogs);
    }

    [SupportedOSPlatform("windows")]
    [Fact]
    public void EtwBridge_RunLaunchProcess_handles_timeout_and_nonzero_exit_without_throwing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string queueDir = Path.Combine(_root, "etw-queue");
        Directory.CreateDirectory(queueDir);

        // 1. Timeout: process exceeds timeoutMs -> killed cleanly, status written, no InvalidOperationException.
        string attemptTimeout = Path.Combine(_root, "attempt-timeout");
        EtwBridge bridgeTimeout = EtwBridge.AttachPending(attemptTimeout, queueDir, "t1");
        var slowStart = new ProcessStartInfo("cmd.exe", "/c ping -n 6 127.0.0.1 >nul")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        Assert.False(bridgeTimeout.RunLaunchProcess(slowStart, timeoutMs: 250, label: "schtasks /run CalcDb-EtwRecorder"));
        string timeoutStatus = File.ReadAllText(Path.Combine(attemptTimeout, "artifacts", EtwBridge.StatusFile));
        Assert.Contains("timed out", timeoutStatus, StringComparison.Ordinal);

        // 2. Non-zero exit: records exit code and stderr.
        string attemptFail = Path.Combine(_root, "attempt-fail");
        EtwBridge bridgeFail = EtwBridge.AttachPending(attemptFail, queueDir, "t2");
        var failStart = new ProcessStartInfo("cmd.exe", "/c echo launch-err 1>&2 & exit /b 7")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        Assert.False(bridgeFail.RunLaunchProcess(failStart, timeoutMs: 5000, label: "schtasks /run CalcDb-EtwRecorder"));
        string failStatus = File.ReadAllText(Path.Combine(attemptFail, "artifacts", EtwBridge.StatusFile));
        Assert.Contains("exited 7", failStatus, StringComparison.Ordinal);
        Assert.Contains("launch-err", failStatus, StringComparison.Ordinal);

        // 3. Zero exit succeeds.
        string attemptOk = Path.Combine(_root, "attempt-ok");
        EtwBridge bridgeOk = EtwBridge.AttachPending(attemptOk, queueDir, "t3");
        var okStart = new ProcessStartInfo("cmd.exe", "/c exit /b 0")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        Assert.True(bridgeOk.RunLaunchProcess(okStart, timeoutMs: 5000, label: "schtasks /run CalcDb-EtwRecorder"));
    }

    [Fact]
    public void StopBroker_WaitForProcessExit_handles_invalid_missing_and_short_lived_pids()
    {
        Assert.True(Program.WaitForProcessExit(0, TimeSpan.FromSeconds(1)));
        Assert.True(Program.WaitForProcessExit(-1, TimeSpan.FromSeconds(1)));
        Assert.True(Program.WaitForProcessExit(int.MaxValue - 1, TimeSpan.FromSeconds(1)));

        if (OperatingSystem.IsWindows())
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit /b 0")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            })!;
            Assert.True(Program.WaitForProcessExit(proc.Id, TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public void InspectAbandoned_verifies_worker_StartedUtc_against_recycled_pids()
    {
        var receiptTime = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
        // Fresh worker: OS started 500 ms before writing started.json.
        Assert.True(Program.MatchesWorkerStartTime(receiptTime.AddMilliseconds(-500), receiptTime));
        // Pooled worker: OS started 10 minutes before writing started.json for this attempt.
        Assert.True(Program.MatchesWorkerStartTime(receiptTime.AddMinutes(-10), receiptTime));
        // Minor clock skew within 5 s tolerance.
        Assert.True(Program.MatchesWorkerStartTime(receiptTime.AddSeconds(4), receiptTime));
        // Recycled PID: new process started more than 5 s after started.json was written.
        Assert.False(Program.MatchesWorkerStartTime(receiptTime.AddSeconds(6), receiptTime));
        Assert.False(Program.MatchesWorkerStartTime(receiptTime.AddMinutes(2), receiptTime));

        // End-to-end SettleAbandoned passes StartedReceipt.StartedUtc to isWorkerAlive.
        var store = new JobStore(Path.Combine(_root, "abandoned-store"));
        var question = new Question
        {
            Probe = "r-oracle-1/abandoned-recycled-pid",
            BookRefs = ["OR-SEAL"],
            Description = "recycled worker pid test",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 0x0409,
            ObservationRecipe = [],
            Program = [new ObserveModules("m")],
        };
        string token = Program.TokenOf(question, ImplementationSelection.CalcDbEnvironment);
        store.SubmitOrQuery(token, question, ImplementationSelection.CalcDbEnvironment);
        AttemptRecord attempt = store.PrepareAttempt(token, "rev", "book");
        store.MarkRunning(token);
        DateTimeOffset workerReceiptUtc = DateTimeOffset.UtcNow.AddMinutes(-10);
        EvidenceJson.TryCreateNew(
            Path.Combine(store.AttemptDirectory(attempt.AttemptId), "receipts", "started.json"),
            new StartedReceipt(attempt.AttemptId, attempt.WorkerGeneration, 55555, workerReceiptUtc));

        // Recycled process at PID 55555 started now (10 min after receipt) -> MatchesWorkerStartTime returns false -> settles cleanly!
        DateTimeOffset recycledStartUtc = DateTimeOffset.UtcNow;
        DateTimeOffset? observedReceiptUtc = null;
        IReadOnlyList<Program.SettledAttempt> settled = Program.SettleAbandoned(
            store,
            TextWriter.Null,
            isWorkerAlive: (pid, startedUtc) =>
            {
                observedReceiptUtc = startedUtc;
                return pid == 55555 && Program.MatchesWorkerStartTime(recycledStartUtc, startedUtc);
            },
            isRunnerAlive: (_, _) => false);

        Assert.Equal(workerReceiptUtc, observedReceiptUtc);
        Program.SettledAttempt item = Assert.Single(settled);
        Assert.Equal(attempt.AttemptId, item.AttemptId);
        Assert.Equal(Execution.Uncertain, item.Manifest.Execution);
    }

    [Fact]
    public void Reuse_and_Broker_comparisons_supply_file_resolvers_for_ACE_clock_normalization()
    {
        string repoRoot = FindRepoRoot();
        ArtifactStore repoArtifacts = ArtifactStore.ForRepository(repoRoot);
        byte[] freshBytes = repoArtifacts.ReadAll(FmtEmptySha);
        byte[] reusedBytes = repoArtifacts.ReadAll(CatEmptySha);

        string storeRoot = Path.Combine(_root, "clock-store");
        string emptyArtifactsDir = Path.Combine(_root, "empty-artifacts");
        Directory.CreateDirectory(emptyArtifactsDir);
        var store = new JobStore(storeRoot);
        var retained = new ArtifactStore(emptyArtifactsDir, Path.Combine(storeRoot, "cas"));

        var question = new Question
        {
            Probe = "r-oracle-1/clock-reuse-test",
            BookRefs = ["OR-REUSE"],
            Description = "verify ACE clock normalization in reuse and broker comparisons",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 0x0409,
            ObservationRecipe = ["fileState"],
            Program = [new ObserveModules("m")],
        };

        (PooledResult freshResult, Capture freshCapture, EvidenceRecord freshRecord) =
            WriteCompletedAttempt(store, question, "fresh", freshBytes, FmtEmptySha, sessionPosition: 0);
        (PooledResult reusedResult, Capture reusedCapture, _) =
            WriteCompletedAttempt(store, question, "reused", reusedBytes, CatEmptySha, sessionPosition: 1);

        // 1. ReuseCommand.CompareReuse must normalize ACE clock fields via AttemptFiles and return Matched.
        ComparisonRecord reuseVerdict = Program.CompareReuse(store, retained, question, freshResult, reusedResult, "forward");
        Assert.Equal(ComparisonStatus.Matched, reuseVerdict.Status);
        Assert.Contains(reuseVerdict.Notes, n => n.Contains("CreationDate", StringComparison.Ordinal));

        // 2. BrokerCommand.CompareWithFresh must also normalize ACE clock fields via local store + fetchBySha.
        string freshDir = Path.Combine(_root, "fresh-retained");
        Directory.CreateDirectory(freshDir);
        File.WriteAllText(Path.Combine(freshDir, "fresh.json"), EvidenceJson.Serialize(freshRecord));

        byte[] reusedCaptureJson = Encoding.UTF8.GetBytes(EvidenceJson.Serialize(reusedCapture));
        string reusedCaptureSha = Hashing.Sha256Hex(reusedCaptureJson);
        var brokerAnswer = new BrokerAnswer
        {
            Id = "ask-1",
            Seq = 1,
            Index = 0,
            QuestionKey = question.Key(),
            Probe = question.Probe,
            Route = "pooled",
            AttemptId = reusedResult.AttemptId,
            Capture = "Complete",
            CaptureSha256 = reusedCaptureSha,
            Execution = Execution.ReturnedSuccess.ToString(),
            Position = 1,
        };

        // Case 2a: broker attempt is in the local store (AttemptFiles resolves reusedBytes).
        int mismatchesLocal = Program.CompareWithFresh(
            store,
            emptyArtifactsDir,
            [question],
            [brokerAnswer],
            freshDir,
            fetchBySha: sha => sha == reusedCaptureSha ? reusedCaptureJson : null);
        Assert.Equal(0, mismatchesLocal);

        // Case 2b: broker attempt is remote (only fetchBySha supplies candidate file bytes; repo artifacts supply oracle bytes).
        string remoteStoreRoot = Path.Combine(_root, "remote-client-store");
        var remoteStore = new JobStore(remoteStoreRoot);
        string repoArtifactsDir = Path.Combine(repoRoot, "evidence", "artifacts");
        int mismatchesRemote = Program.CompareWithFresh(
            remoteStore,
            repoArtifactsDir,
            [question],
            [brokerAnswer],
            freshDir,
            fetchBySha: sha => sha == reusedCaptureSha ? reusedCaptureJson : sha == CatEmptySha ? reusedBytes : null);
        Assert.Equal(0, mismatchesRemote);
    }

    [SupportedOSPlatform("windows")]
    [Fact]
    public void EtwRecorder_selftest_and_invalid_request_validation_succeed_without_elevation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string exe = FindEtwRecorderExe(FindRepoRoot());

        // 1. --selftest exercises FileNames, Safe(id), NormalizeDevicePrefix, reparse-point checks on every component, and SynchronizedTraceWriter.
        (int selfExit, string selfErr) = RunProcess(exe, "--selftest");
        Assert.True(selfExit == 0, $"calcdb-etw-recorder --selftest failed (exit {selfExit}): {selfErr}");
        Assert.Contains("selftest ok", selfErr, StringComparison.Ordinal);

        // 2. Null id and punctuation-only id return exit 4 cleanly without unhandled exceptions or creating "done-".
        string queueNull = Path.Combine(_root, "q-null");
        Directory.CreateDirectory(queueNull);
        File.WriteAllText(Path.Combine(queueNull, "request.json"), "{\"id\":null,\"watchDir\":\"C:\\\\x\",\"out\":\"C:\\\\x\\\\o.jsonl\"}");
        (int nullExit, _) = RunProcess(exe, $"--queue \"{queueNull}\"");
        Assert.Equal(4, nullExit);
        Assert.Empty(Directory.GetFiles(queueNull, "done-*"));

        string queuePunct = Path.Combine(_root, "q-punct");
        Directory.CreateDirectory(queuePunct);
        File.WriteAllText(Path.Combine(queuePunct, "request.json"), "{\"id\":\"!!!\",\"watchDir\":\"C:\\\\x\",\"out\":\"C:\\\\x\\\\o.jsonl\"}");
        (int punctExit, _) = RunProcess(exe, $"--queue \"{queuePunct}\"");
        Assert.Equal(4, punctExit);
        Assert.Empty(Directory.GetFiles(queuePunct, "done-*"));

        // 3. Valid id with empty watchDir or out returns exit 1 and still writes done-<id> with the reason.
        string queueWatch = Path.Combine(_root, "q-watch");
        Directory.CreateDirectory(queueWatch);
        File.WriteAllText(Path.Combine(queueWatch, "request.json"), "{\"id\":\"bad-watch\",\"watchDir\":\"\",\"out\":\"C:\\\\x\\\\o.jsonl\"}");
        (int watchExit, _) = RunProcess(exe, $"--queue \"{queueWatch}\"");
        Assert.Equal(1, watchExit);
        string doneWatch = Path.Combine(queueWatch, "done-bad-watch");
        Assert.True(File.Exists(doneWatch));
        Assert.Contains("failed: InvalidDataException:", File.ReadAllText(doneWatch), StringComparison.Ordinal);

        string queueOut = Path.Combine(_root, "q-out");
        Directory.CreateDirectory(queueOut);
        File.WriteAllText(Path.Combine(queueOut, "request.json"), "{\"id\":\"bad-out\",\"watchDir\":\"C:\\\\x\",\"out\":\"   \"}");
        (int outExit, _) = RunProcess(exe, $"--queue \"{queueOut}\"");
        Assert.Equal(1, outExit);
        string doneOut = Path.Combine(queueOut, "done-bad-out");
        Assert.True(File.Exists(doneOut));
        Assert.Contains("failed: InvalidDataException:", File.ReadAllText(doneOut), StringComparison.Ordinal);
    }

    private static (PooledResult Result, Capture Capture, EvidenceRecord Record) WriteCompletedAttempt(
        JobStore store, Question question, string suffix, byte[] dbBytes, string dbSha, int sessionPosition)
    {
        string token = $"{Program.TokenOf(question, PooledAdmission.NativeEnvironment)}.{suffix}";
        store.SubmitOrQuery(token, question, PooledAdmission.NativeEnvironment);
        AttemptRecord attempt = store.PrepareAttempt(token, "rev", "book");
        string dir = store.AttemptDirectory(attempt.AttemptId);
        string outRel = "outputs/db.accdb";
        string outFull = Path.Combine(dir, "outputs", "db.accdb");
        Directory.CreateDirectory(Path.GetDirectoryName(outFull)!);
        File.WriteAllBytes(outFull, dbBytes);

        var env = new EnvironmentReceipt
        {
            WorkerPath = "CalcDb.Oracle.Worker.exe",
            WorkerSha256 = new string('0', 64),
            ToolingRevision = "rev",
            BookRevision = "book",
            Runtime = ".NET 11",
            RuntimeVersion = "11.0.0",
            OsDescription = "Windows",
            OsVersion = "10.0",
            ProcessArchitecture = "X64",
            ProcessId = 100 + sessionPosition,
            ThreadId = 1,
            ApartmentType = "STA",
            UserDefaultLcid = 0x0409,
            ThreadLocale = 0x0409,
            AnsiCodePage = 1252,
            OemCodePage = 437,
            CurrentCulture = "en-US",
            TempPath = Path.GetTempPath(),
            AttemptDirectory = dir,
            WindowStation = "WinSta0",
            Desktop = "CalcDbOracle",
            SessionId = 1,
            UserLabel = "u",
            MachineLabel = "m",
            Elevated = false,
        };
        var artifact = new ArtifactRef("db", "output-file", outRel, dbBytes.LongLength, dbSha);
        var session = new WorkerSession
        {
            SessionId = "s-" + suffix,
            ProcessId = 100 + sessionPosition,
            Position = sessionPosition,
            Reset = "declared",
            Prehistory = [],
        };
        var capture = new Capture
        {
            AttemptId = attempt.AttemptId,
            WorkerGeneration = attempt.WorkerGeneration,
            QuestionKey = attempt.QuestionKey,
            Environment = env,
            Session = session,
            Events =
            [
                new ModulesEvent { Seq = 1, ProgramPath = "0", Label = "m", Complete = true, BytesNeeded = 8, BytesProvided = 8, ModulePaths = ["acecore.dll"], Identities = [] },
                new ModulesEvent { Seq = 2, ProgramPath = "end", Label = "deliberate-truncation", Deliberate = true, Complete = false, BytesNeeded = 80, BytesProvided = 8, ModulePaths = ["acecore.dll"], Identities = [] },
                new FilesEvent
                {
                    Seq = 3,
                    ProgramPath = "end",
                    Label = "after",
                    Files = [new FileObservation { RelativePath = outRel, Length = dbBytes.LongLength, Sha256 = dbSha, ArtifactRole = "db" }],
                },
            ],
            Artifacts = [artifact],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
        EvidenceJson.TryCreateNew(Path.Combine(dir, "receipts", "started.json"),
            new StartedReceipt(attempt.AttemptId, attempt.WorkerGeneration, 100 + sessionPosition, DateTimeOffset.UtcNow));
        EvidenceJson.TryCreateNew(Path.Combine(dir, "receipts", "session.json"), session);
        string capturePath = Path.Combine(dir, "capture.json");
        File.WriteAllText(capturePath, EvidenceJson.Serialize(capture));
        byte[] captureBytes = File.ReadAllBytes(capturePath);
        EvidenceJson.TryCreateNew(Path.Combine(dir, "receipts", "returned.json"),
            new ReturnedReceipt(attempt.AttemptId, attempt.WorkerGeneration, Hashing.Sha256Hex(captureBytes), captureBytes.LongLength, DateTimeOffset.UtcNow));

        CaptureManifest manifest = store.Seal(attempt, new OwnerReport
        {
            Participant = "a",
            Launched = true,
            ProcessId = 100 + sessionPosition,
            Ownership = "test",
            ExitCode = 0,
            ExitObserved = true,
        });
        Assert.True(manifest.IsComplete, string.Join("; ", manifest.Problems));
        var result = new PooledResult(token, null, attempt.AttemptId, manifest, session);
        var record = new EvidenceRecord
        {
            RecordId = attempt.AttemptId,
            RetainedUtc = DateTimeOffset.UtcNow,
            Probe = question.Probe,
            BookRefs = question.BookRefs,
            Description = question.Description,
            Token = token,
            QuestionKey = attempt.QuestionKey,
            Question = question,
            Manifest = manifest,
            Capture = capture,
            Artifacts = [],
        };
        return (result, capture, record);
    }

    private static (int ExitCode, string StdErr) RunProcess(string exe, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo(exe, arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        string stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(15000), $"{exe} {arguments} timed out");
        return (proc.ExitCode, stderr);
    }

    [SupportedOSPlatform("windows")]
    private static string[] ParseWindowsCommandLine(string commandLine)
    {
        nint argv = CommandLineToArgvW(commandLine, out int argc);
        Assert.NotEqual(0, argv);
        try
        {
            var result = new string[argc];
            for (int i = 0; i < argc; i++)
            {
                nint ptr = Marshal.ReadIntPtr(argv, i * nint.Size);
                result[i] = Marshal.PtrToStringUni(ptr) ?? "";
            }
            return result;
        }
        finally
        {
            _ = LocalFree(argv);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);
}
