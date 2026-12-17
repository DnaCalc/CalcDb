using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using CalcDb.Evidence;
using CalcDb.Oracle.Worker;

namespace CalcDb.Evidence.Tests;

/// <summary>
/// Deterministic regression tests for Wave 113 Track 1: Phase 4 Oracle Worker and Evidence Index safety
/// (II-15 §§4-5, 10, 23; W-01/capture-core; W-08/activation-route-matrix; R-ORACLE-1; OR-WIRE; OR-OBS; OR-REUSE;
/// R-ACT-1; R-ADO-1; R-ERR-1).
/// </summary>
public sealed class Wave113OracleWorkerIndexSafetyTests : IDisposable
{
    private const int EPointer = unchecked((int)0x80004003);
    private const int ENoInterface = unchecked((int)0x80004002);
    private const int ENotImpl = unchecked((int)0x80004001);
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid IidIConnectionPointContainer = new("B196B284-BAB4-101A-B69C-00AA00341D07");
    private static readonly Guid TestEventIid = new("11111111-2222-3333-4444-555555555555");

    private static readonly int[] SingleNamedDispId = [10];
    private static readonly int[] TwoNamedDispIds = [100, 200];

    private readonly string _tempDir = Directory.CreateTempSubdirectory("calcdb-w113-").FullName;

    public Wave113OracleWorkerIndexSafetyTests()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "inputs"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "work"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "artifacts"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "receipts"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 3 (portable): ArtifactWriter.Add disambiguation & deduplication
    // -------------------------------------------------------------------------

    [Fact]
    public void ArtifactWriter_disambiguates_mutated_repeated_labels_and_sanitized_filename_collisions()
    {
        string workFile = Path.Combine(_tempDir, "work", "loop.accdb");
        byte[] v1 = [0x01, 0x02, 0x03, 0x04];
        byte[] v2 = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE];
        byte[] v3 = [0x10, 0x20];

        var writer = new ArtifactWriter(_tempDir);
        var observer = new FileObserver(_tempDir, writer);

        // Iteration 0: first observation creates snapshot:tick:loop.accdb.
        File.WriteAllBytes(workFile, v1);
        FilesEvent ev0 = observer.Observe(seq: 1, path: "0[0].0", label: "tick", keep: true);
        FileObservation obs0 = Assert.Single(ev0.Files);
        Assert.Null(obs0.Error);
        Assert.Equal("snapshot:tick:loop.accdb", obs0.ArtifactRole);

        // Iteration 1: unchanged bytes deduplicate cleanly to the same ArtifactRef without ERROR_FILE_EXISTS.
        FilesEvent ev1 = observer.Observe(seq: 2, path: "0[1].0", label: "tick", keep: true);
        FileObservation obs1 = Assert.Single(ev1.Files);
        Assert.Null(obs1.Error);
        Assert.Equal("snapshot:tick:loop.accdb", obs1.ArtifactRole);
        Assert.Single(writer.Artifacts);

        // Iteration 2: mutated bytes under the same label produce a disambiguated #2 role and __2 filename.
        File.WriteAllBytes(workFile, v2);
        FilesEvent ev2 = observer.Observe(seq: 3, path: "0[2].0", label: "tick", keep: true);
        FileObservation obs2 = Assert.Single(ev2.Files);
        Assert.Null(obs2.Error);
        Assert.Equal("snapshot:tick:loop.accdb#2", obs2.ArtifactRole);
        Assert.Equal(2, writer.Artifacts.Count);

        // Iteration 3: two distinct roles that sanitize to the same filename keep their own roles and distinct files.
        using (var s1 = new MemoryStream(v1))
        using (var s2 = new MemoryStream(v3))
        {
            ArtifactRef a = writer.Add(s1, "snapshot:a/b:x.accdb", "file-snapshot");
            ArtifactRef b = writer.Add(s2, "snapshot:a:b:x.accdb", "file-snapshot");
            Assert.Equal("snapshot:a/b:x.accdb", a.Role);
            Assert.Equal("snapshot:a:b:x.accdb", b.Role);
            Assert.NotEqual(a.RelativePath, b.RelativePath);
            Assert.Equal(Hashing.Sha256Hex(v1), Hashing.Sha256File(Path.Combine(_tempDir, a.RelativePath)));
            Assert.Equal(Hashing.Sha256Hex(v3), Hashing.Sha256File(Path.Combine(_tempDir, b.RelativePath)));
        }

