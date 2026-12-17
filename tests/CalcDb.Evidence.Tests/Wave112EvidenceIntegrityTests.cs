using System.Buffers.Binary;
using CalcDb.Evidence.Effects;

namespace CalcDb.Evidence.Tests;

/// <summary>
/// Phase 4 evidence integrity tests (II-15 §§10, 18; F-197; OR-SEAL; T-EVID-02, T-EVID-03, T-EVID-25, T-EVID-33):
/// strict SHA-256 and question-key path validation across <see cref="ArtifactStore"/>, <see cref="JobStore"/>, and
/// <see cref="OracleBroker"/>; pre-existing corrupt cache verification in <see cref="ArtifactStore.Locate"/>;
/// ordered resend delivery in <see cref="OracleBroker.Submit"/>; sibling-directory containment in
/// <see cref="Sealer"/>; and <c>CDT1</c> bounds/payload/replay hardening in <see cref="EffectTraceCodec"/>.
/// </summary>
public sealed class Wave112EvidenceIntegrityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-w112-evid-" + Guid.NewGuid().ToString("N"));

    public Wave112EvidenceIntegrityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-sha")]
    [InlineData("..\\secret")]
    [InlineData("../secret")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n")]
    public void Path_traversal_and_malformed_sha256_digests_are_rejected_across_ArtifactStore_JobStore_and_OracleBroker(string badSha)
    {
        string artifactsDir = Path.Combine(_root, "artifacts");
        string casDir = Path.Combine(_root, "cas");
        string storeDir = Path.Combine(_root, "store");
        Directory.CreateDirectory(artifactsDir);
        Directory.CreateDirectory(casDir);

        // Plant a sibling secret file that ..\secret would reach if validation were absent.
        File.WriteAllText(Path.Combine(_root, "secret"), "top-secret");
        File.WriteAllText(Path.Combine(_root, "secret.gz"), "top-secret-gz");

        var artifacts = new ArtifactStore(artifactsDir, casDir);
        Assert.Throws<ArgumentException>(() => artifacts.StoredPath(badSha));
        Assert.Throws<ArgumentException>(() => artifacts.Contains(badSha));
        Assert.Throws<ArgumentException>(() => artifacts.Locate(badSha));
        Assert.Throws<ArgumentException>(() => artifacts.OpenRead(badSha));
        Assert.Throws<ArgumentException>(() => artifacts.ReadAll(badSha));

        var store = new JobStore(storeDir, [artifacts]);
        Assert.Throws<ArgumentException>(() => store.FindContent(badSha));

        using var broker = CreateBroker(store, _ => throw new InvalidOperationException("should not run"));
        Assert.Throws<OracleProtocolException>(() => broker.Get(new GetBody(badSha, 0)));
        Assert.Throws<OracleProtocolException>(() => broker.Put(new PutBody(badSha, 0, 0, "")));

        ErrorBody? submitErr = broker.Submit(
            new ClientSubmitBody("req1", 1, true, [new SubmitItem { QuestionSha256 = badSha }]),
            new RecordingSink());
        Assert.NotNull(submitErr);
        Assert.Equal("malformed", submitErr.Code);

        // Inline Question carrying a malformed FixtureInput.Sha256 is also rejected upfront before enqueuing.
        Question badInputQuestion = MakeQuestion("bad-input") with { Inputs = [new FixtureInput("main", "db.accdb", badSha, 4096)] };
        Assert.Throws<EvidenceFormatException>(() => store.SubmitOrQuery("bad-inp", badInputQuestion, PooledAdmission.NativeEnvironment));
        ErrorBody? inlineErr = broker.Submit(
            new ClientSubmitBody("req1-inline", 1, true, [new SubmitItem { Question = badInputQuestion }]),
            new RecordingSink());
        Assert.NotNull(inlineErr);
        Assert.Equal("malformed", inlineErr.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("qk1-short")]
    [InlineData("..\\jobs\\victim")]
    [InlineData("../jobs/victim")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("qk2-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("qk1-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("qk1-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n")]
    public void Path_traversal_and_malformed_question_keys_are_rejected_by_JobStore_and_OracleBroker(string badKey)
    {
        var store = new JobStore(Path.Combine(_root, "store-qk"));
        Assert.Throws<ArgumentException>(() => store.GetQuestion(badKey));

        using var broker = CreateBroker(store, _ => throw new InvalidOperationException("should not run"));
        ErrorBody? submitErr = broker.Submit(
            new ClientSubmitBody("req2", 1, true, [new SubmitItem { QuestionKey = badKey }]),
            new RecordingSink());
        Assert.NotNull(submitErr);
        Assert.Equal("malformed", submitErr.Code);

        // Null inputs are rejected cleanly without NullReferenceException or unhandled ArgumentNullException on Broker.Put/Get.
        Assert.Throws<ArgumentException>(() => store.GetQuestion(null!));
        Assert.Throws<ArgumentException>(() => store.FindContent(null!));
        Assert.Throws<OracleProtocolException>(() => broker.Get(new GetBody(null!, 0)));
        Assert.Throws<OracleProtocolException>(() => broker.Put(new PutBody(null!, 0, 0, "")));
    }

    [Fact]
    public void OracleBroker_Get_opens_content_with_read_write_delete_sharing()
    {
        var store = new JobStore(Path.Combine(_root, "store-share"));
        byte[] content = "shared-content-bytes-for-broker-get"u8.ToArray();
        string source = Path.Combine(_root, "share.bin");
        File.WriteAllBytes(source, content);
        FixtureInput imported = store.ImportContent(source, "input", "share.bin", "test");
        string casPath = store.FindContent(imported.Sha256)!;

        using var broker = CreateBroker(store, _ => throw new InvalidOperationException("should not run"));
        using FileStream concurrentHolder = new(casPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        GetChunk? chunk = broker.Get(new GetBody(imported.Sha256, 0));
        Assert.NotNull(chunk);
        Assert.Equal(content, Convert.FromBase64String(chunk.Data));
    }

    [Fact]
    public void ArtifactStore_Locate_verifies_preexisting_cache_file_and_replaces_corrupt_or_truncated_copy()
    {
        string artifactsDir = Path.Combine(_root, "art-corrupt");
        string seedCas = Path.Combine(_root, "seed-cas");
        string freshCas = Path.Combine(_root, "fresh-cas");
        Directory.CreateDirectory(freshCas);

        byte[] expected = [.. Enumerable.Range(0, 4096).Select(i => (byte)((i * 29 + 7) & 0xFF))];
        string src = Path.Combine(_root, "good.bin");
        File.WriteAllBytes(src, expected);

        string sha = new ArtifactStore(artifactsDir, seedCas).Put(src);

        // Pre-populate freshCas/<sha> with truncated/corrupt bytes before ArtifactStore has published this path.
        string corruptCached = Path.Combine(freshCas, sha);
        File.WriteAllBytes(corruptCached, expected[..123]);

        var reader = new ArtifactStore(artifactsDir, freshCas);
        string? located = reader.Locate(sha);
        Assert.Equal(corruptCached, located);
        Assert.Equal(sha, Hashing.Sha256File(located!));
        Assert.Equal(expected, reader.ReadAll(sha));
        Assert.Empty(Directory.EnumerateFiles(freshCas, "*.tmp-*"));

        // Pre-existing valid cache file in another fresh cache dir is verified and reused without rewriting.
        string validCas = Path.Combine(_root, "valid-cas");
        Directory.CreateDirectory(validCas);
        string validCached = Path.Combine(validCas, sha);
        File.WriteAllBytes(validCached, expected);
        DateTime stampedUtc = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(validCached, stampedUtc);
        var validReader = new ArtifactStore(artifactsDir, validCas);
        Assert.Equal(validCached, validReader.Locate(sha));
        Assert.Equal(stampedUtc, File.GetLastWriteTimeUtc(validCached));
    }

    [Fact]
    public async Task OracleBroker_Submit_resend_delivers_all_prior_and_live_answers_strictly_before_Done()
    {
        var store = new JobStore(Path.Combine(_root, "store-order"));
        using var q0Done = new ManualResetEventSlim(false);
        using var releaseQ1 = new ManualResetEventSlim(false);
        int runCount = 0;

        using var broker = CreateBroker(store, token =>
        {
            int n = Interlocked.Increment(ref runCount);
            if (n == 2)
            {
                Assert.True(releaseQ1.Wait(TimeSpan.FromSeconds(10)));
            }
            AttemptRecord attempt = store.PrepareAttempt(token, "rev", "book-v1.1");
            store.MarkRunning(token);
            string dir = store.AttemptDirectory(attempt.AttemptId);
            EvidenceJson.TryCreateNew(Path.Combine(dir, "receipts", "started.json"), new StartedReceipt(attempt.AttemptId, attempt.WorkerGeneration, 77, DateTimeOffset.UtcNow));
            FakeWorker.WriteCapture(dir, attempt, session: null);
            CaptureManifest manifest = store.Seal(attempt, new OwnerReport { Launched = true, ProcessId = 77, Ownership = "fake", ExitCode = 0, ExitObserved = true });
            if (n == 1)
            {
                q0Done.Set();
            }
            return manifest;
        });
        broker.Start();

        Question q0 = MakeQuestion("ord-0");
        Question q1 = MakeQuestion("ord-1");
        var body = new ClientSubmitBody("ord", 1, true, [new SubmitItem { Question = q0 }, new SubmitItem { Question = q1 }]);

        var firstSink = new RecordingSink();
        Assert.Null(broker.Submit(body, firstSink));
        Assert.True(q0Done.Wait(TimeSpan.FromSeconds(10)), "q0 did not settle");
        Assert.True(firstSink.WaitForAnswers(1, TimeSpan.FromSeconds(10)), "first sink did not receive q0");

        // Join the in-flight request while q0 is already settled and q1 is about to finish concurrently.
        // Delay inside the resend sink's first Answer callback while releasing q1 on the worker thread so
        // without per-sink FIFO serialization, Produce(q1) would invoke Done before Answer(q0) completes.
        using var enteredPriorAnswer = new ManualResetEventSlim(false);
        var resendSink = new RecordingSink(onAnswer: (idx, _) =>
        {
            if (idx == 0)
            {
                enteredPriorAnswer.Set();
                Thread.Sleep(50);
            }
        });

        var workerTrigger = Task.Run(() =>
        {
            // Release q1 immediately as the resend joins (or right after prior Answer starts).
            enteredPriorAnswer.Wait(TimeSpan.FromMilliseconds(200));
            releaseQ1.Set();
        });

        Assert.Null(broker.Submit(body, resendSink));
        Assert.True(firstSink.DoneEvent.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(resendSink.DoneEvent.Wait(TimeSpan.FromSeconds(10)));
        await workerTrigger.WaitAsync(TimeSpan.FromSeconds(10));

        // Verify strict ordering: both Answer frames precede Done on BOTH sinks, with zero frames after Done.
        foreach (RecordingSink s in (RecordingSink[])[firstSink, resendSink])
        {
            string[] events = [.. s.Events];
            int doneIdx = Array.IndexOf(events, "done");
            Assert.Equal(events.Length - 1, doneIdx);
            Assert.Equal(2, events.Count(e => e.StartsWith("answer:", StringComparison.Ordinal)));
            Assert.Contains("answer:0", events[..doneIdx]);
            Assert.Contains("answer:1", events[..doneIdx]);
        }
    }

    [Fact]
    public void Sealer_VerifyCapture_rejects_sibling_directory_prefix_traversal_and_accepts_contained_artifact()
    {
        var store = new JobStore(Path.Combine(_root, "store-seal"));
        Question q = MakeQuestion("seal");
        store.SubmitOrQuery("job", q, PooledAdmission.NativeEnvironment);
        AttemptRecord attempt = store.PrepareAttempt("job", "rev-test", "book-v1.1");
        string attemptDir = store.AttemptDirectory(attempt.AttemptId);

        // Create sibling directory "<attemptDir>0" sharing the exact string prefix of attemptDir without a separator.
        string siblingDir = attemptDir + "0";
        Directory.CreateDirectory(siblingDir);
        string escapedFile = Path.Combine(siblingDir, "secret.bin");
        byte[] secretBytes = "outside-attempt-sibling"u8.ToArray();
        File.WriteAllBytes(escapedFile, secretBytes);

        string insideFile = Path.Combine(attemptDir, "artifacts", "inside.bin");
        byte[] insideBytes = "inside-attempt"u8.ToArray();
        File.WriteAllBytes(insideFile, insideBytes);

        string relativeEscape = Path.Combine("..", Path.GetFileName(siblingDir), "secret.bin");
        var capture = new Capture
        {
            AttemptId = attempt.AttemptId,
            WorkerGeneration = attempt.WorkerGeneration,
            QuestionKey = attempt.QuestionKey,
            Environment = SealerTests.TestEnvironment() with { AttemptDirectory = attemptDir },
            Execution = Execution.ReturnedSuccess,
            Events =
            [
                new ModulesEvent
                {
                    Seq = 1,
                    ProgramPath = "0",
                    Label = "start",
                    Complete = true,
                    BytesNeeded = 8,
                    BytesProvided = 8,
                    ModulePaths = [],
                    Identities = [],
                },
                new ModulesEvent
                {
                    Seq = 2,
                    ProgramPath = "1",
                    Label = "truncated",
                    Complete = false,
                    Deliberate = true,
                    BytesNeeded = 16,
                    BytesProvided = 8,
                    ModulePaths = [],
                    Identities = [],
                },
            ],
            Artifacts =
            [
                new ArtifactRef("inside", "test", "artifacts/inside.bin", insideBytes.Length, Hashing.Sha256Hex(insideBytes)),
                new ArtifactRef("escaped", "test", relativeEscape, secretBytes.Length, Hashing.Sha256Hex(secretBytes)),
                new ArtifactRef("rooted-inside", "test", insideFile, insideBytes.Length, Hashing.Sha256Hex(insideBytes)),
                new ArtifactRef("empty-path", "test", "   ", insideBytes.Length, Hashing.Sha256Hex(insideBytes)),
                new ArtifactRef("nul-path", "test", "artifacts/bad\0.bin", insideBytes.Length, Hashing.Sha256Hex(insideBytes)),
            ],
            CaptureErrors = [],
        };

        byte[] captureBytes = System.Text.Encoding.UTF8.GetBytes(EvidenceJson.Serialize(capture));
        File.WriteAllBytes(Path.Combine(attemptDir, "capture.json"), captureBytes);
        EvidenceJson.WriteAtomic(Path.Combine(attemptDir, "receipts", "started.json"), new StartedReceipt(attempt.AttemptId, attempt.WorkerGeneration, Environment.ProcessId, DateTimeOffset.UtcNow));
        EvidenceJson.WriteAtomic(Path.Combine(attemptDir, "receipts", "returned.json"), new ReturnedReceipt(attempt.AttemptId, attempt.WorkerGeneration, Hashing.Sha256Hex(captureBytes), captureBytes.LongLength, DateTimeOffset.UtcNow));

        CaptureManifest manifest = store.Seal(attempt, new OwnerReport { Launched = true, ProcessId = Environment.ProcessId, Ownership = "fake", ExitCode = 0, ExitObserved = true });
        Assert.False(manifest.IsComplete);
        Assert.Contains(manifest.Problems, p => p.Contains("escaped", StringComparison.Ordinal) && p.Contains("missing", StringComparison.Ordinal));
        Assert.Contains(manifest.Problems, p => p.Contains("rooted-inside", StringComparison.Ordinal) && p.Contains("missing", StringComparison.Ordinal));
        Assert.Contains(manifest.Problems, p => p.Contains("empty-path", StringComparison.Ordinal) && p.Contains("missing", StringComparison.Ordinal));
        Assert.Contains(manifest.Problems, p => p.Contains("nul-path", StringComparison.Ordinal));
        Assert.Single(manifest.Artifacts, a => a.Role == "inside");
        Assert.DoesNotContain(manifest.Artifacts, a => a.Role is "escaped" or "rooted-inside" or "empty-path" or "nul-path");
    }

    [Fact]
    public void EffectTraceBuffer_TryReserveDiagnosticBytes_and_TryWrite_are_overflow_safe()
    {
        var buf = new EffectTraceBuffer(totalCapacityBytes: 256, reservedTerminalBytes: 128, diagnosticBudgetBytes: 64);
        Assert.Throws<ArgumentOutOfRangeException>(() => buf.TryReserveDiagnosticBytes(-1, out _));
        Assert.True(buf.TryReserveDiagnosticBytes(10, out string? okErr));
        Assert.Null(okErr);

        // 10 + int.MaxValue would wrap negative under unchecked addition; subtraction check rejects cleanly.
        Assert.False(buf.TryReserveDiagnosticBytes(int.MaxValue, out string? overflowErr));
        Assert.True(buf.DiagnosticBudgetExhausted);
        Assert.NotNull(overflowErr);

        // Ordinary limit is 256 - 128 = 128 bytes: one 80-byte Empty record fits, second overflows without wraparound.
        Assert.True(buf.TryWrite(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 1, 1, 1, 1, 0, 1, EffectPayloadKind.Empty, []));
        Assert.False(buf.TryWrite(EffectTraceEventKind.Release, EffectTraceOptions.None, 2, 1, 1, 1, 0, 2, EffectPayloadKind.Empty, []));
        Assert.True(buf.Overflow);
        Assert.Equal(1UL, buf.DroppedEvents);
        Assert.True(buf.TryWriteTerminal([], "ok", virtualTick: 3));
    }

    [Fact]
    public void EffectTraceCodec_rejects_half_specified_completion_range_unknown_flags_unknown_payload_kind_and_nonempty_Empty_payload()
    {
        // Half-specified PossibleEffectStart / PossibleEffectEnd throws ArgumentException.
        Assert.Throws<ArgumentException>(() => EffectTraceCodec.EncodeCompletionReceiptPayload(
            new CompletionReceiptPayload(1, 0, 100, 100, PossibleEffectStart: 0, PossibleEffectEnd: null, "Unknown", "arg")));
        Assert.Throws<ArgumentException>(() => EffectTraceCodec.EncodeCompletionReceiptPayload(
            new CompletionReceiptPayload(1, 0, 100, 100, PossibleEffectStart: null, PossibleEffectEnd: 512, "Unknown", "arg")));

        // Unknown flags bits in CompletionReceiptPayload are rejected by TryDecode and DecodeStream.
        byte[] receiptBytes = EffectTraceCodec.EncodeCompletionReceiptPayload(
            new CompletionReceiptPayload(1, 0, 100, 100, 0, 512, "Exact", "arg"));
        Assert.True(EffectTraceCodec.TryDecodeCompletionReceiptPayload(receiptBytes, out _));
        byte[] badFlagsReceipt = receiptBytes.ToArray();
        badFlagsReceipt[12] |= 0x04;
        Assert.False(EffectTraceCodec.TryDecodeCompletionReceiptPayload(badFlagsReceipt, out _));

        byte[] badFlagsStream =
        [
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Complete, EffectTraceOptions.None, 0, 1, 1, 1, 1, 0, 1, EffectPayloadKind.CompletionReceipt, badFlagsReceipt),
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Terminal, EffectTraceOptions.None, 1, 0, 0, 0, 0, 0, 2, EffectPayloadKind.TerminalSummary, EffectTraceCodec.EncodeTerminalPayload(new TerminalTraceSummary(2, 0, false, [], "ok"))),
        ];
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, EffectTraceCodec.DecodeStream(badFlagsStream).Error!.Status);

        // Undefined EffectPayloadKind (e.g. 999) is rejected with InvalidPayloadFormat.
        byte[] unknownPayloadKindStream =
        [
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 0, 1, 1, 1, 1, 0, 1, (EffectPayloadKind)999u, []),
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Terminal, EffectTraceOptions.None, 1, 0, 0, 0, 0, 0, 2, EffectPayloadKind.TerminalSummary, EffectTraceCodec.EncodeTerminalPayload(new TerminalTraceSummary(2, 0, false, [], "ok"))),
        ];
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, EffectTraceCodec.DecodeStream(unknownPayloadKindStream).Error!.Status);

        // Non-empty payload on EffectPayloadKind.Empty (with valid zero padding) is rejected with InvalidPayloadFormat.
        byte[] nonEmptyEmptyStream =
        [
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 0, 1, 1, 1, 1, 0, 1, EffectPayloadKind.Empty, new byte[] { 1, 2, 3 }),
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Terminal, EffectTraceOptions.None, 1, 0, 0, 0, 0, 0, 2, EffectPayloadKind.TerminalSummary, EffectTraceCodec.EncodeTerminalPayload(new TerminalTraceSummary(2, 0, false, [], "ok"))),
        ];
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, EffectTraceCodec.DecodeStream(nonEmptyEmptyStream).Error!.Status);

        // TerminalSummary payload on a non-Terminal event is rejected with InvalidPayloadFormat.
        byte[] misplacedTerminalPayloadStream =
        [
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Acquire, EffectTraceOptions.None, 0, 1, 1, 1, 1, 0, 1, EffectPayloadKind.TerminalSummary, EffectTraceCodec.EncodeTerminalPayload(new TerminalTraceSummary(1, 0, false, [], "ok"))),
            .. EffectTraceCodec.EncodeRecordBytes(EffectTraceEventKind.Terminal, EffectTraceOptions.None, 1, 0, 0, 0, 0, 0, 2, EffectPayloadKind.TerminalSummary, EffectTraceCodec.EncodeTerminalPayload(new TerminalTraceSummary(2, 0, false, [], "ok"))),
        ];
        Assert.Equal(TraceDecodeStatus.InvalidPayloadFormat, EffectTraceCodec.DecodeStream(misplacedTerminalPayloadStream).Error!.Status);
    }

    [Fact]
    public void EffectTraceReplayer_rejects_duplicate_active_Submit_and_does_not_remove_active_Submit_on_divergent_Complete()
    {
        var manifest = new EffectTraceManifest("b1", "d1", "abi1", "fmt1", "em1", "c1", ["img1"], "bfs", 1, []);
        byte[] submitPayload = EffectTraceCodec.EncodeWriteSubmissionPayload(new WriteSubmissionPayload(1, 1, 0, 4096, 1, 1, 1, "arg-sub"));
        byte[] completePayload = EffectTraceCodec.EncodeCompletionReceiptPayload(new CompletionReceiptPayload(10, 0, 4096, 4096, null, null, "Exact", "arg-cmp"));

        // 1. Duplicate active Submit for the same (ResourceId, Generation, OperationId) is rejected.
        var dupBuf = new EffectTraceBuffer(1024, 160);
        Assert.True(dupBuf.TryWrite(EffectTraceEventKind.Submit, EffectTraceOptions.None, operationId: 10, ownerId: 1, resourceId: 5, generation: 2, causalEventId: 0, virtualTick: 1, EffectPayloadKind.WriteSubmission, submitPayload));
        Assert.True(dupBuf.TryWrite(EffectTraceEventKind.Submit, EffectTraceOptions.None, operationId: 10, ownerId: 1, resourceId: 5, generation: 2, causalEventId: 0, virtualTick: 2, EffectPayloadKind.WriteSubmission, submitPayload));
        Assert.True(dupBuf.TryWriteTerminal([], "ok", virtualTick: 3));

        ReplayOutcome dupOutcome = EffectTraceReplayer.VerifyAndReplay(
            manifest,
            manifest,
            dupBuf.ToArray(),
            () => 0,
            _ => [new ReadyDecision(10, EffectTraceEventKind.Submit, 1, 5, 2, "arg-sub")],
            (_, _, _) => true);
        Assert.False(dupOutcome.Succeeded);
        Assert.True(dupOutcome.IsDivergent);
        Assert.Equal(1, dupOutcome.Divergence!.StepIndex);
        Assert.Contains("Duplicate active submission", dupOutcome.Divergence.Reason, StringComparison.Ordinal);

        // 2. Complete that fails matches.Count == 1 reports ReplayDiverged with the ready-set divergence reason (not illegal completion),
        //    and unsubmitted Complete still reports illegal completion.
        var divBuf = new EffectTraceBuffer(1024, 160);
        Assert.True(divBuf.TryWrite(EffectTraceEventKind.Submit, EffectTraceOptions.None, operationId: 10, ownerId: 1, resourceId: 5, generation: 2, causalEventId: 0, virtualTick: 1, EffectPayloadKind.WriteSubmission, submitPayload));
        Assert.True(divBuf.TryWrite(EffectTraceEventKind.Complete, EffectTraceOptions.None, operationId: 10, ownerId: 1, resourceId: 5, generation: 2, causalEventId: 0, virtualTick: 2, EffectPayloadKind.CompletionReceipt, completePayload));
        Assert.True(divBuf.TryWriteTerminal([], "ok", virtualTick: 3));

        ReplayOutcome divOutcome = EffectTraceReplayer.VerifyAndReplay(
            manifest,
            manifest,
            divBuf.ToArray(),
            () => new int[1],
            step => step[0] == 0
                ? [new ReadyDecision(10, EffectTraceEventKind.Submit, 1, 5, 2, "arg-sub")]
                : [new ReadyDecision(10, EffectTraceEventKind.Complete, 1, 5, 2, "different-arg")],
            (step, _, _) => { step[0]++; return true; });
        Assert.False(divOutcome.Succeeded);
        Assert.True(divOutcome.IsDivergent);
        Assert.Equal(1, divOutcome.Divergence!.StepIndex);
        Assert.Contains("absent from ready set", divOutcome.Divergence.Reason, StringComparison.Ordinal);

        // 3. Unsubmitted Complete reports illegal completion without matching submission.
        var unsubBuf = new EffectTraceBuffer(1024, 160);
        Assert.True(unsubBuf.TryWrite(EffectTraceEventKind.Complete, EffectTraceOptions.None, operationId: 99, ownerId: 1, resourceId: 5, generation: 2, causalEventId: 0, virtualTick: 1, EffectPayloadKind.CompletionReceipt, completePayload));
        Assert.True(unsubBuf.TryWriteTerminal([], "ok", virtualTick: 2));
        ReplayOutcome unsubOutcome = EffectTraceReplayer.VerifyAndReplay(
            manifest,
            manifest,
            unsubBuf.ToArray(),
            () => 0,
            _ => [new ReadyDecision(99, EffectTraceEventKind.Complete, 1, 5, 2, "arg-cmp")],
            (_, _, _) => true);
        Assert.False(unsubOutcome.Succeeded);
        Assert.True(unsubOutcome.IsDivergent);
        Assert.Equal("Illegal completion without matching submission.", unsubOutcome.FailureReason);
    }

    private static OracleBroker CreateBroker(JobStore store, Func<string, CaptureManifest> runOwned) => new(
        store,
        new BrokerOptions
        {
            Workers = 1,
            CoolDown = TimeSpan.FromMilliseconds(20),
            HealthInterval = TimeSpan.FromSeconds(10),
            Name = "w112",
        },
        new BrokerHost
        {
            Launch = _ => new FakeWorker(1000, () => Behaviour.Answer),
            Prepare = token => store.PrepareAttempt(token, "rev", "book-v1.1"),
            RunOwned = runOwned,
        });

    private static Question MakeQuestion(string name) => new()
    {
        Probe = "test/" + name,
        BookRefs = ["T-EVID-02"],
        Description = "w112 test " + name,
        CallerSurface = "native-idispatch/x64",
        InvokeLcid = 0x0409,
        ObservationRecipe = [],
        Inputs = [],
        Program = [new ObserveModules("m-" + name)],
    };

    private sealed class RecordingSink(Action<int, BrokerAnswer>? onAnswer = null) : IAnswerSink
    {
        private readonly Lock _lock = new();
        private readonly List<string> _events = [];
        private int _answerCount;

        public ManualResetEventSlim DoneEvent { get; } = new();

        public IReadOnlyList<string> Events
        {
            get
            {
                lock (_lock)
                {
                    return [.. _events];
                }
            }
        }

        public bool WaitForAnswers(int count, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (Volatile.Read(ref _answerCount) < count)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    return false;
                }
                Thread.Sleep(5);
            }
            return true;
        }

        public void Answer(BrokerAnswer answer, EnvironmentEntry? environment)
        {
            onAnswer?.Invoke(answer.Index, answer);
            lock (_lock)
            {
                _events.Add($"answer:{answer.Index}");
            }
            Interlocked.Increment(ref _answerCount);
        }

        public void Wait(WaitBody wait)
        {
            lock (_lock)
            {
                _events.Add("wait:" + wait.Kind);
            }
        }

        public void Done(DoneBody done)
        {
            lock (_lock)
            {
                _events.Add("done");
            }
            DoneEvent.Set();
        }
    }
}
