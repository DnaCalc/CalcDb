using CalcDb.Storage;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Regression tests for BUG-CRB-129 (Storage coherence, PublishReuse retirement, linked cancellation in
/// SharedLockRequestCoordinator, and generation-tagged FIFO scan eviction queue).
/// </summary>
public sealed class Wave74StorageFixesTests
{
    private const int PageSize = 4096;

    private sealed class DelegateValidator(Func<ExternalResourceTarget, byte[], ExternalCaptureContext, ExternalValidationOutcome> fn)
        : IExternalReferenceValidator
    {
        public ExternalValidationOutcome ValidateAndDiscover(in ExternalResourceTarget target, ReadOnlySpan<byte> pageBytes, in ExternalCaptureContext context) =>
            fn(target, pageBytes.ToArray(), context);
    }

    private sealed class GatedSource : IPageSource
    {
        private readonly Dictionary<ulong, byte> _markers = [];
        public ManualResetEventSlim? Gate { get; set; }
        public ManualResetEventSlim LoadStarted { get; } = new(false);
        public int Loads { get; private set; }

        public void SetMarker(ulong page, byte marker) => _markers[page] = marker;

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            Loads++;
            LoadStarted.Set();
            Gate?.Wait(unwanted);
            byte marker = _markers.TryGetValue(image.Page.PageNumber, out byte m)
                ? m
                : (byte)((image.Page.PageNumber + image.Page.AllocationIncarnation * 31) & 0xFF);
            frame.Span.Fill(marker);
            return PageLoad.Complete;
        }
    }

    private sealed class BlockingCancelableNativeAdapter : INativeRangeAdapter
    {
        public ManualResetEventSlim AcquireEntered { get; } = new(false);

        public NativeRangeAcquireResult Acquire(NativeRangeRequest request, string? canonicalAliasGroup = null, CancellationToken cancellation = default)
        {
            request.Outcome = NativeRangeOutcome.Pending;
            AcquireEntered.Set();
            try
            {
                cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (ObjectDisposedException)
            {
            }
            if (cancellation.IsCancellationRequested)
            {
                request.CancellationRequested = true;
                request.Outcome = NativeRangeOutcome.Aborted;
                return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: "Aborted via linked token.");
            }
            request.Outcome = NativeRangeOutcome.Failed;
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: "Timed out waiting for cancellation.");
        }

        public NativeRangeReleaseResult Release(NativeGrant grant) =>
            new(true, NativeGrantReleaseState.Released);
    }

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private static NativeSharingProfile CreateQualifiedProfile() =>
        new()
        {
            EngineAndFileContext = new("ACE16", "ACCDB", "PageMode"),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "Default",
            EffectiveObservedSetting = "PageMode",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Read topology",
                    OffsetAndLengthRule = _ => (0x100000UL, 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3/read-path-index-relocate-coherence"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
            ],
            ReadWindowRecipe = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = new("READ-ID", true, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"]),
            EditAndUpdateRecipes = new("WRITE-TIMING", true, ["r-q71-rlock4/write-fail-cancel-vs-close-release"]),
            StructuralAndAllocationRecipes = new("WRITE-TREE", true, ["r-lock-3-4-txn/write-tree-unique-candidate"]),
            PublicationAndRollbackRecipes = new("WRITE-FAIL", true, ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"]),
            FailureAndClosePolicy = new("WRITE-FAIL", true, ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"]),
        };

    [Fact]
    public void CaptureNativeInput_sets_UntilRefreshBoundary_when_releasing_on_seal_and_UntilWindowRelease_when_held()
    {
        byte[] initial = new byte[PageSize * 4];
        initial.AsSpan(PageSize, PageSize).Fill(0x42);
        var mem = new MemoryDatabaseFile(initial, PageSize);
        var cache = new PageCache(new FilePageSource(mem, PageSize, 4, (ulong)initial.Length), mem.Incarnation, PageSize, 8);
        var adapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = CreateQualifiedProfile();
        var validator = new DelegateValidator((_, _, _) => new ExternalValidationOutcome(true));

        // ReleaseRolesOnSeal: true -> roles settle at seal, certificate remains live until refresh boundary.
        ExternalCaptureResult sealedCapture = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                new LockerId(1),
                1,
                1,
                2,
                [],
                [new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 1, null, 1, NativeIntentRole.ReadTopology)],
                3,
                (ulong)initial.Length,
                ReleaseRolesOnSeal: true),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(8, PageSize * 8L, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, sealedCapture.Kind);
        NativeReadCertificate sealedCert = sealedCapture.OwnedInput!.Certificate;
        Assert.Equal(CertificateValidityBoundary.UntilRefreshBoundary, sealedCert.ValidUntilTransition);
        Assert.Empty(adapter.ActiveGrants);
        Assert.True(sealedCert.IsLive);
        Assert.True(cache.CanReuseExternalCachedImage(1, sealedCert, out _));

        // ReleaseRolesOnSeal: false -> roles stay held, certificate dies automatically when those grants release.
        ExternalCaptureResult heldCapture = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                new LockerId(2),
                2,
                1,
                2,
                [],
                [new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 1, null, 1, NativeIntentRole.ReadTopology)],
                3,
                (ulong)initial.Length,
                ReleaseRolesOnSeal: false),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(8, PageSize * 8L, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, heldCapture.Kind);
        NativeReadCertificate heldCert = heldCapture.OwnedInput!.Certificate;
        Assert.Equal(CertificateValidityBoundary.UntilWindowRelease, heldCert.ValidUntilTransition);
        Assert.Single(adapter.ActiveGrants);
        Assert.True(heldCert.IsLive);

        Assert.True(adapter.Release(heldCert.NativeLeaseReceipts[0], new LockerId(2)).Succeeded);
        Assert.False(heldCert.IsLive);
        Assert.False(cache.CanReuseExternalCachedImage(1, heldCert, out _));
    }

    [Fact]
    public async Task PublishReuse_preserves_view_coherence_guards_busy_pages_and_never_bricks_unowned_frames()
    {
        var source = new GatedSource();
        source.SetMarker(1, 0x11);
        source.SetMarker(2, 0x22);
        source.SetMarker(3, 0x33);
        var cache = new PageCache(source, 1, PageSize, frameCount: 2);

        // 1. Unowned resident frame after PublishReuse is reclaimed rather than permanently bricked.
        using (PagePin p1 = cache.Pin(1).Pin!)
        {
            Assert.Equal((byte)0x11, p1.Bytes[0]);
        }
        source.SetMarker(1, 0x99);
        cache.PublishReuse(1);

        // Both frames of the 2-frame cache must still be usable (not bricked by old allocation of page 1).
        using (PagePin fresh1 = cache.Pin(1).Pin!)
        using (PagePin p2 = cache.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x99, fresh1.Bytes[0]);
            Assert.Equal((byte)0x22, p2.Bytes[0]);
        }

        // 2. Pinned old frame stays valid until unpinned, then becomes reclaimable (not bricked).
        PagePin heldOld = cache.Pin(1).Pin!;
        source.SetMarker(1, 0xAA);
        cache.PublishReuse(1);
        using (PagePin freshAfterHeld = cache.Pin(1).Pin!)
        {
            Assert.Equal((byte)0x99, heldOld.Bytes[0]);
            Assert.Equal((byte)0xAA, freshAfterHeld.Bytes[0]);
        }
        heldOld.Dispose();
        // Now fill both frames with pages 2 and 3; succeeds only if heldOld's frame became reclaimable.
        using (PagePin p2 = cache.Pin(2).Pin!)
        using (PagePin p3 = cache.Pin(3).Pin!)
        {
            Assert.Equal((byte)0x22, p2.Bytes[0]);
            Assert.Equal((byte)0x33, p3.Bytes[0]);
        }

        // 3. Registered ReadView keeps resident pre-reuse bytes and never serves post-reuse bytes for unbacked pages.
        var cache2 = new PageCache(source, 1, PageSize, frameCount: 4);
        source.SetMarker(5, 0x55);
        using (PagePin preload = cache2.Pin(5).Pin!)
        {
            Assert.Equal((byte)0x55, preload.Bytes[0]);
        }
        using (ReadView view = cache2.RegisterView().View!)
        {
            source.SetMarker(5, 0x5F);
            source.SetMarker(6, 0x6F);
            cache2.PublishReuse(5); // page 5 was resident -> retained for view
            cache2.PublishReuse(6); // page 6 was unbacked -> view must get NoSource, never post-reuse 0x6F

            using (PagePin viewP5 = view.Pin(5).Pin!)
            {
                Assert.Equal((byte)0x55, viewP5.Bytes[0]);
            }
            using (PagePin liveP5 = cache2.Pin(5).Pin!)
            {
                Assert.Equal((byte)0x5F, liveP5.Bytes[0]);
            }
            PinResult viewP6 = view.Pin(6);
            Assert.False(viewP6.Succeeded);
            Assert.Equal(PinFailureKind.NoSource, viewP6.Failure);
        }

        // 4. Active load guards PublishReuse with InvalidOperationException.
        var gated = new GatedSource { Gate = new ManualResetEventSlim(false) };
        var cache3 = new PageCache(gated, 1, PageSize, frameCount: 4);
        var loadTask = Task.Run(() => cache3.Pin(9));
        Assert.True(gated.LoadStarted.Wait(5000));
        Assert.Throws<InvalidOperationException>(() => cache3.PublishReuse(9));
        gated.Gate.Set();
        using (PagePin done = (await loadTask.WaitAsync(TimeSpan.FromSeconds(5))).Pin!)
        {
            Assert.NotNull(done);
        }

        // 5. Active publication guards PublishReuse with InvalidOperationException.
        using PrivateOverlay overlay = cache3.CreateOverlay(new LockerId(1));
        Assert.True(overlay.Edit(9, new BytePatch(0, [1])).Succeeded);
        using PublicationAttempt attempt = cache3.BeginPublication(overlay).Attempt!;
        Assert.True(attempt.ClaimAdmission().Succeeded);
        Assert.True(attempt.SelectAndReserve().Succeeded);
        Assert.Throws<InvalidOperationException>(() => cache3.PublishReuse(9));
    }

    [Fact]
    public async Task SharedLockRequestCoordinator_cancels_in_flight_native_wait_via_RequestCancellation_and_caller_token()
    {
        // Part A: RequestCancellation cancels blocking nativeAdapter.Acquire via linked token.
        var coordinator = new SharedLockRequestCoordinator();
        var localLocks = new LocalLockManager();
        var blockingAdapter = new BlockingCancelableNativeAdapter();
        var locker = new LockerId(10);

        LockRequest req = coordinator.ReserveRequest(
            locker,
            "ws-1",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Page(1)"],
            localFootprint: [new LockResource(1, LockPurpose.DataPage)],
            expandedNativePlan:
            [
                new NativeRangeRequest
                {
                    RequestId = 1,
                    Generation = 1,
                    LogicalOwnerId = locker,
                    FileSessionIncarnation = 1,
                    ResourceNamespace = NativeResourceNamespace.LockFile,
                    Offset = 0x400000UL,
                    Length = 1UL,
                    SharedOrExclusive = NativeLockMode.Exclusive,
                    WaitIntent = NativeWaitIntent.Wait,
                },
            ],
            planGeneration: 1,
            waitPolicy: LockWaitPolicy.NoWait);

        Task<LockRequestResult> task = Task.Run(() => coordinator.AcquireResources(
            req,
            localLocks,
            LockLifetime.Transaction,
            new ImmediateScheduler(),
            blockingAdapter));

        Assert.True(blockingAdapter.AcquireEntered.Wait(5000));
        Assert.True(coordinator.RequestCancellation(req.RequestId, req.SlotGeneration));

        LockRequestResult res = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(res.Succeeded);
        Assert.Equal(LockRequestPrimaryOutcome.CancelledBeforeGrant, res.Request.PrimaryOutcome);
        Assert.Equal(LockRequestState.Settled, res.Request.State);
        Assert.Null(localLocks.Holding(1));

        // Part B: Caller CancellationToken cancels blocking nativeAdapter.Acquire as well.
        var blockingAdapter2 = new BlockingCancelableNativeAdapter();
        using var cts = new CancellationTokenSource();
        LockRequest req2 = coordinator.ReserveRequest(
            locker,
            "ws-1",
            ownerIncarnation: 1,
            fileSessionIncarnation: 1,
            protocolId: "PageMode",
            semanticResourceSet: ["Page(2)"],
            localFootprint: [new LockResource(2, LockPurpose.DataPage)],
            expandedNativePlan:
            [
                new NativeRangeRequest
                {
                    RequestId = 2,
                    Generation = 1,
                    LogicalOwnerId = locker,
                    FileSessionIncarnation = 1,
                    ResourceNamespace = NativeResourceNamespace.LockFile,
                    Offset = 0x400004UL,
                    Length = 1UL,
                    SharedOrExclusive = NativeLockMode.Exclusive,
                    WaitIntent = NativeWaitIntent.Wait,
                },
            ],
            planGeneration: 1,
            waitPolicy: LockWaitPolicy.NoWait);

        Task<LockRequestResult> task2 = Task.Run(() => coordinator.AcquireResources(
            req2,
            localLocks,
            LockLifetime.Transaction,
            new ImmediateScheduler(),
            blockingAdapter2,
            cancellation: cts.Token));

        Assert.True(blockingAdapter2.AcquireEntered.Wait(5000));
        cts.Cancel();

        LockRequestResult res2 = await task2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(res2.Succeeded);
        Assert.Equal(LockRequestPrimaryOutcome.CancelledBeforeGrant, res2.Request.PrimaryOutcome);
        Assert.Equal(LockRequestState.Settled, res2.Request.State);
        Assert.Null(localLocks.Holding(2));
    }

    [Fact]
    public void PageCache_scan_queue_drops_stale_generations_remains_bounded_and_preserves_FIFO_order()
    {
        var source = new GatedSource();
        var cache = new PageCache(source, 1, PageSize, frameCount: 4, scanAllowance: 2);

        // Interleave scan loads and reuse loads so CLOCK repeatedly evicts/promotes scan slots without hitting scan allowance.
        for (ulong round = 0; round < 40; round++)
        {
            ulong scanPage = 100 + round;
            using (PagePin s = cache.Pin(scanPage, AdmissionClass.Scan).Pin!)
            {
                _ = s.Bytes[0];
            }
            for (ulong hot = 1; hot <= 4; hot++)
            {
                using PagePin h = cache.Pin(hot + round * 4, AdmissionClass.ReuseCandidate).Pin!;
                _ = h.Bytes[0];
            }
        }

        // Queue must stay bounded (never accumulating unbounded duplicate/stale slot entries).
        Assert.True(cache.ScanOrderCountForTest <= cache.FrameCount, $"Expected bounded scan queue <= {cache.FrameCount}, got {cache.ScanOrderCountForTest}.");

        // Now verify strict FIFO scan eviction among two scan pages while two reuse pages stay resident.
        var fifoCache = new PageCache(source, 1, PageSize, frameCount: 4, scanAllowance: 2);
        using (PagePin h1 = fifoCache.Pin(1, AdmissionClass.ReuseCandidate).Pin!) { }
        using (PagePin h2 = fifoCache.Pin(2, AdmissionClass.ReuseCandidate).Pin!) { }
        using (PagePin s1 = fifoCache.Pin(10, AdmissionClass.Scan).Pin!) { } // oldest scan
        using (PagePin s2 = fifoCache.Pin(11, AdmissionClass.Scan).Pin!) { } // newer scan

        // Loading a 3rd scan page must evict s1 (page 10, FIFO oldest) and keep s2 (page 11) + hot pages 1 & 2.
        using (PagePin s3 = fifoCache.Pin(12, AdmissionClass.Scan).Pin!) { }
        Assert.False(fifoCache.IsResident(fifoCache.CurrentImage(10)));
        Assert.True(fifoCache.IsResident(fifoCache.CurrentImage(11)));
        Assert.True(fifoCache.IsResident(fifoCache.CurrentImage(12)));
        Assert.True(fifoCache.IsResident(fifoCache.CurrentImage(1)));
        Assert.True(fifoCache.IsResident(fifoCache.CurrentImage(2)));
    }
}