        // All recorded artifacts exist on disk with matching lengths and SHA-256 digests.
        foreach (ArtifactRef artifact in writer.Artifacts)
        {
            string full = Path.Combine(_tempDir, artifact.RelativePath);
            Assert.True(File.Exists(full), $"Expected artifact file '{full}' to exist.");
            Assert.Equal(artifact.Length, new FileInfo(full).Length);
            Assert.Equal(artifact.Sha256, Hashing.Sha256File(full));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 1: ByRef COM refcount safety, FreeByRefs, BuildArgs cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public void ByRef_object_and_array_slots_preserve_binding_refcounts_and_clean_partial_BuildArgs()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly worker = LoadWorkerAssembly();
        (AttemptRecord attempt, Question question) = MakeTestAttemptAndQuestion([]);
        using var com = new FakeComDispatch();
        using IDisposable run = CreateRun(worker, attempt, question);

        MethodInfo bindMethod = run.GetType().GetMethod("Bind", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo makeByRef = run.GetType().GetMethod("MakeByRef", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo freeByRefs = run.GetType().GetMethod("FreeByRefs", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo doInvoke = run.GetType().GetMethod("DoInvoke", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        Type byRefSlotType = run.GetType().GetNestedType("ByRefSlot", BindingFlags.NonPublic | BindingFlags.Public)!;

        // Bind fake COM object (refcount starts at 1 owned by _scope.Bound).
        bindMethod.Invoke(run, ["obj", com.Pointer]);
        Assert.Equal(1, com.RefCount);

        // 1. Untyped VT_BYREF|VT_VARIANT holding ObjectArg must AddRef on MakeByRef and leave refcount=1 after FreeByRefs.
        object byRefs = Activator.CreateInstance(typeof(List<>).MakeGenericType(byRefSlotType))!;
        _ = makeByRef.Invoke(run, [new ByRefArg(new ObjectArg("obj"), Typed: false), 0, byRefs]);
        Assert.Equal(2, com.RefCount);
        freeByRefs.Invoke(run, [byRefs]);
        Assert.Equal(1, com.RefCount);

        // 2. Typed VT_BYREF|VT_DISPATCH holding ObjectArg must AddRef on MakeByRef and release via ReleaseOwned in FreeByRefs.
        _ = makeByRef.Invoke(run, [new ByRefArg(new ObjectArg("obj"), Typed: true), 0, byRefs]);
        Assert.Equal(2, com.RefCount);
        freeByRefs.Invoke(run, [byRefs]);
        Assert.Equal(1, com.RefCount);

        // 3. Typed VT_BYREF|VT_ARRAY|VT_UI1 holding BytesArg frees its SAFEARRAY cleanly in FreeByRefs.
        _ = makeByRef.Invoke(run, [new ByRefArg(new BytesArg("01020304"), Typed: true), 0, byRefs]);
        freeByRefs.Invoke(run, [byRefs]);
        Assert.Equal(0, (int)byRefs.GetType().GetProperty("Count")!.GetValue(byRefs)!);

        // 4. Partial BuildArgs failure inside DoInvoke (invalid hex on arg 2, or invalid hex on named arg 1)
        //    must clean up earlier BSTRs and ByRefSlot AddRefs in DoInvoke's finally block so refcount returns to 1.
        TargetInvocationException tiePos = Assert.Throws<TargetInvocationException>(() =>
            doInvoke.Invoke(run, [
                "obj",
                "M",
                DispatchKind.Method,
                new Arg[] { new BstrArg("hello"), new ByRefArg(new ObjectArg("obj"), Typed: false), new BytesArg("NOT-HEX") },
                null,
                "0",
                null,
            ]));
        Assert.IsType<FormatException>(tiePos.InnerException);
        Assert.Equal(1, com.RefCount);

        TargetInvocationException tieNamed = Assert.Throws<TargetInvocationException>(() =>
            doInvoke.Invoke(run, [
                "obj",
                "M",
                DispatchKind.Method,
                new Arg[] { new ByRefArg(new ObjectArg("obj"), Typed: true) },
                null,
                "1",
                new[] { new NamedArg("a", new BstrArg("ok")), new NamedArg("b", new BytesArg("BAD-HEX")) },
            ]));
        Assert.IsType<FormatException>(tieNamed.InnerException);
        Assert.Equal(1, com.RefCount);
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 2: Run.DoOnThread apartment-local binding isolation
    // -------------------------------------------------------------------------

    [Fact]
    public void DoOnThread_isolates_outer_bindings_and_forbids_cross_apartment_invoke_or_release()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly worker = LoadWorkerAssembly();
        (AttemptRecord attempt, Question question) = MakeTestAttemptAndQuestion([]);
        using var outerCom = new FakeComDispatch();
        using IDisposable run = CreateRun(worker, attempt, question);

        MethodInfo bindMethod = run.GetType().GetMethod("Bind", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo doOnThread = run.GetType().GetMethod("DoOnThread", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo snapshotEvents = run.GetType().GetMethod("SnapshotEvents", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

        int mainThreadId = Environment.CurrentManagedThreadId;
        bindMethod.Invoke(run, ["eng", outerCom.Pointer]);
        Assert.Equal(1, outerCom.RefCount);

        var onThreadOp = new OnThread(
            Apartment: "mta",
            Body:
            [
                new Invoke("eng", "Version", DispatchKind.PropertyGet, []),
                new Release("eng"),
            ]);
        doOnThread.Invoke(run, [onThreadOp, "0"]);

        // Outer binding was never invoked or released from the MTA thread and still has RefCount == 1.
        Assert.Equal(1, outerCom.RefCount);
        Assert.Equal(0, outerCom.InvokeCount);
        Assert.DoesNotContain(outerCom.ReleaseThreadIds, tid => tid != mainThreadId);

        var events = (List<CaptureEvent>)snapshotEvents.Invoke(run, [])!;
        List<SkippedEvent> skipped = [.. events.OfType<SkippedEvent>()];
        Assert.Equal(2, skipped.Count);
        Assert.Contains("not bound", skipped[0].Reason, StringComparison.Ordinal);
        Assert.Contains("unbound 'eng'", skipped[1].Reason, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 3: Connection-point cleanup, BoundCount, and Sink.Detach
    // -------------------------------------------------------------------------

    [Fact]
    public void Run_Execute_unadvises_connections_detaches_sinks_and_clears_BoundCount_on_normal_and_abort()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly worker = LoadWorkerAssembly();
        Type runType = worker.GetType("CalcDb.Oracle.Worker.Run", throwOnError: true)!;
        MethodInfo bindMethod = runType.GetMethod("Bind", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo doAdvise = runType.GetMethod("DoAdvise", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo executeMethod = runType.GetMethod("Execute", BindingFlags.Instance | BindingFlags.Public)!;
        PropertyInfo boundCountProp = runType.GetProperty("BoundCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        // 1. Active connection is counted in BoundCount alongside bound objects.
        using (var activeCom = new FakeComDispatch())
        {
            (AttemptRecord att0, Question q0) = MakeTestAttemptAndQuestion([]);
            using IDisposable run0 = CreateRun(worker, att0, q0);
            bindMethod.Invoke(run0, ["src", activeCom.Pointer]);
            doAdvise.Invoke(run0, [new Advise("src", TestEventIid.ToString("B"), "ev0"), "0"]);
            Assert.Equal(2, (int)boundCountProp.GetValue(run0)!);
            _ = executeMethod.Invoke(run0, []);
            Assert.Equal(0, (int)boundCountProp.GetValue(run0)!);
            Assert.Equal(1, activeCom.UnadviseCount);
            Assert.Equal(0, activeCom.ConnectionPointRefCount);
            Assert.Equal(0, activeCom.RefCount);
        }

        // 2. Normal Run.Execute() path: program advises without calling Unadvise -> Execute unadvises, detaches sink,
        //    releases IConnectionPoint and bound object, and returns BoundCount == 0.
        using (var normalCom = new FakeComDispatch())
        {
            (AttemptRecord attempt, Question question) = MakeTestAttemptAndQuestion(
                [new Advise("src", TestEventIid.ToString("B"), "ev1")]);
            using IDisposable run = CreateRun(worker, attempt, question);
            bindMethod.Invoke(run, ["src", normalCom.Pointer]);

            var capture = (Capture)executeMethod.Invoke(run, [])!;

            Assert.Equal(Execution.ReturnedSuccess, capture.Execution);
            Assert.Empty(capture.CaptureErrors);
            Assert.Equal(1, normalCom.AdviseCount);
            Assert.Equal(1, normalCom.UnadviseCount);
            Assert.Equal(0, normalCom.ConnectionPointRefCount);
            Assert.Equal(0, normalCom.RefCount);
            Assert.Equal(0, (int)boundCountProp.GetValue(run)!);
            AssertSinkDetached(normalCom.LastAdvisedSinkPointer);
        }

        // 3. Abort Run.Execute() path: program advises then throws inside Invoke argument parsing -> catch block still
        //    unadvises, detaches sink, releases IConnectionPoint and bound object, and leaves BoundCount == 0.
        using (var abortCom = new FakeComDispatch())
        {
            (AttemptRecord attempt, Question question) = MakeTestAttemptAndQuestion(
            [
                new Advise("src", TestEventIid.ToString("B"), "ev1"),
                new Invoke("src", "M", DispatchKind.Method, [new BytesArg("NOT-HEX")]),
            ]);
            using IDisposable run = CreateRun(worker, attempt, question);
            bindMethod.Invoke(run, ["src", abortCom.Pointer]);

            var capture = (Capture)executeMethod.Invoke(run, [])!;

            Assert.Equal(Execution.Aborted, capture.Execution);
            Assert.Contains(capture.CaptureErrors, e => e.Contains("Worker aborted the program", StringComparison.Ordinal));
            Assert.Equal(1, abortCom.AdviseCount);
            Assert.Equal(1, abortCom.UnadviseCount);
            Assert.Equal(0, abortCom.ConnectionPointRefCount);
            Assert.Equal(0, abortCom.RefCount);
            Assert.Equal(0, (int)boundCountProp.GetValue(run)!);
            AssertSinkDetached(abortCom.LastAdvisedSinkPointer);
        }
    }

    private static void AssertSinkDetached(nint sinkPointer)
    {
        Assert.NotEqual(0, sinkPointer);
        // NativeObjects layout: [0] = vtable pointer, [1] = GCHandle to NativeObjects.Sink.
        nint handlePtr = Marshal.ReadIntPtr(sinkPointer, IntPtr.Size);
        object sink = GCHandle.FromIntPtr(handlePtr).Target!;
        Assert.Null(sink.GetType().GetField("_onInvoke", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sink));
        Assert.Null(sink.GetType().GetField("_onError", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sink));
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 4: Dispatch.CaptureArray & CaptureElements bounds overflow
    // -------------------------------------------------------------------------

    [Fact]
    public void Dispatch_CaptureElements_refuses_negative_overflow_and_oversized_bounds_without_throwing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly worker = LoadWorkerAssembly();
        Type dispatchType = worker.GetType("CalcDb.Oracle.Worker.Dispatch", throwOnError: true)!;
        MethodInfo tryCompute = dispatchType.GetMethod("TryComputeElementCount", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo captureElements = dispatchType.GetMethod("CaptureElements", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        object dispatch = Activator.CreateInstance(dispatchType, [1033])!;

        // 1. Exact boundary 20,000 is admitted; 20,001 is refused.
        Assert.True(InvokeTryCompute(tryCompute, [new ArrayBound(0, 200), new ArrayBound(0, 100)], 20_000, out long exactTotal, out _));
        Assert.Equal(20_000, exactTotal);
        Assert.False(InvokeTryCompute(tryCompute, [new ArrayBound(0, 200), new ArrayBound(0, 101)], 20_000, out _, out string? overReason));
        Assert.NotNull(overReason);

        // 2. Empty 1D array (Count == 0) is admitted with 0 elements; 0 dimensions is refused.
        Assert.True(InvokeTryCompute(tryCompute, [new ArrayBound(0, 0)], 20_000, out long emptyTotal, out _));
        Assert.Equal(0, emptyTotal);
        Assert.False(InvokeTryCompute(tryCompute, [], 20_000, out _, out _));

        // 3. Negative bound (and negative bound paired with a zero dimension) is refused cleanly.
        List<ArrayBound> negativeBounds = [new ArrayBound(5, -1)];
        Assert.False(InvokeTryCompute(tryCompute, negativeBounds, 20_000, out _, out string? negReason));
        Assert.Contains("negative", negReason!, StringComparison.OrdinalIgnoreCase);

        List<ArrayBound> hiddenNegative = [new ArrayBound(0, 0), new ArrayBound(5, -2)];
        Assert.False(InvokeTryCompute(tryCompute, hiddenNegative, 20_000, out _, out _));

        // 4. Unchecked 64-bit wraparound (2^32 * 2^32 == 0 mod 2^64) must be refused, not accepted as 0.
        List<ArrayBound> wrapBounds = [new ArrayBound(0, 4_294_967_296L), new ArrayBound(0, 4_294_967_296L)];
        Assert.False(InvokeTryCompute(tryCompute, wrapBounds, 20_000, out _, out string? wrapReason));
        Assert.Contains("exceeds", wrapReason!, StringComparison.OrdinalIgnoreCase);

        // 5. CaptureElements returns CapturedValue.Refused (never throwing ArgumentOutOfRangeException or OverflowException).
        var negCaptured = (CapturedValue)captureElements.Invoke(dispatch, [0x2000 | 3, (nint)0, (ushort)3, negativeBounds])!;
        Assert.NotNull(negCaptured.Unsupported);
        Assert.NotNull(negCaptured.Array);
        Assert.Equal(negativeBounds, negCaptured.Array!.Bounds);

        var wrapCaptured = (CapturedValue)captureElements.Invoke(dispatch, [0x2000 | 3, (nint)0, (ushort)3, wrapBounds])!;
        Assert.NotNull(wrapCaptured.Unsupported);
        Assert.NotNull(wrapCaptured.Array);
        Assert.Equal(wrapBounds, wrapCaptured.Array!.Bounds);
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 5: CalcDb.Evidence.Index Derive null guards & LONGTEXT DDL
    // -------------------------------------------------------------------------

    [Fact]
    public void EvidenceIndex_Derive_guards_null_HelpContext_and_Identities_and_uses_LONGTEXT_for_unbounded_columns()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly indexAsm = LoadEvidenceIndexAssembly();
        Type programType = indexAsm.GetType("CalcDb.Evidence.Index.Program", throwOnError: true)!;
        MethodInfo deriveMethod = programType.GetMethod("Derive", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        string repoDir = Path.Combine(_tempDir, "repo");
        string evidenceDir = Path.Combine(repoDir, "evidence", "r-w113-test");
        Directory.CreateDirectory(evidenceDir);

        string longId = "r-w113-test/" + new string('a', 300);
        string longSource = "DAO.Database." + new string('s', 400);
        string longToken = "tok-" + new string('t', 280);
        string longRole = "snapshot:iter:" + new string('r', 320);

        string json = $$"""
            {
              "recordId": "{{longId}}",
              "probe": "{{longId}}",
              "bookRefs": ["II-15"],
              "description": "null-guard test",
              "questionKey": "q-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "token": "{{longToken}}",
              "manifest": { "execution": "returned-failure", "capture": "complete", "problems": [] },
              "question": { "callerSurface": "native-idispatch/x64" },
              "artifacts": [
                { "role": "{{longRole}}", "kind": "file-snapshot", "length": 42, "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" }
              ],
              "capture": {
                "environment": { "toolingRevision": "rev-1", "bookRevision": "book-v1.1" },
                "events": [
                  {
                    "event": "invoke",
                    "seq": 1,
                    "excepInfo": {
                      "scode": "0x800A0C5B",
                      "source": { "text": "{{longSource}}" },
                      "description": { "text": "field too small test" },
                      "helpContext": null
                    }
                  },
                  {
                    "event": "modules",
                    "seq": 2,
                    "label": "after-open",
                    "complete": true,
                    "deliberate": false,
                    "identities": null
                  }
                ]
              }
            }
            """;
        File.WriteAllText(Path.Combine(evidenceDir, "rec.json"), json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var tables = ((System.Collections.IEnumerable)deriveMethod.Invoke(null, [evidenceDir, repoDir])!).Cast<object>().ToList();
        Assert.Equal(5, tables.Count);

        object recordsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "Records");
        object errorsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "ErrorChannels");
        object obsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "ModuleObservations");
        object moduleSetsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "ModuleSets");
        object artifactsTable = tables.Single(t => (string)t.GetType().GetProperty("Name")!.GetValue(t)! == "Artifacts");

        // Verify unbounded text columns use LONGTEXT so DAO error 3163 cannot trigger on long paths/sources/tokens.
        AssertColumnDdl(recordsTable, "RecordId", "LONGTEXT");
        AssertColumnDdl(recordsTable, "Probe", "LONGTEXT");
        AssertColumnDdl(recordsTable, "Token", "LONGTEXT");
        AssertColumnDdl(recordsTable, "RecordPath", "LONGTEXT");
        AssertColumnDdl(errorsTable, "Source", "LONGTEXT");
        AssertColumnDdl(moduleSetsTable, "Path", "LONGTEXT");
        AssertColumnDdl(artifactsTable, "Role", "LONGTEXT");

        // Verify null HelpContext became null (not InvalidOperationException) and 400-char Source is preserved.
        var errorRows = (List<object?[]>)errorsTable.GetType().GetProperty("Rows")!.GetValue(errorsTable)!;
        object?[] errRow = Assert.Single(errorRows);
        Assert.Equal(longSource, errRow[4]);
        Assert.Null(errRow[6]);

        // Verify null Identities produced an observation row and 0 module-set rows without ArgumentNullException.
        var obsRows = (List<object?[]>)obsTable.GetType().GetProperty("Rows")!.GetValue(obsTable)!;
        Assert.Single(obsRows);
        var setRows = (List<object?[]>)moduleSetsTable.GetType().GetProperty("Rows")!.GetValue(moduleSetsTable)!;
        Assert.Empty(setRows);
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 1: Async SinkInvoke concurrency, null-pointer checks, errors
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeObjects_and_RecordSinkCall_are_thread_safe_validate_null_pointers_and_surface_errors()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly worker = LoadWorkerAssembly();
        Type nativeObjectsType = worker.GetType("CalcDb.Oracle.Worker.NativeObjects", throwOnError: true)!;
        Type outerType = nativeObjectsType.GetNestedType("Outer", BindingFlags.NonPublic | BindingFlags.Public)!;
        Type sinkType = nativeObjectsType.GetNestedType("Sink", BindingFlags.NonPublic | BindingFlags.Public)!;

        // 1. Null out-pointer checks on Outer and Sink vtables return E_POINTER instead of AV.
        object outer = Activator.CreateInstance(outerType)!;
        nint outerPtr = (nint)outerType.GetProperty("Pointer")!.GetValue(outer)!;
        nint outerVtbl = Marshal.ReadIntPtr(outerPtr);
        var qiFn = Marshal.GetDelegateForFunctionPointer<QueryInterfaceDelegate>(Marshal.ReadIntPtr(outerVtbl, 0));
        Guid unk = IidIUnknown;
        Assert.Equal(EPointer, qiFn(outerPtr, ref unk, 0));

        var errorList = new ConcurrentBag<string>();
        Action<int, ushort, nint> throwingCallback = (_, _, _) => throw new InvalidOperationException("sink-boom");
        Action<int, Exception> errorCallback = (dispId, ex) => errorList.Add($"{dispId}:{ex.Message}");
        object errorSink = Activator.CreateInstance(sinkType, [TestEventIid, throwingCallback, errorCallback])!;
        nint errorSinkPtr = (nint)sinkType.GetProperty("Pointer")!.GetValue(errorSink)!;
        nint sinkVtbl = Marshal.ReadIntPtr(errorSinkPtr);

        var sinkQi = Marshal.GetDelegateForFunctionPointer<QueryInterfaceDelegate>(Marshal.ReadIntPtr(sinkVtbl, 0));
        var sinkGetTic = Marshal.GetDelegateForFunctionPointer<GetTypeInfoCountDelegate>(Marshal.ReadIntPtr(sinkVtbl, 3 * IntPtr.Size));
        var sinkGetTi = Marshal.GetDelegateForFunctionPointer<GetTypeInfoDelegate>(Marshal.ReadIntPtr(sinkVtbl, 4 * IntPtr.Size));
        var sinkInvoke = Marshal.GetDelegateForFunctionPointer<SinkInvokeDelegate>(Marshal.ReadIntPtr(sinkVtbl, 6 * IntPtr.Size));

        Assert.Equal(EPointer, sinkQi(errorSinkPtr, ref unk, 0));
        Assert.Equal(EPointer, sinkGetTic(errorSinkPtr, 0));
        Assert.Equal(EPointer, sinkGetTi(errorSinkPtr, 0, 1033, 0));

        // 2. SinkInvoke initializes *result = default and surfaces InvalidOperationException instead of swallowing it.
        nint resultBuf = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt64(resultBuf, 0, 0x1122334455667788L);
            Marshal.WriteInt64(resultBuf, 8, 0x0102030405060708L);
            Guid iidNull = Guid.Empty;
            int hr = sinkInvoke(errorSinkPtr, 77, ref iidNull, 1033, 1, 0, resultBuf, 0, 0);
            Assert.Equal(0, hr);
            Assert.Equal(0L, Marshal.ReadInt64(resultBuf, 0));
            Assert.Equal(0L, Marshal.ReadInt64(resultBuf, 8));
            Assert.Equal(1, (int)sinkType.GetProperty("Calls")!.GetValue(errorSink)!);
            var recordedErrors = (IReadOnlyList<string>)sinkType.GetProperty("Errors")!.GetValue(errorSink)!;
            Assert.Single(recordedErrors);
            Assert.Contains("sink-boom", recordedErrors[0], StringComparison.Ordinal);
            Assert.Contains("77:sink-boom", errorList);
        }
        finally
        {
            Marshal.FreeHGlobal(resultBuf);
        }

        // 3. Concurrent async SinkInvoke across 8 background MTA threads racing with Dispatch.IdentityOf.
        (AttemptRecord attempt, Question question) = MakeTestAttemptAndQuestion([]);
        using IDisposable run = CreateRun(worker, attempt, question);
        MethodInfo recordSinkCall = run.GetType().GetMethod(
            "RecordSinkCall",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            [typeof(string), typeof(int), typeof(ushort), typeof(nint)])!;
        MethodInfo snapshotEvents = run.GetType().GetMethod("SnapshotEvents", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo snapshotErrors = run.GetType().GetMethod("SnapshotCaptureErrors", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        object dispatch = run.GetType().GetField("_dispatch", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(run)!;
        MethodInfo identityOf = dispatch.GetType().GetMethod("IdentityOf", BindingFlags.Instance | BindingFlags.Public)!;

        // Invoke SinkInvoke with null DispParams (parameters == 0), exercising Run.RecordSinkCall + _eventLock + atomic _calls.
        object liveSink = Activator.CreateInstance(
            sinkType,
            [
                TestEventIid,
                new Action<int, ushort, nint>((dispId, flags, dp) =>
                    recordSinkCall.Invoke(run, ["async-ev", dispId, flags, dp])),
                null,
            ])!;
        nint liveSinkPtr = (nint)sinkType.GetProperty("Pointer")!.GetValue(liveSink)!;
        using var comA = new FakeComDispatch();
        using var comB = new FakeComDispatch();

        const int threadCount = 8;
        const int callsPerThread = 150;
        var startGate = new ManualResetEventSlim(false);
        var identityLabels = new ConcurrentBag<string>();
        var threadErrors = new ConcurrentBag<Exception>();
        var threads = new Thread[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            int threadIdx = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    startGate.Wait();
                    Guid iidNull = Guid.Empty;
                    for (int i = 0; i < callsPerThread; i++)
                    {
                        _ = sinkInvoke(liveSinkPtr, (threadIdx * 1000) + i, ref iidNull, 1033, 1, 0, 0, 0, 0);
                        string label = (string)identityOf.Invoke(dispatch, [(i & 1) == 0 ? comA.Pointer : comB.Pointer])!;
                        identityLabels.Add(label);
                    }
                }
                catch (Exception ex)
                {
                    threadErrors.Add(ex);
                }
            });
            threads[t].SetApartmentState(ApartmentState.MTA);
            threads[t].Start();
        }
        startGate.Set();
        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Empty(threadErrors);
        Assert.Equal(threadCount * callsPerThread, (int)sinkType.GetProperty("Calls")!.GetValue(liveSink)!);
        Assert.Empty((IReadOnlyList<string>)sinkType.GetProperty("Errors")!.GetValue(liveSink)!);
        Assert.Empty((List<string>)snapshotErrors.Invoke(run, [])!);

        var sinkEvents = ((List<CaptureEvent>)snapshotEvents.Invoke(run, [])!).OfType<SinkCallEvent>().ToList();
        Assert.Equal(threadCount * callsPerThread, sinkEvents.Count);
        Assert.Equal(sinkEvents.Count, sinkEvents.Select(e => e.Seq).Distinct().Count());
        // Only two distinct COM objects -> exactly two distinct canonical identity labels ("u1" and "u2").
        Assert.Equal(2, identityLabels.Distinct(StringComparer.Ordinal).Count());
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 2: DISPID_PROPERTYPUT with named args & unbound Arg precheck
    // -------------------------------------------------------------------------

    [Fact]
    public void Dispatch_Invoke_includes_DISPID_PROPERTYPUT_with_named_args_and_DoInvoke_skips_unbound_named_or_byref_objects()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly worker = LoadWorkerAssembly();
        Type dispatchType = worker.GetType("CalcDb.Oracle.Worker.Dispatch", throwOnError: true)!;
        Type variantType = worker.GetType("CalcDb.Oracle.Worker.Variant", throwOnError: true)!;
        object dispatch = Activator.CreateInstance(dispatchType, [1033])!;

        // 1. Verify Dispatch.Invoke passes DISPID_PROPERTYPUT (-3) at rgdispidNamedArgs[0] and RHS value at rgvarg[0]
        //    even when caller-supplied named arguments are present (COM Automation DISPPARAMS wire spec).
        using var com = new FakeComDispatch();
        Array posArgs = Array.CreateInstance(variantType, 2);
        posArgs.SetValue(MakeI4Variant(variantType, 7), 0);  // positional index arg
        posArgs.SetValue(MakeI4Variant(variantType, 42), 1); // property put RHS value (last source arg)
        Array namedArgs = Array.CreateInstance(variantType, 1);
        namedArgs.SetValue(MakeI4Variant(variantType, 99), 0);

        MethodInfo invokeMethod = dispatchType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Single(m => m.Name == "Invoke" && m.GetParameters().Length == 7);
        _ = invokeMethod.Invoke(dispatch, [com.Pointer, 5, (ushort)4 /* PropertyPut */, posArgs, Array.Empty<string>(), namedArgs, SingleNamedDispId]);

        Assert.Equal(1, com.InvokeCount);
        Assert.Equal(3u, com.LastArgCount);
        Assert.Equal(2u, com.LastNamedArgCount);
        Assert.Equal([-3, 10], com.LastNamedDispIds);
        Assert.Equal([42, 99, 7], com.LastVargI4s);

        // Also check PropertyPutRef (flags = 8) with a single RHS positional arg and 2 named args.
        Array singlePut = Array.CreateInstance(variantType, 1);
        singlePut.SetValue(MakeI4Variant(variantType, 123), 0);
        Array twoNamed = Array.CreateInstance(variantType, 2);
        twoNamed.SetValue(MakeI4Variant(variantType, 11), 0);
        twoNamed.SetValue(MakeI4Variant(variantType, 22), 1);
        _ = invokeMethod.Invoke(dispatch, [com.Pointer, 6, (ushort)8 /* PropertyPutRef */, singlePut, Array.Empty<string>(), twoNamed, TwoNamedDispIds]);

        Assert.Equal(3u, com.LastArgCount);
        Assert.Equal(3u, com.LastNamedArgCount);
        Assert.Equal([-3, 100, 200], com.LastNamedDispIds);
        Assert.Equal([123, 11, 22], com.LastVargI4s);

        // 2. Verify Run.DoInvoke recursively prechecks unbound ObjectArg in named args and ByRefArg(ObjectArg).
        (AttemptRecord attempt, Question question) = MakeTestAttemptAndQuestion([]);
        using IDisposable run = CreateRun(worker, attempt, question);
        MethodInfo bindMethod = run.GetType().GetMethod("Bind", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo doInvoke = run.GetType().GetMethod("DoInvoke", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo snapshotEvents = run.GetType().GetMethod("SnapshotEvents", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

        bindMethod.Invoke(run, ["target", com.Pointer]);

        object? r1 = doInvoke.Invoke(run, ["target", "M", DispatchKind.Method, Array.Empty<Arg>(), null, "0", new[] { new NamedArg("p", new ObjectArg("missingNamed")) }]);
        object? r2 = doInvoke.Invoke(run, ["target", "M", DispatchKind.Method, new Arg[] { new ByRefArg(new ObjectArg("missingByRef"), Typed: false) }, null, "1", null]);
        object? r3 = doInvoke.Invoke(run, ["target", "M", DispatchKind.Method, Array.Empty<Arg>(), null, "2", new[] { new NamedArg("p", new ByRefArg(new ObjectArg("missingNamedByRef"), Typed: true)) }]);

        Assert.Null(r1);
        Assert.Null(r2);
        Assert.Null(r3);
        var skipped = ((List<CaptureEvent>)snapshotEvents.Invoke(run, [])!).OfType<SkippedEvent>().ToList();
        Assert.Equal(3, skipped.Count);
        Assert.Contains("'missingNamed'", skipped[0].Reason, StringComparison.Ordinal);
        Assert.Contains("'missingByRef'", skipped[1].Reason, StringComparison.Ordinal);
        Assert.Contains("'missingNamedByRef'", skipped[2].Reason, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 3 (Windows): NativeFiles containment & LockScan guard
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeFiles_enforces_attemptDir_containment_and_guards_nonpositive_LockScan_length()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly worker = LoadWorkerAssembly();
        Type nativeFilesType = worker.GetType("CalcDb.Oracle.Worker.NativeFiles", throwOnError: true)!;
        (_, Question question) = MakeTestAttemptAndQuestion([]);
        object nativeFiles = Activator.CreateInstance(nativeFilesType, [_tempDir, question])!;
        MethodInfo resolveMethod = nativeFilesType.GetMethod("Resolve", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        MethodInfo openMethod = nativeFilesType.GetMethod("Open", BindingFlags.Instance | BindingFlags.Public)!;
        MethodInfo lockScanMethod = nativeFilesType.GetMethod("LockScan", BindingFlags.Instance | BindingFlags.Public)!;
        MethodInfo closeMethod = nativeFilesType.GetMethod("Close", BindingFlags.Instance | BindingFlags.Public)!;

        // 1. Traversal, rooted, sibling-subdir, and malformed references must be rejected.
        string[] badRefs =
        [
            "work:../escape.txt",
            @"work:..\receipts\started.json",
            @"work:C:\Windows\win.ini",
            @"work:\rooted.txt",
            "work:.",
            "work:./",
            @"work:.\",
            "work:",
            "unknown:foo.txt",
            "no-colon",
        ];
        foreach (string bad in badRefs)
        {
            TargetInvocationException tie = Assert.Throws<TargetInvocationException>(() => resolveMethod.Invoke(nativeFiles, [bad]));
            Assert.IsType<InvalidOperationException>(tie.InnerException);
        }

        // Valid relative work path resolves cleanly inside attemptDir/work/.
        object resolved = resolveMethod.Invoke(nativeFiles, ["work:locktest.bin"])!;
        Assert.Equal("work/locktest.bin", (string)resolved.GetType().GetField("Item1")!.GetValue(resolved)!);

        // 2. LockScan with Length == 0 or Length < 0 returns immediately with Probes == 0 and ScanIncomplete == false.
        string filePath = Path.Combine(_tempDir, "work", "locktest.bin");
        File.WriteAllBytes(filePath, [1, 2, 3, 4]);
        const uint GenericRead = 0x80000000;
        const uint FileShareAll = 7;
        const uint OpenExisting = 3;
        var openEvent = (HandleEvent)openMethod.Invoke(nativeFiles, [1, "0", new NativeOpen("h1", "work:locktest.bin", GenericRead, FileShareAll, OpenExisting)])!;
        Assert.True(openEvent.Success);
        try
        {
            var zeroScan = (HandleEvent)lockScanMethod.Invoke(nativeFiles, [2, "1", new NativeLockScan("h1", Start: 0, Length: 0, MaxProbes: 64)])!;
            Assert.True(zeroScan.Success);
            Assert.Equal(0, zeroScan.Probes);
            Assert.False(zeroScan.ScanIncomplete);
            Assert.Empty(zeroScan.LockedRanges!);

            var negScan = (HandleEvent)lockScanMethod.Invoke(nativeFiles, [3, "2", new NativeLockScan("h1", Start: 0, Length: -16, MaxProbes: 64)])!;
            Assert.False(negScan.Success);
            Assert.Equal(87, negScan.Win32Error);
            Assert.Equal(0, negScan.Probes);
            Assert.False(negScan.ScanIncomplete);

            var negStartZeroLen = (HandleEvent)lockScanMethod.Invoke(nativeFiles, [4, "3", new NativeLockScan("h1", Start: -10, Length: 0, MaxProbes: 64)])!;
            Assert.False(negStartZeroLen.Success);
            Assert.Equal(87, negStartZeroLen.Win32Error);
            Assert.Equal(0, negStartZeroLen.Probes);

            var overflowScan = (HandleEvent)lockScanMethod.Invoke(nativeFiles, [5, "4", new NativeLockScan("h1", Start: long.MaxValue - 4, Length: 16, MaxProbes: 64)])!;
            Assert.False(overflowScan.Success);
            Assert.Equal(87, overflowScan.Win32Error);
            Assert.Equal(0, overflowScan.Probes);
        }
        finally
        {
            _ = closeMethod.Invoke(nativeFiles, [6, "5", "h1"]);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static Assembly? s_workerAssembly;
    private static Assembly? s_indexAssembly;

    private static Assembly LoadWorkerAssembly() =>
        s_workerAssembly ??= LoadSiblingAssembly("CalcDb.Oracle.Worker", "CalcDb.Oracle.Worker.dll");

    private static Assembly LoadEvidenceIndexAssembly() =>
        s_indexAssembly ??= LoadSiblingAssembly("CalcDb.Evidence.Index", "calcdb-evidence-index.dll");

    private static Assembly LoadSiblingAssembly(string projectDirName, string dllName)
    {
        string repo = RepositoryRoot();
        string preferredConfig = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string fallbackConfig = preferredConfig == "Release" ? "Debug" : "Release";

        string primary = Path.Combine(repo, "src", projectDirName, "bin", preferredConfig, "net11.0-windows", "win-x64", dllName);
        string secondary = Path.Combine(repo, "src", projectDirName, "bin", fallbackConfig, "net11.0-windows", "win-x64", dllName);
        string resolved = File.Exists(primary) ? primary : secondary;
        Assert.True(File.Exists(resolved), $"Build {projectDirName} first; missing '{primary}' and '{secondary}'.");
        return AssemblyLoadContext.Default.LoadFromAssemblyPath(resolved);
    }

    private static string RepositoryRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Could not locate repository root containing CalcDb.slnx.");
    }

    private (AttemptRecord Attempt, Question Question) MakeTestAttemptAndQuestion(IReadOnlyList<Operation> program)
    {
        var question = new Question
        {
            Probe = "w113/unit",
            BookRefs = ["II-15"],
            Description = "Wave 113 safety test",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 1033,
            ObservationRecipe = [],
            Inputs = [],
            Program = program,
        };
        var attempt = new AttemptRecord
        {
            AttemptId = "att-" + Guid.NewGuid().ToString("N")[..8],
            Token = "tok-w113",
            QuestionKey = question.Key(),
            WorkerGeneration = 1,
            PreparedUtc = DateTimeOffset.UtcNow,
            ToolingRevision = "test",
            BookRevision = "book-v1.1",
            RunnerProcessId = Environment.ProcessId,
            RunnerStartedUtc = DateTimeOffset.UtcNow,
        };
        return (attempt, question);
    }

    private IDisposable CreateRun(Assembly worker, AttemptRecord attempt, Question question)
    {
        Type runType = worker.GetType("CalcDb.Oracle.Worker.Run", throwOnError: true)!;
        string subDir = Path.Combine(_tempDir, "run-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(subDir, "inputs"));
        Directory.CreateDirectory(Path.Combine(subDir, "work"));
        Directory.CreateDirectory(Path.Combine(subDir, "artifacts"));
        Directory.CreateDirectory(Path.Combine(subDir, "receipts"));
        return (IDisposable)Activator.CreateInstance(runType, [subDir, attempt, question, "a", null])!;
    }

    private static bool InvokeTryCompute(MethodInfo method, IReadOnlyList<ArrayBound> bounds, long maxElements, out long total, out string? refusalReason)
    {
        object?[] args = [bounds, maxElements, 0L, null];
        bool ok = (bool)method.Invoke(null, args)!;
        total = (long)args[2]!;
        refusalReason = (string?)args[3];
        return ok;
    }

    private static object MakeI4Variant(Type variantType, int value)
    {
        object v = Activator.CreateInstance(variantType)!;
        variantType.GetField("Vt")!.SetValue(v, (ushort)3);
        variantType.GetField("I4")!.SetValue(v, value);
        return v;
    }

    private static void AssertColumnDdl(object table, string columnName, string expectedDdl)
    {
        var cols = ((System.Collections.IEnumerable)table.GetType().GetProperty("Columns")!.GetValue(table)!).Cast<object>();
        object col = cols.Single(c => (string)c.GetType().GetProperty("Name")!.GetValue(c)! == columnName);
        Assert.Equal(expectedDdl, (string)col.GetType().GetProperty("Ddl")!.GetValue(col)!);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(nint self, ref Guid iid, nint ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint AddRefReleaseDelegate(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTypeInfoCountDelegate(nint self, nint pctinfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTypeInfoDelegate(nint self, uint iTInfo, int lcid, nint ppTInfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIdsOfNamesDelegate(nint self, ref Guid riid, nint rgszNames, uint cNames, int lcid, nint rgDispId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DispatchInvokeDelegate(nint self, int dispIdMember, ref Guid riid, int lcid, ushort wFlags, nint pDispParams, nint pVarResult, nint pExcepInfo, nint puArgErr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SinkInvokeDelegate(nint self, int dispId, ref Guid riid, int lcid, ushort flags, nint pDispParams, nint pVarResult, nint pExcepInfo, nint puArgErr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FindConnectionPointDelegate(nint self, ref Guid riid, nint ppCP);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdviseDelegate(nint self, nint pUnkSink, nint pdwCookie);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnadviseDelegate(nint self, uint dwCookie);

    /// <summary>
    /// Minimal native COM object implementing IUnknown, IDispatch, IConnectionPointContainer, and IConnectionPoint
    /// using pinned StdCall delegates (zero unsafe code in the portable test assembly).
    /// </summary>
    private sealed class FakeComDispatch : IDisposable
    {
        private readonly List<Delegate> _keepAlive = [];
        private readonly nint _dispVtbl;
        private readonly nint _dispObj;
        private readonly nint _cpcVtbl;
        private readonly nint _cpcObj;
        private readonly nint _cpVtbl;
        private readonly nint _cpObj;
        private int _refCount = 1;
        private int _cpRefCount;
        private int _invokeCount;
        private int _adviseCount;
        private int _unadviseCount;
        private uint _nextCookie = 100;

        public nint Pointer => _dispObj;

        public int RefCount => Volatile.Read(ref _refCount);

        public int ConnectionPointRefCount => Volatile.Read(ref _cpRefCount);

        public int InvokeCount => Volatile.Read(ref _invokeCount);

        public int AdviseCount => Volatile.Read(ref _adviseCount);

        public int UnadviseCount => Volatile.Read(ref _unadviseCount);

        public nint LastAdvisedSinkPointer { get; private set; }

        public ConcurrentBag<int> ReleaseThreadIds { get; } = [];

        public uint LastArgCount { get; private set; }

        public uint LastNamedArgCount { get; private set; }

        public int[] LastNamedDispIds { get; private set; } = [];

        public int[] LastVargI4s { get; private set; } = [];

        public FakeComDispatch()
        {
            _dispVtbl = BuildVtbl(
            [
                (QueryInterfaceDelegate)DispQueryInterface,
                (AddRefReleaseDelegate)DispAddRef,
                (AddRefReleaseDelegate)DispRelease,
                (GetTypeInfoCountDelegate)GetTypeInfoCount,
                (GetTypeInfoDelegate)GetTypeInfo,
                (GetIdsOfNamesDelegate)GetIdsOfNames,
                (DispatchInvokeDelegate)DispInvoke,
            ]);
            _dispObj = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(_dispObj, _dispVtbl);

            _cpcVtbl = BuildVtbl(
            [
                (QueryInterfaceDelegate)DispQueryInterface,
                (AddRefReleaseDelegate)DispAddRef,
                (AddRefReleaseDelegate)DispRelease,
                (GetTypeInfoCountDelegate)StubNotImpl1, // EnumConnectionPoints (unused)
                (FindConnectionPointDelegate)FindConnectionPoint,
            ]);
            _cpcObj = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(_cpcObj, _cpcVtbl);

            _cpVtbl = BuildVtbl(
            [
                (QueryInterfaceDelegate)CpQueryInterface,
                (AddRefReleaseDelegate)CpAddRef,
                (AddRefReleaseDelegate)CpRelease,
                (GetTypeInfoCountDelegate)StubNotImpl1, // GetConnectionInterface
                (GetTypeInfoCountDelegate)StubNotImpl1, // GetConnectionPointContainer
                (AdviseDelegate)CpAdvise,
                (UnadviseDelegate)CpUnadvise,
            ]);
            _cpObj = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(_cpObj, _cpVtbl);
        }

        private nint BuildVtbl(Delegate[] slots)
        {
            nint vtbl = Marshal.AllocHGlobal(slots.Length * IntPtr.Size);
            for (int i = 0; i < slots.Length; i++)
            {
                _keepAlive.Add(slots[i]);
                Marshal.WriteIntPtr(vtbl, i * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(slots[i]));
            }
            return vtbl;
        }

        private int DispQueryInterface(nint self, ref Guid iid, nint ppv)
        {
            if (ppv == 0)
            {
                return EPointer;
            }
            if (iid == IidIUnknown || iid == IidIDispatch)
            {
                Marshal.WriteIntPtr(ppv, _dispObj);
                Interlocked.Increment(ref _refCount);
                return 0;
            }
            if (iid == IidIConnectionPointContainer)
            {
                Marshal.WriteIntPtr(ppv, _cpcObj);
                Interlocked.Increment(ref _refCount);
                return 0;
            }
            Marshal.WriteIntPtr(ppv, 0);
            return ENoInterface;
        }

        private uint DispAddRef(nint self) => (uint)Interlocked.Increment(ref _refCount);

        private uint DispRelease(nint self)
        {
            ReleaseThreadIds.Add(Environment.CurrentManagedThreadId);
            return (uint)Interlocked.Decrement(ref _refCount);
        }

        private static int GetTypeInfoCount(nint self, nint pctinfo)
        {
            if (pctinfo == 0)
            {
                return EPointer;
            }
            Marshal.WriteInt32(pctinfo, 0);
            return 0;
        }

        private static int GetTypeInfo(nint self, uint iTInfo, int lcid, nint ppTInfo)
        {
            if (ppTInfo != 0)
            {
                Marshal.WriteIntPtr(ppTInfo, 0);
            }
            return ENotImpl;
        }

        private static int GetIdsOfNames(nint self, ref Guid riid, nint rgszNames, uint cNames, int lcid, nint rgDispId)
        {
            for (int i = 0; i < cNames; i++)
            {
                Marshal.WriteInt32(rgDispId, i * 4, i + 1);
            }
            return 0;
        }

        private int DispInvoke(nint self, int dispIdMember, ref Guid riid, int lcid, ushort wFlags, nint pDispParams, nint pVarResult, nint pExcepInfo, nint puArgErr)
        {
            Interlocked.Increment(ref _invokeCount);
            if (pDispParams != 0)
            {
                // x64 DISPPARAMS layout: rgvarg (0), rgdispidNamedArgs (8), cArgs (16), cNamedArgs (20)
                nint rgvarg = Marshal.ReadIntPtr(pDispParams, 0);
                nint rgNamed = Marshal.ReadIntPtr(pDispParams, 8);
                uint cArgs = unchecked((uint)Marshal.ReadInt32(pDispParams, 16));
                uint cNamed = unchecked((uint)Marshal.ReadInt32(pDispParams, 20));
                LastArgCount = cArgs;
                LastNamedArgCount = cNamed;
                var namedIds = new int[cNamed];
                for (int i = 0; i < cNamed; i++)
                {
                    namedIds[i] = Marshal.ReadInt32(rgNamed, i * 4);
                }
                LastNamedDispIds = namedIds;
                var i4s = new int[cArgs];
                for (int i = 0; i < cArgs; i++)
                {
                    // VARIANT size = 24 bytes; I4 payload at offset 8.
                    i4s[i] = Marshal.ReadInt32(rgvarg, (i * 24) + 8);
                }
                LastVargI4s = i4s;
            }
            if (pVarResult != 0)
            {
                Marshal.WriteInt64(pVarResult, 0, 0);
                Marshal.WriteInt64(pVarResult, 8, 0);
                Marshal.WriteInt64(pVarResult, 16, 0);
            }
            return 0;
        }

        private static int StubNotImpl1(nint self, nint arg) => ENotImpl;

        private int FindConnectionPoint(nint self, ref Guid riid, nint ppCP)
        {
            if (ppCP == 0)
            {
                return EPointer;
            }
            if (riid != TestEventIid)
            {
                Marshal.WriteIntPtr(ppCP, 0);
                return ENoInterface;
            }
            Interlocked.Increment(ref _cpRefCount);
            Marshal.WriteIntPtr(ppCP, _cpObj);
            return 0;
        }

        private int CpQueryInterface(nint self, ref Guid iid, nint ppv)
        {
            if (ppv == 0)
            {
                return EPointer;
            }
            if (iid == IidIUnknown)
            {
                Marshal.WriteIntPtr(ppv, _cpObj);
                Interlocked.Increment(ref _cpRefCount);
                return 0;
            }
            Marshal.WriteIntPtr(ppv, 0);
            return ENoInterface;
        }

        private uint CpAddRef(nint self) => (uint)Interlocked.Increment(ref _cpRefCount);

        private uint CpRelease(nint self) => (uint)Interlocked.Decrement(ref _cpRefCount);

        private int CpAdvise(nint self, nint pUnkSink, nint pdwCookie)
        {
            LastAdvisedSinkPointer = pUnkSink;
            Interlocked.Increment(ref _adviseCount);
            uint cookie = _nextCookie++;
            Marshal.WriteInt32(pdwCookie, unchecked((int)cookie));
            return 0;
        }

        private int CpUnadvise(nint self, uint dwCookie)
        {
            Interlocked.Increment(ref _unadviseCount);
            return 0;
        }

        public void Dispose()
        {
            Marshal.FreeHGlobal(_dispObj);
            Marshal.FreeHGlobal(_dispVtbl);
            Marshal.FreeHGlobal(_cpcObj);
            Marshal.FreeHGlobal(_cpcVtbl);
            Marshal.FreeHGlobal(_cpObj);
            Marshal.FreeHGlobal(_cpVtbl);
        }
    }
}
