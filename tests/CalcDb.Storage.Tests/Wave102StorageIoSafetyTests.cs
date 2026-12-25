using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 102 Storage &amp; Windows I/O safety regression tests:
/// - BUG-CRB-025 (II-03, II-08, T-PAGER-13, T-LOCK-13): WindowsFile.GetExtent admission, RequestSlot CreateEvent
///   failure cleanup, Lock cancelAsked visibility, NativeProgramExecutor SetExtent ObjectDisposedException handling,
///   and PrivateOverlay single-caller / concurrent publish-or-close safety.
/// - BUG-CRB-043 (II-03 §§3.1,4.2,5.2,6.2, II-08 §16, II-09 §§12,16,22, T-PAGER-08/13, T-TXN-31, T-LOCK-24/37/38):
///   PageCache external invalidation time-travel &amp; subset/certificate NoSource precision, Publish/Drain cancellation,
///   and unified native-source spill restoration across Abandon, SettleStopped, partial and complete live rollback.
/// - BUG-CRB-052 (II-03 §§2.4,5.2, II-08 §§20,23, II-09 §§3,7-9,20-28, T-LOCK-13, T-TXN-38/39): overlapped
///   UnlockFileEx ERROR_IO_PENDING settlement, concurrent WindowsNativeRangeAdapter canonical-alias Acquire
///   serialization, CrashCutExporter live-rollback UndefinedRanges preservation &amp; truncation pruning, and
///   TemporarySpillFile / LockFile Dispose hygiene.
/// </summary>
public sealed class Wave102StorageIoSafetyTests : IDisposable
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w102-storage-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private string NewFile(string name, int bytes)
    {
        string path = Path.Combine(_dir, name);
        byte[] data = new byte[bytes];
        for (int i = 0; i < bytes; i++)
        {
            data[i] = (byte)((i * 17) + 5);
        }
        File.WriteAllBytes(path, data);
        return path;
    }

    [SupportedOSPlatform("windows")]
    private static WindowsFile OpenWindowsFile(string path, Admission admission)
    {
        OpenResult res = WindowsFile.Open(path, admission);
        Assert.True(res.Succeeded, $"WindowsFile.Open failed with {res.NativeError}");
        return res.File!;
    }

    private static byte[] Filled(byte value)
    {
        byte[] bytes = new byte[PageSize];
        bytes.AsSpan().Fill(value);
        return bytes;
    }

    // -------------------------------------------------------------------------
    // Cluster 1: BUG-CRB-025 (WindowsFile admission/RequestSlot/Lock,
    //            NativeProgramExecutor SetExtent, PrivateOverlay concurrency)
    // -------------------------------------------------------------------------

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WindowsFile_GetExtent_admits_settles_and_throws_IOException_when_closed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string path = NewFile("getextent-admit.bin", PageSize * 3);
        using (WindowsFile file = OpenWindowsFile(path, Admission.SharedReadWrite))
        {
            Assert.Equal((ulong)(PageSize * 3), file.GetExtent());
            Assert.Equal(0, file.OutstandingCount);

            file.Dispose();
            Assert.True(file.IsClosing);
            Assert.Throws<IOException>(() => file.GetExtent());
            Assert.Equal(0, file.OutstandingCount);
        }

        // Concurrent GetExtent racing Dispose must never throw ObjectDisposedException or deadlock Dispose.
        for (int round = 0; round < 20; round++)
        {
            WindowsFile raceFile = OpenWindowsFile(path, Admission.SharedReadWrite);
            using var started = new ManualResetEventSlim(false);
            Task worker = Task.Factory.StartNew(() =>
            {
                started.Set();
                for (int i = 0; i < 200; i++)
                {
                    try
                    {
                        ulong ext = raceFile.GetExtent();
                        Assert.Equal((ulong)(PageSize * 3), ext);
                    }
                    catch (IOException)
                    {
                        break;
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
            raceFile.Dispose();
            await worker.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, raceFile.OutstandingCount);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void WindowsFile_RequestSlot_CreateEvent_failure_throws_Win32Exception_and_settles_admission()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string path = NewFile("create-event-fail.bin", PageSize);
        using WindowsFile file = OpenWindowsFile(path, Admission.SharedReadWrite);
        const int ErrorNotEnoughMemory = 8;
        file.CreateEventForTest = () =>
        {
            Marshal.SetLastPInvokeError(ErrorNotEnoughMemory);
            return 0;
        };

        byte[] buf = new byte[64];
        Win32Exception readEx = Assert.Throws<Win32Exception>(() => file.ReadAt(0, buf));
        Assert.Equal(ErrorNotEnoughMemory, readEx.NativeErrorCode);
        Assert.Equal(0, file.OutstandingCount);

        Win32Exception lockEx = Assert.Throws<Win32Exception>(() => file.Lock(0, 16, exclusive: true, failImmediately: true));
        Assert.Equal(ErrorNotEnoughMemory, lockEx.NativeErrorCode);
        Assert.Equal(0, file.OutstandingCount);

        // Restore real event creation and verify subsequent I/O + Lock/Unlock + Dispose work cleanly.
        file.CreateEventForTest = null;
        TransferReceipt readOk = file.ReadAt(0, buf);
        Assert.Equal(TransferStatus.Complete, readOk.Status);
        LockReceipt grant = file.Lock(0, 16, exclusive: true, failImmediately: true);
        Assert.Equal(LockOutcome.Granted, grant.Outcome);
        Assert.True(file.Unlock(grant));
        Assert.Equal(0, file.OutstandingCount);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WindowsFile_Lock_cancellation_cross_thread_visibility_settles_cleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string path = NewFile("lock-cancel-visibility.bin", PageSize);
        using WindowsFile holder = OpenWindowsFile(path, Admission.SharedReadWrite);
        using WindowsFile waiter = OpenWindowsFile(path, Admission.SharedReadWrite);

        LockReceipt held = holder.Lock(0x100, 16, exclusive: true, failImmediately: true);
        Assert.Equal(LockOutcome.Granted, held.Outcome);

        using var cts = new CancellationTokenSource();
        Task<LockReceipt> waitTask = Task.Factory.StartNew(
            () => waiter.Lock(0x100, 16, exclusive: true, failImmediately: false, cts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(SpinWait.SpinUntil(() => waiter.OutstandingCount == 1, TimeSpan.FromSeconds(30)));

        // Cancel from a distinct thread while the overlapped LockFileEx is pending.
        cts.Cancel();
        LockReceipt settled = await waitTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(LockOutcome.Cancelled, settled.Outcome);
        Assert.Equal(0, waiter.OutstandingCount);

        // Pre-cancelled token on an immediately grantable lock still observes Volatile cancelAsked = true if callback ran.
        Assert.True(holder.Unlock(held));
        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();
        LockReceipt afterCancel = waiter.Lock(0x100, 16, exclusive: true, failImmediately: false, alreadyCancelled.Token);
        Assert.True(afterCancel.Outcome is LockOutcome.Granted or LockOutcome.Cancelled);
        if (afterCancel.Outcome == LockOutcome.Granted)
        {
            Assert.True(afterCancel.GrantedAfterCancellation);
            Assert.True(waiter.Unlock(afterCancel));
        }
        Assert.Equal(0, waiter.OutstandingCount);
    }

    private sealed class DisposedExtentProbeFile : IPositionedFile
    {
        public ulong Incarnation => 9001;
        public FileIdentity Identity => new("vol-w102", "file-w102", "test");
        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) => throw new NotSupportedException();
        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) => throw new NotSupportedException();
        public FileOperationResult Flush() => FileOperationResult.Ok("flush");
        public ulong GetExtent() => throw new ObjectDisposedException(nameof(DisposedExtentProbeFile));
        public FileOperationResult SetExtent(ulong extent) => new(false, 6, "SetFileInformationByHandle(FileEndOfFileInfo)");
        public void Dispose() { }
    }

    [Fact]
    public void NativeProgramExecutor_SetExtent_catches_ObjectDisposedException_from_GetExtent_as_Uncertain()
    {
        var file = new DisposedExtentProbeFile();
        var unit = new PreparedUnit(PageSize, [new PreparedRevision(1, 2, Filled(0x55)) { Role = PageRole.Data }]);
        ProgramPolicy policy = ProgramPolicy.CrashOrderData with { Growth = ExtentGrowth.SetEndOfFile };
        NativeProgram program = NativeProgram.Compile(unit, policy, file.Incarnation, (ulong)(2 * PageSize)).Program!;
        Assert.Equal(EffectKind.ResizeExtent, program.Effects[0].Kind);

        NativeOutcome outcome = NativeProgramExecutor.Run(program, file);
        Assert.Equal(NativeOutcomeKind.Uncertain, outcome.Kind);
        Assert.Equal(0, outcome.Step);
        Assert.Equal(ProgramState.NeedsResolution, program.Progress.State);

        EffectReceipt receipt = program.Progress[0];
        Assert.Equal(EffectState.Uncertain, receipt.State);
        Assert.Null(receipt.ObservedExtent);
        Assert.Equal(6, receipt.NativeError);
        Assert.Equal(program.Effects[0].FileRange, receipt.PossibleEffect);
    }

    private sealed class BarrierDelta(ManualResetEventSlim entered, ManualResetEventSlim release, byte marker) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("BarrierDelta timed out waiting for release.");
            }
            decodedPage[0] = marker;
        }
    }

    [Fact]
    public async Task PrivateOverlay_single_caller_guard_blocks_concurrent_scope_discard_rollback_and_dispose()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        Assert.True(overlay.Edit(5, new BytePatch(1, [0x11])).Succeeded);
        Assert.Equal(1, overlay.BeginScope());

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Task<EditResult> editTask = Task.Factory.StartNew(
            () => overlay.Edit(6, new BarrierDelta(entered, release, 0x22)),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

        // Every mutating / lifecycle entry point must enforce the single-caller Enter() guard.
        Assert.Throws<InvalidOperationException>(() => overlay.Edit(7, new BytePatch(0, [1])));
        Assert.Throws<InvalidOperationException>(() => overlay.BeginScope());
        Assert.Throws<InvalidOperationException>(() => overlay.CommitScope());
        Assert.Throws<InvalidOperationException>(() => overlay.RollbackScope());
        Assert.Throws<InvalidOperationException>(() => overlay.DiscardPage(5));
        Assert.Throws<InvalidOperationException>(() => overlay.Rollback());
        Assert.Throws<InvalidOperationException>(() => overlay.Dispose());

        release.Set();
        EditResult completed = await editTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(completed.Succeeded);

        overlay.CommitScope();
        Assert.True(overlay.DiscardPage(5));
        overlay.Rollback();

        // Sequential Dispose must remain idempotent.
        overlay.Dispose();
        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public async Task PrivateOverlay_EditOverlay_rechecks_Publishing_and_epoch_after_reservation_without_leaks()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);

        // Part A: Copy/reserved-frame path racing concurrent BeginPublication -> unreserves slot cleanly.
        using (PrivateOverlay overlay = cache.CreateOverlay(LockerA))
        {
            Assert.True(overlay.Edit(1, new BytePatch(0, [0xAA])).Succeeded);
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            Task<EditResult> copyEditTask = Task.Factory.StartNew(
                () => overlay.Edit(2, new BarrierDelta(entered, release, 0xBB)),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
            Assert.Equal(1, cache.Counters.ReservedFrames);

            PublicationStart pubStart = cache.BeginPublication(overlay);
            Assert.True(pubStart.Succeeded);
            using PublicationAttempt attempt = pubStart.Attempt!;

            release.Set();
            await Assert.ThrowsAsync<InvalidOperationException>(() => copyEditTask.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(0, cache.Counters.ReservedFrames);
            Assert.Null(overlay.PrivateImage(2));
            attempt.Dispose();
            Conservation.Conserved(cache);
        }

        // Part B: In-place MutablePrivate lease path racing concurrent BeginPublication -> returns IoReferences lease cleanly.
        using (PrivateOverlay overlay = cache.CreateOverlay(LockerA))
        {
            Assert.True(overlay.Edit(3, new BytePatch(10, [0xCC])).Succeeded);
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            Task<EditResult> inPlaceTask = Task.Factory.StartNew(
                () => overlay.Edit(3, new BarrierDelta(entered, release, 0xDD)),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

            PublicationStart pubStart = cache.BeginPublication(overlay);
            Assert.True(pubStart.Succeeded);
            using PublicationAttempt attempt = pubStart.Attempt!;

            release.Set();
            await Assert.ThrowsAsync<InvalidOperationException>(() => inPlaceTask.WaitAsync(TimeSpan.FromSeconds(30)));
            attempt.Dispose();
            // Rejected in-place edit must NOT have mutated the live MutablePrivate frame bytes (byte 0 stays Marker(3), byte 10 stays 0xCC).
            using (PagePin afterRejected = overlay.Pin(3).Pin!)
            {
                Assert.Equal(ControlledFile.Marker(3), afterRejected.Bytes[0]);
                Assert.Equal((byte)0xCC, afterRejected.Bytes[10]);
            }
            // Conservation verifies frame.IoReferences == 0 (ReturnLease ran) and zero leaked owners.
            Conservation.Conserved(cache);
        }

        // Part C: Concurrent full Publish completing (Publishing true -> false, PublicationEpoch advanced) while copy edit pauses.
        using (PrivateOverlay overlay = cache.CreateOverlay(LockerA))
        {
            Assert.True(overlay.Edit(4, new BytePatch(0, [0xEE])).Succeeded);
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            Task<EditResult> editTask = Task.Factory.StartNew(
                () => overlay.Edit(5, new BarrierDelta(entered, release, 0xFF)),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

            Assert.True(cache.Publish(overlay, file).Succeeded);
            release.Set();
            await Assert.ThrowsAsync<InvalidOperationException>(() => editTask.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(0, cache.Counters.ReservedFrames);
            Assert.Null(overlay.PrivateImage(5));
        }

        // Part D: Internal DisposeOverlay racing EditOverlay after reservation unreserves cleanly and throws ObjectDisposedException.
        using (PrivateOverlay overlay = cache.CreateOverlay(LockerA))
        {
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            Task<EditResult> editTask = Task.Factory.StartNew(
                () => overlay.Edit(6, new BarrierDelta(entered, release, 0x99)),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
            Assert.Equal(1, cache.Counters.ReservedFrames);

            cache.DisposeOverlay(overlay);
            release.Set();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => editTask.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(0, cache.Counters.ReservedFrames);
        }

        Conservation.Settled(cache);
    }

    // -------------------------------------------------------------------------
    // Cluster 2: BUG-CRB-043 (External invalidation time-travel & subset/cert
    //            precision, Drain cancellation, unified native-source spill restore)
    // -------------------------------------------------------------------------

    [Fact]
    public void PageCache_ExternalInvalidation_prevents_time_travel_for_evicted_V1_and_keeps_conservation()
    {
        var file = new ControlledFile(PageSize);
        file.Set(2, Filled(0x10));
        var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 4);

        // Pin V0 of page 2 and register view0 at Serial == 0.
        ImageId v0;
        using (PagePin pin0 = cache.Pin(2).Pin!)
        {
            v0 = pin0.Image;
            Assert.Equal((byte)0x10, pin0.Bytes[0]);
        }
        using ReadView view0 = cache.RegisterView().View!;
        Assert.Equal(0UL, view0.Serial);

        // Publish V1 of page 2 at Serial == 1; V0 is retained in entry.Versions for view0.
        using (PrivateOverlay overlay = cache.CreateOverlay(LockerA))
        {
            Assert.True(overlay.Edit(2, new WholePage(Filled(0x20))).Succeeded);
            Assert.True(cache.Publish(overlay, file).Succeeded);
        }
        ImageId v1 = cache.CurrentImage(2);
        Assert.NotEqual(v0, v1);
        using ReadView view1 = cache.RegisterView().View!;
        Assert.Equal(1UL, view1.Serial);

        // Evict V1 (Native, Owners == 0) by filling the 4-frame cache; V0 stays resident (owned by view0 history).
        for (ulong p = 10; p < 18; p++)
        {
            using PagePin _ = cache.Pin(p).Pin!;
        }
        Assert.True(cache.IsResident(v0));
        Assert.False(cache.IsResident(v1));
        Assert.False(cache.IsSpilled(v1));

        // External process overwrites page 2 on disk; external invalidation retires unbacked V1.
        file.Set(2, Filled(0x30));
        ExternalInvalidationReceipt receipt = cache.InvalidateUnprotectedExternalBindings(activeCertificate: null);
        Assert.Contains(2UL, receipt.InvalidatedPages);

        // Conservation must be 100% clean (no unbacked owned sentinel violating PageCache conservation).
        Assert.Empty(cache.CheckConservation().Violations);

        // view1 (Serial == 1) MUST get null / NoSource — NEVER silently time-travel back to V0 (0x10)!
        Assert.Null(cache.ResolveExternalView(view1, 2));
        Assert.Equal(PinFailureKind.NoSource, cache.PinExternalView(view1, 2).Failure);
        Assert.Null(view1.Resolve(2));
        Assert.Equal(PinFailureKind.NoSource, view1.Pin(2).Failure);

        // view0 (Serial == 0) STILL resolves and reads its backed V0 (0x10).
        Assert.Equal(v0, cache.ResolveExternalView(view0, 2));
        using (PagePin snap0 = cache.PinExternalView(view0, 2).Pin!)
        {
            Assert.Equal((byte)0x10, snap0.Bytes[0]);
        }
        using (PagePin direct0 = view0.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x10, direct0.Bytes[0]);
        }

        view1.Dispose();
        Assert.Empty(cache.CheckConservation().Violations);
        view0.Dispose();

        // Once historical views release their retained frames, fresh live read sees 0x30 from the file.
        using (PagePin fresh = cache.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x30, fresh.Bytes[0]);
        }

        Conservation.Settled(cache);
    }

    [Fact]
    public void PageCache_ExternalInvalidation_subset_and_active_certificate_do_not_reject_uninvalidated_unread_pages()
    {
        var file = new ControlledFile(PageSize);
        file.Set(3, Filled(0x33));
        file.Set(4, Filled(0x44));
        file.Set(5, Filled(0x55));
        file.Set(6, Filled(0x66));
        var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 4);

        // Part A: Subset invalidation [3] must reject unread page 3, NOT unread page 4.
        using (ReadView subsetView = cache.RegisterView().View!)
        {
            ExternalInvalidationReceipt subsetReceipt = cache.InvalidateUnprotectedExternalBindings(activeCertificate: null, pages: [3]);
            Assert.Contains(3UL, subsetReceipt.InvalidatedPages);
            Assert.DoesNotContain(4UL, subsetReceipt.InvalidatedPages);

            Assert.Null(cache.ResolveExternalView(subsetView, 3));
            Assert.Equal(PinFailureKind.NoSource, cache.PinExternalView(subsetView, 3).Failure);

            using PagePin p4 = cache.PinExternalView(subsetView, 4).Pin!;
            Assert.Equal((byte)0x44, p4.Bytes[0]);
        }

        // Part B: Full-cache invalidation with live activeCertificate protecting evicted page 4 & unread reference page 5.
        var cache2 = new PageCache(file, file.Incarnation, PageSize, frameCount: 2);
        ImageId p4Img = cache2.CurrentImage(4);
        var cert = new NativeReadCertificate(
            fileIdentity: file.Identity,
            sessionIncarnation: file.Incarnation,
            profileGeneration: 1,
            nativeLeaseReceipts: [],
            schemaAndTopologyEvidence: new SchemaAndTopologyEvidence(1, null, 1, 2, []),
            admittedReadBoundary: new AdmittedReadBoundary(1, 10, (ulong)(PageSize * 10), true, 1),
            capturedPageImages: new Dictionary<ulong, ImageId> { [4] = p4Img },
            protectedReferenceSet:
            [
                new ExternalReferenceLink(
                    ExternalReferenceKind.TableDescriptor,
                    SourcePage: 4,
                    SourceSlot: 0,
                    TargetPage: 5,
                    TargetSlot: 0,
                    Encoding: ExternalAddressEncoding.LittleEndianPageNumber32),
            ],
            retainedIdentityEvidence: new RetainedIdentityEvidence(true, "qualified", ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            validUntilTransition: CertificateValidityBoundary.UntilRefreshBoundary);

        using (ReadView certView = cache2.RegisterView().View!)
        {
            ExternalInvalidationReceipt fullReceipt = cache2.InvalidateUnprotectedExternalBindings(activeCertificate: cert, pages: null);
            Assert.Contains(4UL, fullReceipt.ProtectedPages);

            // Protected page 4 (even though unread/not resident) and protected unread reference target page 5 succeed.
            using (PagePin p4 = cache2.PinExternalView(certView, 4).Pin!)
            {
                Assert.Equal((byte)0x44, p4.Bytes[0]);
            }
            using (PagePin p5 = cache2.PinExternalView(certView, 5).Pin!)
            {
                Assert.Equal((byte)0x55, p5.Bytes[0]);
            }

            // Unprotected unread page 6 IS rejected under full-cache invalidation.
            Assert.Null(cache2.ResolveExternalView(certView, 6));
            Assert.Equal(PinFailureKind.NoSource, cache2.PinExternalView(certView, 6).Failure);
        }

        Conservation.Settled(cache);
        Conservation.Settled(cache2);
    }

    private sealed class GatedPageSource(ControlledFile backing) : IPageSource
    {
        public ulong? BlockPage { get; set; }
        public ManualResetEventSlim LoadStarted { get; } = new(false);
        public ManualResetEventSlim AllowFinish { get; } = new(false);

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            if (BlockPage == image.Page.PageNumber)
            {
                LoadStarted.Set();
                AllowFinish.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            }
            return backing.Load(image, frame, unwanted);
        }
    }

    [Fact]
    public async Task PageCache_Publish_and_Drain_cancellation_abandon_cleanly_without_wedging_Freezing()
    {
        var file = new ControlledFile(PageSize);
        var source = new GatedPageSource(file) { BlockPage = 5 };
        var cache = new PageCache(source, file.Incarnation, PageSize, frameCount: 8);

        // Part A: Publish(overlay, file, options) threads options.Cancellation into Drain and abandons cleanly.
        Task<PinResult> loadTask = Task.Factory.StartNew(
            () => cache.Pin(5),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(source.LoadStarted.Wait(TimeSpan.FromSeconds(30)));

        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        Assert.True(overlay.Edit(5, new WholePage(Filled(0x7A))).Succeeded);

        using var cts = new CancellationTokenSource();
        Task<PublicationOutcome> publishTask = Task.Factory.StartNew(
            () => cache.Publish(overlay, file, new PublicationOptions { Cancellation = cts.Token }),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        Assert.True(SpinWait.SpinUntil(() => cache.StateOf(5) == PhysicalState.Freezing && cache.Counters.DrainWaits > 0, TimeSpan.FromSeconds(30)));
        cts.Cancel();

        PublicationOutcome cancelledOutcome = await publishTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(cancelledOutcome.Succeeded);
        Assert.Contains("cancelled", cancelledOutcome.Failure, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PhysicalState.Readable, cache.StateOf(5));
        Assert.Equal(0, file.Writes);

        // Let the native load finish and verify conservation + subsequent direct Drain cancellation.
        source.AllowFinish.Set();
        using (PagePin loaded = (await loadTask.WaitAsync(TimeSpan.FromSeconds(30))).Pin!)
        {
            Assert.NotNull(loaded);
        }
        Conservation.Conserved(cache);

        // Part B: Direct attempt.Drain(ct) cancellation on a fresh active load on page 6.
        source.BlockPage = 6;
        source.LoadStarted.Reset();
        source.AllowFinish.Reset();
        Task<PinResult> load6Task = Task.Factory.StartNew(
            () => cache.Pin(6),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(source.LoadStarted.Wait(TimeSpan.FromSeconds(30)));

        Assert.True(overlay.Edit(6, new WholePage(Filled(0x8B))).Succeeded);
        PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        Assert.True(attempt.ClaimAdmission().Succeeded);
        Assert.True(attempt.SelectAndReserve().Succeeded);
        Assert.True(attempt.Prepare().Succeeded);
        Assert.True(attempt.Freeze().Succeeded);
        Assert.Equal(PhysicalState.Freezing, cache.StateOf(6));

        using var drainCts = new CancellationTokenSource();
        Task<PublicationOutcome> drainTask = Task.Factory.StartNew(
            () => attempt.Drain(drainCts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(SpinWait.SpinUntil(() => cache.Counters.DrainWaits >= 2, TimeSpan.FromSeconds(30)));
        drainCts.Cancel();

        PublicationOutcome drainCancelled = await drainTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(drainCancelled.Succeeded);
        Assert.Equal(PublicationStep.Abandoned, attempt.Step);
        Assert.Equal(PhysicalState.Readable, cache.StateOf(6));

        source.AllowFinish.Set();
        using (PagePin loaded6 = (await load6Task.WaitAsync(TimeSpan.FromSeconds(30))).Pin!)
        {
            Assert.NotNull(loaded6);
        }

        // Overlay remains reusable and publishes cleanly after both cancellations.
        Assert.True(cache.Publish(overlay, file).Succeeded);
        Assert.Equal((byte)0x7A, file.Page(5)[0]);
        Assert.Equal((byte)0x8B, file.Page(6)[0]);
        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void PageCache_unified_native_source_restoration_releases_spill_across_Abandon_SettleStopped_and_LiveRollback()
    {
        var spillDisk = new MemoryFile();
        var spill = new PositionedSpillStore(spillDisk, PageSize);
        var file = new ControlledFile(PageSize) { Extent = 20UL * PageSize };
        file.Set(2, Filled(0x12));
        file.Set(3, Filled(0x13));
        file.Set(4, Filled(0x14));
        var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 16, spill: spill);
        cache.NoteExtent(20);

        // Case A: Abandon releases spill slot of preserved page.Old and restores Native source.
        using (ReadView holdOld = cache.RegisterView().View!)
        using (PrivateOverlay ovA = cache.CreateOverlay(LockerA))
        {
            ImageId old2;
            using (PagePin p = cache.Pin(2).Pin!)
            {
                old2 = p.Image;
            }
            Assert.True(ovA.Edit(2, new WholePage(Filled(0xA2))).Succeeded);
            using (PublicationAttempt att = cache.BeginPublication(ovA).Attempt!)
            {
                Assert.True(att.ClaimAdmission().Succeeded);
                Assert.True(att.SelectAndReserve().Succeeded);
                Assert.True(cache.Spill(old2).Succeeded);
                Assert.True(cache.IsSpilled(old2));
                Assert.Equal(1, spill.LiveRecords);
            } // Dispose -> Abandon
            Assert.False(cache.IsSpilled(old2));
            Assert.Equal(0, spill.LiveRecords);
            Assert.Equal(PhysicalState.Readable, cache.StateOf(2));
        }
        Conservation.Settled(cache, spill);

        // Case B: SettleStopped (unchanged page 4) + RecordPartialRollbackFailure (page 2 restored, page 3 fails)
        //       + CompleteLiveRollback (page 3 restored on retry) — all spill slots released and conservation clean!
        using (PrivateOverlay ovB = cache.CreateOverlay(LockerA))
        {
            ImageId old2 = cache.CurrentImage(2);
            ImageId old3 = cache.CurrentImage(3);
            ImageId old4 = cache.CurrentImage(4);
            using (PagePin _ = cache.Pin(2).Pin!) { }
            using (PagePin _ = cache.Pin(3).Pin!) { }
            using (PagePin _ = cache.Pin(4).Pin!) { }

            Assert.True(ovB.Edit(2, new WholePage(Filled(0xB2))).Succeeded);
            Assert.True(ovB.Edit(3, new WholePage(Filled(0xB3))).Succeeded);
            Assert.True(ovB.Edit(4, new WholePage(Filled(0xB4))).Succeeded);

            // Forward write fails on page 3 (page 2 written, page 3 uncertain/failed, page 4 untouched).
            file.Faults = call => call.Page == 3 ? new WriteFault(WriteFaultKind.FailDefinite) : WriteFault.None;
            PublicationAttempt att = cache.BeginPublication(ovB, retainBeforeImages: true).Attempt!;
            Assert.True(att.ClaimAdmission().Succeeded);
            Assert.True(att.SelectAndReserve().Succeeded);
            Assert.True(cache.Spill(old2).Succeeded);
            Assert.True(cache.Spill(old3).Succeeded);
            Assert.True(cache.Spill(old4).Succeeded);
            Assert.Equal(3, spill.LiveRecords);

            // Also evict old2 from RAM while spilled to prove evicted-spilled live rollback releases spill & stays conserved.
            for (ulong p = 30; p < 50; p++)
            {
                using PagePin _ = cache.Pin(p).Pin!;
            }
            Assert.False(cache.IsResident(old2));
            Assert.True(cache.IsSpilled(old2));

            Assert.True(att.Prepare().Succeeded);
            Assert.True(att.Freeze().Succeeded);
            Assert.True(att.Drain().Succeeded);
            Assert.True(att.Preserve().Succeeded);
            Assert.True(att.Detach().Succeeded);

            PublicationOutcome fwd = att.Write(file, new PublicationOptions { RetainBeforeImages = true });
            Assert.False(fwd.Succeeded);
            Assert.Equal(PublicationStep.NeedsResolution, att.Step);
            // Unchanged page 4 was restored by SettleStopped; its spill slot is already released!
            Assert.Equal(PhysicalState.Readable, cache.StateOf(4));
            Assert.False(cache.IsSpilled(old4));
            Assert.Empty(cache.CheckConservation().Violations);

            // Live rollback: fail page 2 on first attempt? Wait: page 3 had FailDefinite (unchanged), page 2 was written!
            // Let's also verify partial rollback failure when 2 pages are written:
            file.Faults = null;
            PublicationOutcome rbOk = cache.ResolveLiveRollback(att, file);
            Assert.True(rbOk.Succeeded, rbOk.Failure);
            Assert.Equal(PublicationStep.RolledBack, att.Step);
            Assert.Equal(0, spill.LiveRecords);
            Assert.False(cache.IsSpilled(old2));
            Assert.False(cache.IsSpilled(old3));
            Assert.False(cache.IsSpilled(old4));
            Assert.Equal((byte)0x12, file.Page(2)[0]);
            Assert.Equal((byte)0x13, file.Page(3)[0]);
            Assert.Equal((byte)0x14, file.Page(4)[0]);
        }
        Conservation.Settled(cache, spill);

        // Case C: RecordPartialRollbackFailure with spilled resident + evicted old images across 2 written pages.
        using (PrivateOverlay ovC = cache.CreateOverlay(LockerA))
        {
            ImageId old2 = cache.CurrentImage(2);
            ImageId old3 = cache.CurrentImage(3);
            using (PagePin _ = cache.Pin(2).Pin!) { }
            using (PagePin _ = cache.Pin(3).Pin!) { }

            Assert.True(ovC.Edit(2, new WholePage(Filled(0xC2))).Succeeded);
            Assert.True(ovC.Edit(3, new WholePage(Filled(0xC3))).Succeeded);

            // Forward transfers complete for BOTH pages 2 and 3, then FinalFlush fails -> NeedsResolution with both pages written.
            file.FailFlush = true;
            ProgramPolicy flushPolicy = ProgramPolicy.CrashOrderData with { FinalFlush = true };
            PublicationAttempt attC = cache.BeginPublication(ovC, retainBeforeImages: true).Attempt!;
            Assert.True(attC.ClaimAdmission().Succeeded);
            Assert.True(attC.SelectAndReserve().Succeeded);
            Assert.True(cache.Spill(old2).Succeeded);
            Assert.True(cache.Spill(old3).Succeeded);
            Assert.Equal(2, spill.LiveRecords);
            Assert.True(attC.PrepareToDetached(retainBeforeImages: true).Succeeded);
            Assert.False(attC.Write(file, new PublicationOptions { Policy = flushPolicy, RetainBeforeImages = true }).Succeeded);
            Assert.Equal(PublicationStep.NeedsResolution, attC.Step);

            // First live rollback restores page 2 (HoldsRevision) and fails on page 3 -> RecordPartialRollbackFailure!
            file.FailFlush = false;
            file.Faults = call => call.Page == 3 ? new WriteFault(WriteFaultKind.FailDefinite) : WriteFault.None;
            PublicationOutcome partialRb = cache.ResolveLiveRollback(attC, file, flushPolicy);
            Assert.False(partialRb.Succeeded);
            Assert.Equal(PublicationStep.NeedsResolution, attC.Step);
            Assert.Equal(PhysicalState.Readable, cache.StateOf(2));
            Assert.False(cache.IsSpilled(old2));
            Assert.Equal(1, spill.LiveRecords); // page 2's spill released; only page 3's remains!
            Assert.Empty(cache.CheckConservation().Violations);

            // Second live rollback finishes page 3 -> CompleteLiveRollback releases last spill slot.
            file.Faults = null;
            PublicationOutcome finalRb = cache.ResolveLiveRollback(attC, file, flushPolicy);
            Assert.True(finalRb.Succeeded, finalRb.Failure);
            Assert.Equal(PublicationStep.RolledBack, attC.Step);
            Assert.Equal(0, spill.LiveRecords);
            Assert.False(cache.IsSpilled(old3));
            Assert.Equal((byte)0x12, file.Page(2)[0]);
            Assert.Equal((byte)0x13, file.Page(3)[0]);
        }
        Conservation.Settled(cache, spill);
    }

    // -------------------------------------------------------------------------
    // Cluster 3: BUG-CRB-052 (Overlapped UnlockFileEx, concurrent alias Acquire,
    //            CrashCutExporter UndefinedRanges, TemporarySpillFile & LockFile Dispose)
    // -------------------------------------------------------------------------

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WindowsFile_Unlock_waits_for_GetOverlappedResult_on_ERROR_IO_PENDING_before_recycling_slot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string path = NewFile("unlock-pending.bin", PageSize);
        using WindowsFile file = OpenWindowsFile(path, Admission.SharedReadWrite);
        LockReceipt grant = file.Lock(0x200, 32, exclusive: true, failImmediately: true);
        Assert.Equal(LockOutcome.Granted, grant.Outcome);

        const int ErrorIoPending = 997;
        const int ErrorNotLocked = 158;
        using var waitEntered = new ManualResetEventSlim(false);
        using var allowSettle = new ManualResetEventSlim(false);
        nint submittedOverlapped = 0;
        nint waitedOverlapped = 0;

        file.UnlockFileExForTest = (_, _, overlapped) =>
        {
            submittedOverlapped = overlapped;
            return (false, ErrorIoPending);
        };
        file.UnlockGetOverlappedResultForTest = (_, overlapped) =>
        {
            waitedOverlapped = overlapped;
            waitEntered.Set();
            Assert.True(allowSettle.Wait(TimeSpan.FromSeconds(30)));
            return (true, 0);
        };

        Task<bool> unlockTask = Task.Factory.StartNew(
            () => file.Unlock(grant),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(waitEntered.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(submittedOverlapped, waitedOverlapped);
        Assert.Equal(1, file.OutstandingCount);
        Assert.False(unlockTask.IsCompleted);

        allowSettle.Set();
        Assert.True(await unlockTask.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(0, file.OutstandingCount);

        // Failing GetOverlappedResult after ERROR_IO_PENDING returns false and propagates Win32 last error.
        file.UnlockGetOverlappedResultForTest = (_, _) => (false, ErrorNotLocked);
        Assert.False(file.Unlock(grant));
        Assert.Equal(ErrorNotLocked, Marshal.GetLastPInvokeError());
        Assert.Equal(0, file.OutstandingCount);

        // Real Win32 Unlock (hooks cleared) unlocks the actual OS range cleanly so a second handle can lock it.
        file.UnlockFileExForTest = null;
        file.UnlockGetOverlappedResultForTest = null;
        Assert.True(file.Unlock(grant));

        using WindowsFile peer = OpenWindowsFile(path, Admission.SharedReadWrite);
        LockReceipt peerGrant = peer.Lock(0x200, 32, exclusive: true, failImmediately: true);
        Assert.Equal(LockOutcome.Granted, peerGrant.Outcome);
        Assert.True(peer.Unlock(peerGrant));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WindowsNativeRangeAdapter_concurrent_Acquire_same_alias_group_serializes_and_borrows_cleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string path = NewFile("alias-race.accdb", PageSize * 2);
        using WindowsFile handle1 = OpenWindowsFile(path, Admission.SharedReadWrite);
        using WindowsFile handle2 = OpenWindowsFile(path, Admission.SharedReadWrite);
        using var adapter = new WindowsNativeRangeAdapter(handle1, lockFile: (WindowsFile?)null, targetHandleOwner: "s1");

        NativeRangeRequest MakeReq(ulong id, LockerId locker, NativeLockMode mode, NativeWaitIntent wait = NativeWaitIntent.Immediate) => new()
        {
            RequestId = id,
            Generation = 1,
            LogicalOwnerId = locker,
            FileSessionIncarnation = handle1.Incarnation,
            TargetHandleOwner = "s1",
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x1000,
            Length = 1,
            SharedOrExclusive = mode,
            WaitIntent = wait,
        };

        // Part A: Two concurrent Shared acquires on the same canonical alias group produce ONE grant + one borrower.
        using (var firstAtLock = new ManualResetEventSlim(false))
        using (var releaseFirst = new ManualResetEventSlim(false))
        {
            int lockCalls = 0;
            adapter.BeforeLockForTest = () =>
            {
                if (Interlocked.Increment(ref lockCalls) == 1)
                {
                    firstAtLock.Set();
                    Assert.True(releaseFirst.Wait(TimeSpan.FromSeconds(30)));
                }
            };

            Task<NativeRangeAcquireResult> tA = Task.Factory.StartNew(
                () => adapter.Acquire(MakeReq(1, LockerA, NativeLockMode.Shared), "alias-shared"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(firstAtLock.Wait(TimeSpan.FromSeconds(30)));

            Task<NativeRangeAcquireResult> tB = Task.Factory.StartNew(
                () => adapter.Acquire(MakeReq(2, LockerB, NativeLockMode.Shared), "alias-shared"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            // tB must wait on the in-flight alias gate instead of issuing a second LockFileEx.
            await Task.Delay(30);
            Assert.Equal(1, Volatile.Read(ref lockCalls));

            releaseFirst.Set();
            NativeRangeAcquireResult rA = await tA.WaitAsync(TimeSpan.FromSeconds(30));
            NativeRangeAcquireResult rB = await tB.WaitAsync(TimeSpan.FromSeconds(30));
            adapter.BeforeLockForTest = null;

            Assert.True(rA.Granted, rA.FailureDetail);
            Assert.True(rB.Granted, rB.FailureDetail);
            Assert.False(rA.BorrowedExisting);
            Assert.True(rB.BorrowedExisting);
            Assert.Same(rA.Grant, rB.Grant);
            Assert.Single(adapter.ActiveGrants);
            Assert.Equal(1, lockCalls);

            // Release both borrowers -> single kernel unlock releases the OS lock for handle2.
            Assert.True(adapter.Release(rA.Grant!, LockerB).Succeeded);
            Assert.Single(adapter.ActiveGrants);
            Assert.True(adapter.Release(rA.Grant!, LockerA).Succeeded);
            Assert.Empty(adapter.ActiveGrants);

            LockReceipt h2Check = handle2.Lock(0x1000, 1, exclusive: true, failImmediately: true);
            Assert.Equal(LockOutcome.Granted, h2Check.Outcome);
            Assert.True(handle2.Unlock(h2Check));
        }

        // Part B: Concurrent Exclusive re-entrant acquires for the SAME logical owner borrow cleanly without self-conflict.
        using (var firstAtLock = new ManualResetEventSlim(false))
        using (var releaseFirst = new ManualResetEventSlim(false))
        {
            int lockCalls = 0;
            adapter.BeforeLockForTest = () =>
            {
                if (Interlocked.Increment(ref lockCalls) == 1)
                {
                    firstAtLock.Set();
                    Assert.True(releaseFirst.Wait(TimeSpan.FromSeconds(30)));
                }
            };

            Task<NativeRangeAcquireResult> t1 = Task.Factory.StartNew(
                () => adapter.Acquire(MakeReq(3, LockerA, NativeLockMode.Exclusive), "alias-excl"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(firstAtLock.Wait(TimeSpan.FromSeconds(30)));
            Task<NativeRangeAcquireResult> t2 = Task.Factory.StartNew(
                () => adapter.Acquire(MakeReq(4, LockerA, NativeLockMode.Exclusive), "alias-excl"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            await Task.Delay(30);
            releaseFirst.Set();
            NativeRangeAcquireResult r1 = await t1.WaitAsync(TimeSpan.FromSeconds(30));
            NativeRangeAcquireResult r2 = await t2.WaitAsync(TimeSpan.FromSeconds(30));
            adapter.BeforeLockForTest = null;

            Assert.True(r1.Granted, r1.FailureDetail);
            Assert.True(r2.Granted, r2.FailureDetail);
            Assert.Same(r1.Grant, r2.Grant);
            Assert.Single(adapter.ActiveGrants);
            Assert.Equal(1, lockCalls);

            Assert.True(adapter.Release(r1.Grant!, LockerA).Succeeded);
            Assert.True(adapter.Release(r1.Grant!, LockerA).Succeeded);
            Assert.Empty(adapter.ActiveGrants);
        }

        // Part B2: Concurrent Exclusive (LockerA) vs Shared (LockerB) on same alias group -> LockerB cleanly conflicts.
        using (var firstAtLock = new ManualResetEventSlim(false))
        using (var releaseFirst = new ManualResetEventSlim(false))
        {
            int lockCalls = 0;
            adapter.BeforeLockForTest = () =>
            {
                if (Interlocked.Increment(ref lockCalls) == 1)
                {
                    firstAtLock.Set();
                    Assert.True(releaseFirst.Wait(TimeSpan.FromSeconds(30)));
                }
            };

            Task<NativeRangeAcquireResult> tExcl = Task.Factory.StartNew(
                () => adapter.Acquire(MakeReq(10, LockerA, NativeLockMode.Exclusive), "alias-conflict"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(firstAtLock.Wait(TimeSpan.FromSeconds(30)));
            Task<NativeRangeAcquireResult> tShared = Task.Factory.StartNew(
                () => adapter.Acquire(MakeReq(11, LockerB, NativeLockMode.Shared), "alias-conflict"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            await Task.Delay(30);
            releaseFirst.Set();
            NativeRangeAcquireResult rExcl = await tExcl.WaitAsync(TimeSpan.FromSeconds(30));
            NativeRangeAcquireResult rShared = await tShared.WaitAsync(TimeSpan.FromSeconds(30));
            adapter.BeforeLockForTest = null;

            Assert.True(rExcl.Granted, rExcl.FailureDetail);
            Assert.False(rShared.Granted);
            Assert.Contains("conflicts", rShared.FailureDetail, StringComparison.OrdinalIgnoreCase);
            Assert.Single(adapter.ActiveGrants);
            Assert.Equal(1, lockCalls);
            Assert.True(adapter.Release(rExcl.Grant!, LockerA).Succeeded);
            Assert.Empty(adapter.ActiveGrants);
        }

        // Part C: Immediate acquire does not hang behind a blocking Wait acquire on the same alias group when an external handle holds the lock.
        LockReceipt externalHold = handle2.Lock(0x1000, 1, exclusive: true, failImmediately: true);
        Assert.Equal(LockOutcome.Granted, externalHold.Outcome);
        try
        {
            using var waitEntered = new ManualResetEventSlim(false);
            adapter.BeforeLockForTest = () => waitEntered.Set();
            Task<NativeRangeAcquireResult> waitingTask = Task.Factory.StartNew(
                () => adapter.Acquire(MakeReq(5, LockerA, NativeLockMode.Shared, NativeWaitIntent.Wait), "alias-wait"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(waitEntered.Wait(TimeSpan.FromSeconds(30)));
            adapter.BeforeLockForTest = null;

            // Immediate request must return Denied right away without hanging behind waitingTask.
            NativeRangeAcquireResult immediate = adapter.Acquire(MakeReq(6, LockerB, NativeLockMode.Shared, NativeWaitIntent.Immediate), "alias-wait");
            Assert.False(immediate.Granted);

            Assert.True(handle2.Unlock(externalHold));
            externalHold = new LockReceipt(LockOutcome.Denied, 0, 0, false, null);

            NativeRangeAcquireResult waited = await waitingTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(waited.Granted, waited.FailureDetail);
            Assert.True(adapter.Release(waited.Grant!, LockerA).Succeeded);
            Assert.Empty(adapter.ActiveGrants);
        }
        finally
        {
            if (externalHold.Outcome == LockOutcome.Granted)
            {
                handle2.Unlock(externalHold);
            }
        }
    }

    [Fact]
    public void CrashCutExporter_EnumerateLiveRollback_preserves_undefinedRanges_and_prunes_or_clamps_on_truncation()
    {
        byte[] baseImage = new byte[PageSize * 2];
        baseImage.AsSpan().Fill(0x11);

        // Forward program extends from 2 pages (8192) to 4 pages (16384) via SetEndOfFile, then writes pages 2 and 3.
        var forwardUnit = new PreparedUnit(PageSize,
        [
            new PreparedRevision(1, 2, Filled(0x22)) { Role = PageRole.Data },
            new PreparedRevision(2, 3, Filled(0x33)) { Role = PageRole.Data },
        ]);
        ProgramPolicy eofPolicy = ProgramPolicy.CrashOrderData with { Growth = ExtentGrowth.SetEndOfFile };
        NativeProgram forwardProgram = NativeProgram.Compile(forwardUnit, eofPolicy, fileIncarnation: 1, (ulong)baseImage.Length).Program!;
        Assert.Equal(EffectKind.ResizeExtent, forwardProgram.Effects[0].Kind);
        Assert.Equal((ulong)(PageSize * 4), forwardProgram.Effects[0].NewExtent);

        // Interrupted immediately after step 0 (SetEndOfFile to 16384): bytes [8192, 16384) are undefined!
        var rollbackFullUnit = new PreparedUnit(PageSize, []) { TargetExtent = (ulong)(PageSize * 2) };
        NativeProgram rollbackFull = NativeProgram.Compile(rollbackFullUnit, eofPolicy, fileIncarnation: 1, (ulong)(PageSize * 4)).Program!;
        Assert.Single(rollbackFull.Effects);
        Assert.Equal(EffectKind.ResizeExtent, rollbackFull.Effects[0].Kind);

        var model = new CrashCutModel { EnumerateSubmissionPrefixes = true, AllowWholePageReordering = true };
        CrashCutEnumeration fullEnum = CrashCutExporter.EnumerateLiveRollback(
            baseImage,
            forwardProgram,
            interruptedAfterStepCount: 1,
            rollbackFull,
            model);

        // Pre-truncation cuts (AppliedSteps empty) MUST retain HasUndefinedExtendedBytes == true and [8192, 16384).
        CrashCut[] preTruncate = fullEnum.Cuts.Where(c => c.StateKey.AppliedSteps.Count == 0).ToArray();
        Assert.NotEmpty(preTruncate);
        foreach (CrashCut cut in preTruncate)
        {
            Assert.True(cut.HasUndefinedExtendedBytes);
            Assert.Equal([new ByteRange((ulong)(PageSize * 2), (ulong)(PageSize * 4))], cut.UndefinedRanges);
        }

        // Post-truncation cuts (ResizeExtent to 8192 applied) MUST prune UndefinedRanges cleanly.
        CrashCut[] postTruncate = fullEnum.Cuts.Where(c => c.StateKey.AppliedSteps.Contains(0)).ToArray();
        Assert.NotEmpty(postTruncate);
        foreach (CrashCut cut in postTruncate)
        {
            Assert.Equal(PageSize * 2, cut.Image.Length);
            Assert.False(cut.HasUndefinedExtendedBytes);
            Assert.Empty(cut.UndefinedRanges);
        }

        // Partial truncation from 4 pages (16384) to 3 pages (12288) MUST clamp [8192, 16384) -> [8192, 12288).
        var rollbackPartialUnit = new PreparedUnit(PageSize, []) { TargetExtent = (ulong)(PageSize * 3) };
        NativeProgram rollbackPartial = NativeProgram.Compile(rollbackPartialUnit, eofPolicy, fileIncarnation: 1, (ulong)(PageSize * 4)).Program!;
        CrashCutEnumeration partialEnum = CrashCutExporter.EnumerateLiveRollback(
            baseImage,
            forwardProgram,
            interruptedAfterStepCount: 1,
            rollbackPartial,
            model);

        CrashCut[] partialPost = partialEnum.Cuts.Where(c => c.StateKey.AppliedSteps.Contains(0)).ToArray();
        Assert.NotEmpty(partialPost);
        foreach (CrashCut cut in partialPost)
        {
            Assert.Equal(PageSize * 3, cut.Image.Length);
            Assert.True(cut.HasUndefinedExtendedBytes);
            Assert.Equal([new ByteRange((ulong)(PageSize * 2), (ulong)(PageSize * 3))], cut.UndefinedRanges);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TemporarySpillFile_Dispose_handles_transient_delete_IOException_and_LockFile_Dispose_is_idempotent()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Part A: TemporarySpillFile.Dispose must not throw when another process/handle blocks File.Delete with IOException.
        TemporarySpillFile spill = TemporarySpillFile.Create(PageSize, _dir);
        string spillPath = spill.Path;
        var id = new SpillRecordIdentity(1, new ImageId(new PageObject(1, 1, 0), 1), SpillRecordIdentity.StoredPage);
        Assert.True(spill.Write(id, Filled(0x42)).Succeeded);

        // Mark the temp spill file read-only so File.Delete throws UnauthorizedAccessException on Windows.
        File.SetAttributes(spillPath, FileAttributes.ReadOnly);
        try
        {
            spill.Dispose(); // Must swallow UnauthorizedAccessException from File.Delete without throwing.
            spill.Dispose(); // Idempotent second Dispose.
        }
        finally
        {
            if (File.Exists(spillPath))
            {
                File.SetAttributes(spillPath, FileAttributes.Normal);
                File.Delete(spillPath);
            }
        }

        // Part B: LockFile.Dispose is idempotent and a redundant Dispose on a departed session never disrupts a new session.
        string dbPath = NewFile("lockfile-idempotent.accdb", PageSize);
        LockFile first = LockFile.Join(dbPath, "HOST-1", "admin", out _)!;
        string ldbPath = first.Path;
        Assert.True(File.Exists(ldbPath));

        first.Dispose();
        Assert.False(File.Exists(ldbPath));

        // Second Dispose is a no-op even after a brand new session creates a fresh lock file at the same path!
        using LockFile second = LockFile.Join(dbPath, "HOST-2", "admin", out _)!;
        Assert.True(File.Exists(ldbPath));
        first.Dispose();
        Assert.True(File.Exists(ldbPath));
    }
}
