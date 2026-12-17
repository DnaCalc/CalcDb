namespace CalcDb.Storage.Tests;

/// <summary>W-03/cache-algorithms over controlled effects (II-03 §§3–4).</summary>
public sealed class PageCacheTests
{
    private const int PageSize = 4096;

    [Fact]
    public async Task Two_misses_share_one_load_with_independent_pins()
    {
        // T-PAGER-04
        var source = new ControlledSource { Gate = new ManualResetEventSlim(false) };
        var cache = new PageCache(source, 1, PageSize, 4);
        PinResult first = default;
        var leader = Task.Run(() => first = cache.Pin(17));
        Assert.True(source.LoadStarted.Wait(5000));
        PinResult second = default;
        var waiter = Task.Run(() => second = cache.Pin(17));
        SpinWait.SpinUntil(() => cache.Counters.CoalescedWaits == 1, 5000);
        source.Gate.Set();
        await Task.WhenAll(leader, waiter).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, source.Loads);
        Assert.Equal(1, cache.Counters.CoalescedWaits);
        Assert.NotSame(first.Pin, second.Pin);
        Assert.Equal(first.Pin!.Frame, second.Pin!.Frame);
        Assert.Equal(ControlledSource.Marker(first.Pin.Image), first.Pin.Bytes[0]);
        Assert.Equal(2, cache.Counters.TotalPins);
        first.Pin.Dispose();
        Assert.Equal(1, cache.Counters.TotalPins);
        Assert.Equal(ControlledSource.Marker(second.Pin.Image), second.Pin.Bytes[^1]);
        second.Pin.Dispose();
    }

    [Fact]
    public async Task The_leader_cancelling_does_not_cancel_a_read_another_waiter_needs()
    {
        // T-PAGER-05, first run
        var source = new ControlledSource { Gate = new ManualResetEventSlim(false) };
        var cache = new PageCache(source, 1, PageSize, 4);
        using var leaderCancel = new CancellationTokenSource();
        PinResult leaderResult = default;
        var leader = Task.Run(() => leaderResult = cache.Pin(5, cancellation: leaderCancel.Token));
        Assert.True(source.LoadStarted.Wait(5000));
        PinResult waiterResult = default;
        var waiter = Task.Run(() => waiterResult = cache.Pin(5));
        SpinWait.SpinUntil(() => cache.Counters.CoalescedWaits == 1, 5000);
        leaderCancel.Cancel();
        source.Gate.Set();
        await Task.WhenAll(leader, waiter).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(source.SawUnwanted);
        Assert.Equal(PinFailureKind.Cancelled, leaderResult.Failure);
        Assert.True(waiterResult.Succeeded);
        Assert.Equal(1, cache.Counters.TotalPins);
        waiterResult.Pin!.Dispose();
    }

    [Fact]
    public async Task When_every_owner_cancels_the_request_still_settles_before_the_frame_is_reused()
    {
        // T-PAGER-05, second run: one frame, so its reuse would be visible.
        var source = new ControlledSource { Gate = new ManualResetEventSlim(false) };
        var cache = new PageCache(source, 1, PageSize, 1);
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        PinResult ra = default, rb = default;
        var leader = Task.Run(() => ra = cache.Pin(9, cancellation: a.Token));
        Assert.True(source.LoadStarted.Wait(5000));
        var waiter = Task.Run(() => rb = cache.Pin(9, cancellation: b.Token));
        SpinWait.SpinUntil(() => cache.Counters.CoalescedWaits == 1, 5000);
        b.Cancel();
        await waiter.WaitAsync(TimeSpan.FromSeconds(5));
        a.Cancel();
        SpinWait.SpinUntil(() => source.SawUnwanted, 5000);
        Assert.True(source.SawUnwanted);
        // The request has not settled: its frame is still owned, so another page cannot take it.
        Assert.Equal(PinFailureKind.NoFrame, cache.Pin(10).Failure);
        source.Gate.Set();
        await leader.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PinFailureKind.Cancelled, ra.Failure);
        Assert.Equal(PinFailureKind.Cancelled, rb.Failure);
        // Nothing was abandoned: the image published (it settled successfully) and the frame is reclaimable.
        Assert.Equal(0, cache.Counters.TotalPins);
        PinResult other = cache.Pin(10);
        Assert.True(other.Succeeded);
        other.Pin!.Dispose();
    }

    [Fact]
    public void A_failed_load_publishes_nothing_and_frees_its_frame()
    {
        // T-PAGER-06 at the cache: an incomplete page never publishes.
        var source = new ControlledSource { Fails = i => i.Page.PageNumber == 3 };
        var cache = new PageCache(source, 1, PageSize, 1);
        PinResult failed = cache.Pin(3);
        Assert.Equal(PinFailureKind.LoadFailed, failed.Failure);
        Assert.False(cache.IsResident(cache.CurrentImage(3)));
        PinResult next = cache.Pin(4);
        Assert.True(next.Succeeded);
        Assert.Equal(1UL, next.Pin!.Frame.Generation); // the failed load's frame was rebound, not inherited
        next.Pin.Dispose();
    }

    [Fact]
    public void An_old_pin_keeps_its_image_after_the_page_is_reused()
    {
        // T-PAGER-09
        var source = new ControlledSource();
        var cache = new PageCache(source, 1, PageSize, 4);
        PagePin old = cache.Pin(17).Pin!;
        cache.PublishReuse(17);
        PagePin fresh = cache.Pin(17).Pin!;
        Assert.NotEqual(old.Image, fresh.Image);
        Assert.Equal(1UL, fresh.Image.Page.AllocationIncarnation);
        Assert.Equal(2, source.Loads);
        Assert.NotEqual(old.Bytes[0], fresh.Bytes[0]);
        Assert.Equal(ControlledSource.Marker(old.Image), old.Bytes[0]);
        old.Dispose();
        fresh.Dispose();
    }

    [Fact]
    public async Task A_load_that_settles_after_Close_does_not_publish()
    {
        // T-PAGER-09/15: no late publication into a closed session.
        var source = new ControlledSource { Gate = new ManualResetEventSlim(false) };
        var cache = new PageCache(source, 1, PageSize, 2);
        PinResult result = default;
        var leader = Task.Run(() => result = cache.Pin(1));
        Assert.True(source.LoadStarted.Wait(5000));
        cache.Close();
        source.Gate.Set();
        await leader.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PinFailureKind.SessionClosed, result.Failure);
        Assert.False(cache.IsResident(cache.CurrentImage(1)));
        Assert.Equal(PinFailureKind.SessionClosed, cache.Pin(2).Failure);
    }

    [Fact]
    public void All_frames_pinned_gives_an_explicit_outcome_in_bounded_probes()
    {
        // T-PAGER-10
        var cache = new PageCache(new ControlledSource(), 1, PageSize, 2);
        PagePin a = cache.Pin(1).Pin!;
        PagePin b = cache.Pin(2).Pin!;
        PinResult c = cache.Pin(3);
        Assert.Equal(PinFailureKind.NoFrame, c.Failure);
        Assert.Equal(0, cache.Counters.Evictions);
        Assert.True(cache.Counters.Probes <= 4);
        Assert.Equal(1, cache.Counters.NoFrameOutcomes);
        a.Dispose();
        PinResult d = cache.Pin(3);
        Assert.True(d.Succeeded);
        b.Dispose();
        d.Pin!.Dispose();
    }

    [Fact]
    public void A_long_scan_does_not_displace_a_hot_page()
    {
        // T-PAGER-15
        var source = new ControlledSource();
        var cache = new PageCache(source, 1, PageSize, 8, scanAllowance: 2);
        for (int i = 0; i < 3; i++)
        {
            cache.Pin(0).Pin!.Dispose(); // the hot TableDef
        }
        for (ulong page = 100; page < 400; page++)
        {
            cache.Pin(page, AdmissionClass.Scan).Pin!.Dispose();
            if (page % 50 == 0)
            {
                cache.Pin(0).Pin!.Dispose();
            }
        }
        Assert.True(cache.IsResident(cache.CurrentImage(0)));
        CacheCounters c = cache.Counters;
        Assert.True(c.ScanEvictions > 0);
        Assert.True(c.Hits >= 8);
        Assert.Equal(0, c.TotalPins);
    }

    [Fact]
    public void Shared_capacity_is_counted_once_and_pins_separately()
    {
        // T-EVID-37
        var cache = new PageCache(new ControlledSource(), 1, PageSize, 4);
        PagePin a = cache.Pin(8).Pin!;
        PagePin b = cache.Pin(8).Pin!;
        CacheCounters c = cache.Counters;
        Assert.Equal(1, c.ResidentImages);
        Assert.Equal(PageSize, c.ResidentImageBytes);
        Assert.Equal(2, c.TotalPins);
        Assert.Equal(1, c.PinnedFrames);
        a.Dispose();
        b.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.Bytes.Length);
    }

    [Fact]
    public void Scan_frame_count_stays_conserved_across_load_promotion_eviction_spill_and_overlay_reuse()
    {
        var disk = new MemoryFile();
        var spill = new PositionedSpillStore(disk, PageSize);
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 4, scanAllowance: 2, spill: spill);

        // Load two Scan frames.
        cache.Pin(1, AdmissionClass.Scan).Pin!.Dispose();
        cache.Pin(2, AdmissionClass.Scan).Pin!.Dispose();
        Assert.Equal(2, cache.Counters.ScanFrames);
        Conservation.Conserved(cache);

        // Promote page 1 from Scan to ReuseCandidate on a hit.
        cache.Pin(1, AdmissionClass.ReuseCandidate).Pin!.Dispose();
        Assert.Equal(1, cache.Counters.ScanFrames);
        Conservation.Conserved(cache);

        // Fill remaining two frames with Scan pages (3 Scan frames, 1 ReuseCandidate).
        cache.Pin(3, AdmissionClass.Scan).Pin!.Dispose();
        cache.Pin(4, AdmissionClass.Scan).Pin!.Dispose();
        Assert.Equal(3, cache.Counters.ScanFrames);
        Conservation.Conserved(cache);

        // Over scanAllowance (3 >= 2): Scan admission evicts a Scan frame and replaces it with another Scan frame.
        cache.Pin(5, AdmissionClass.Scan).Pin!.Dispose();
        Assert.Equal(3, cache.Counters.ScanFrames);
        Assert.Equal(1, cache.Counters.ScanEvictions);
        Conservation.Conserved(cache);

        // ReuseCandidate admission evicts a cold Scan frame and replaces it with ReuseCandidate.
        cache.Pin(6, AdmissionClass.ReuseCandidate).Pin!.Dispose();
        Assert.Equal(2, cache.Counters.ScanFrames);
        Conservation.Conserved(cache);

        // Register a read view, then publish an edit to a resident Scan page (5): its superseded Scan frame stays
        // resident as ResidentOnly owned by view history; spilling it transitions Immutable -> SpillInFlight -> Immutable.
        ImageId scanPage5 = cache.CurrentImage(5);
        using (ReadView view = cache.RegisterView().View!)
        {
            using PrivateOverlay overlay = cache.CreateOverlay(new LockerId(1));
            Assert.True(overlay.Edit(5, new BytePatch(0, [0x77])).Succeeded);
            using (PagePin sealedPin = overlay.Pin(5).Pin!)
            {
                Assert.Equal(0x77, sealedPin.Bytes[0]);
            }
            Conservation.Conserved(cache);
            Assert.True(cache.Publish(overlay, file).Succeeded);
            Conservation.Conserved(cache);

            if (cache.IsResident(scanPage5))
            {
                Assert.True(cache.Spill(scanPage5).Succeeded);
                Conservation.Conserved(cache);
            }
        }

        // Evict everything via ReuseCandidate misses so ScanFrames reaches 0.
        for (ulong p = 20; p < 30; p++)
        {
            cache.Pin(p, AdmissionClass.ReuseCandidate).Pin!.Dispose();
        }
        Assert.Equal(0, cache.Counters.ScanFrames);
        Conservation.Settled(cache);
    }

    [Fact]
    public void Rollback_extent_ownership_tracks_active_and_abandoned_lockers()
    {
        var source = new ControlledSource();
        var cache = new PageCache(source, fileIncarnation: 1, pageSize: PageSize, frameCount: 4);
        var locker1 = new LockerId(1);
        var locker2 = new LockerId(2);
        var locker3 = new LockerId(3);

        // Initial state: no pending extent.
        Assert.False(cache.HasPendingRollbackExtent);
        Assert.False(cache.HasOtherRollbackExtentOwner(locker1));

        // Abandoning or unregistering an unknown locker is a no-op.
        cache.AbandonRollbackExtentOwner(locker1);
        cache.UnregisterRollbackExtentOwner(locker1);
        Assert.False(cache.HasPendingRollbackExtent);

        // Register locker1 (idempotent).
        cache.RegisterRollbackExtentOwner(locker1);
        cache.RegisterRollbackExtentOwner(locker1);
        Assert.True(cache.HasPendingRollbackExtent);
        Assert.False(cache.HasOtherRollbackExtentOwner(locker1));
        Assert.True(cache.HasOtherRollbackExtentOwner(locker2));

        // Register locker2 alongside locker1.
        cache.RegisterRollbackExtentOwner(locker2);
        Assert.True(cache.HasPendingRollbackExtent);
        Assert.True(cache.HasOtherRollbackExtentOwner(locker1));
        Assert.True(cache.HasOtherRollbackExtentOwner(locker2));
        Assert.True(cache.HasOtherRollbackExtentOwner(locker3));

        // Unregister locker1 leaves locker2 active.
        cache.UnregisterRollbackExtentOwner(locker1);
        Assert.True(cache.HasPendingRollbackExtent);
        Assert.True(cache.HasOtherRollbackExtentOwner(locker1));
        Assert.False(cache.HasOtherRollbackExtentOwner(locker2));

        // Unregister locker2 clears the cache.
        cache.UnregisterRollbackExtentOwner(locker2);
        Assert.False(cache.HasPendingRollbackExtent);
        Assert.False(cache.HasOtherRollbackExtentOwner(locker1));

        // Abandoning an active owner keeps the pending extent visible to other lockers while letting the owner finish
        // its own closing commit and unregister.
        cache.RegisterRollbackExtentOwner(locker1);
        cache.AbandonRollbackExtentOwner(locker1);
        Assert.True(cache.HasPendingRollbackExtent);
        Assert.False(cache.HasOtherRollbackExtentOwner(locker1));
        Assert.True(cache.HasOtherRollbackExtentOwner(locker2));

        // Re-registering an abandoned owner promotes it cleanly, and unregistering clears it completely.
        cache.RegisterRollbackExtentOwner(locker1);
        cache.UnregisterRollbackExtentOwner(locker1);
        Assert.False(cache.HasPendingRollbackExtent);
        Assert.False(cache.HasOtherRollbackExtentOwner(locker2));

        // Direct unregister after abandon also clears the cache.
        cache.RegisterRollbackExtentOwner(locker2);
        cache.AbandonRollbackExtentOwner(locker2);
        Assert.True(cache.HasPendingRollbackExtent);
        cache.UnregisterRollbackExtentOwner(locker2);
        Assert.False(cache.HasPendingRollbackExtent);
        Assert.False(cache.HasOtherRollbackExtentOwner(locker1));
    }

    private sealed class ThrowingLoadSource(bool throwFirst = true) : IPageSource
    {
        private bool _shouldThrow = throwFirst;
        public int Loads { get; private set; }

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            Loads++;
            if (_shouldThrow)
            {
                _shouldThrow = false;
                throw new InvalidOperationException("injected source load fault");
            }
            frame.Span.Fill(0x42);
            return PageLoad.Complete;
        }
    }

    private sealed class ThrowingSpillStore : ISpillStore
    {
        public int PayloadSize => PageSize;
        public int LiveRecords => 0;

        public SpillWriteResult Write(in SpillRecordIdentity identity, ReadOnlyMemory<byte> payload) =>
            throw new IOException("injected spill fault");

        public SpillReadResult Read(SpillLocator locator, in SpillRecordIdentity expected, Memory<byte> payload) =>
            throw new NotSupportedException();

        public void Release(SpillLocator locator)
        {
        }
    }

    [Fact]
    public async Task Lead_exception_settles_load_and_frees_frame_for_waiters_and_subsequent_pins()
    {
        // II-03 §3.2: an unexpected exception in IPageSource.Load must still call CompleteLoad and release waiters.
        var source = new ThrowingLoadSource();
        var cache = new PageCache(source, fileIncarnation: 1, pageSize: PageSize, frameCount: 1);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => cache.Pin(4));
        Assert.Contains("injected source load fault", ex.Message);

        PinResult retry = cache.Pin(4);
        Assert.True(retry.Succeeded, $"{retry.Failure} {retry.Detail}");
        Assert.Equal(0x42, retry.Pin!.Bytes[0]);
        retry.Pin.Dispose();

        // Concurrent waiter unblocks cleanly rather than deadlocking when Lead throws.
        var slowSource = new SlowThrowingLoadSource();
        var cache2 = new PageCache(slowSource, fileIncarnation: 1, pageSize: PageSize, frameCount: 2);
        Task<PinResult> leader = Task.Run(() =>
        {
            try
            {
                return cache2.Pin(7);
            }
            catch (InvalidOperationException)
            {
                return default;
            }
        });
        Assert.True(slowSource.Entered.Wait(TimeSpan.FromSeconds(5)));
        PinResult waiter = default;
        Task waiterTask = Task.Run(() => waiter = cache2.Pin(7));
        Assert.True(SpinWait.SpinUntil(() => cache2.Counters.CoalescedWaits == 1, TimeSpan.FromSeconds(5)));
        slowSource.Release.Set();
        await Task.WhenAll(leader, waiterTask).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PinFailureKind.LoadFailed, waiter.Failure);
        PinResult next = cache2.Pin(8);
        Assert.True(next.Succeeded, $"{next.Failure} {next.Detail}");
        Assert.Equal(0x88, next.Pin!.Bytes[0]);
        next.Pin.Dispose();
        Conservation.Settled(cache);
        Conservation.Settled(cache2);
    }

    private sealed class SlowThrowingLoadSource : IPageSource
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            if (image.Page.PageNumber == 7)
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(5), unwanted);
                throw new InvalidOperationException("injected concurrent load fault");
            }
            frame.Span.Fill(0x88);
            return PageLoad.Complete;
        }
    }

    [Fact]
    public void SpillCore_exception_restores_frame_state_and_conservation()
    {
        // II-03 §5.2: an exception from ISpillStore.Write must still decrement IoReferences, restore FrameState, and count SpillFailures.
        var cache = new PageCache(new ControlledSource(), fileIncarnation: 1, pageSize: PageSize, frameCount: 2, spill: new ThrowingSpillStore());
        PrivateOverlay overlay = cache.CreateOverlay(new LockerId(1));
        ImageId rev = overlay.Edit(1, new BytePatch(0, [0xAA])).Image!.Value;

        Assert.Throws<IOException>(() => cache.Spill(rev));
        Assert.Equal(1, cache.Counters.SpillFailures);
        Assert.True(cache.IsResident(rev));

        using (PagePin pin = overlay.Pin(1).Pin!)
        {
            Assert.Equal(0xAA, pin.Bytes[0]);
        }
        overlay.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public async Task Cancelled_leader_whose_source_honors_unwanted_and_fails_load_receives_Cancelled_while_non_cancelled_waiter_receives_LoadFailed()
    {
        // II-03 §4.1, T-PAGER-05 (BUG-REV-004): Part 1 - solo leader cancels and source honors unwanted by failing the load.
        var soloSource = new ControlledSource { Gate = new ManualResetEventSlim(false) };
        soloSource.Fails = image => image.Page.PageNumber == 11 && soloSource.SawUnwanted;
        var soloCache = new PageCache(soloSource, 1, PageSize, frameCount: 1);
        using var soloCts = new CancellationTokenSource();

        PinResult soloResult = default;
        Task soloLeader = Task.Run(() => soloResult = soloCache.Pin(11, cancellation: soloCts.Token));
        Assert.True(soloSource.LoadStarted.Wait(TimeSpan.FromSeconds(5)));

        soloCts.Cancel();
        Assert.True(SpinWait.SpinUntil(() => soloSource.SawUnwanted, TimeSpan.FromSeconds(5)));
        soloSource.Gate.Set();
        await soloLeader.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(soloResult.Succeeded);
        Assert.Equal(PinFailureKind.Cancelled, soloResult.Failure);
        Assert.Null(soloResult.Detail);
        Assert.False(soloCache.IsResident(soloCache.CurrentImage(11)));
        // Frame was cleanly released and can be reused.
        PinResult afterCancel = soloCache.Pin(12);
        Assert.True(afterCancel.Succeeded, $"{afterCancel.Failure} {afterCancel.Detail}");
        afterCancel.Pin!.Dispose();
        Conservation.Settled(soloCache);

        // Part 2 - leader cancels while a non-cancelled waiter shares the load and the source genuinely fails:
        // leader receives Cancelled, while the non-cancelled waiter still receives LoadFailed with failure detail.
        var sharedSource = new ControlledSource
        {
            Gate = new ManualResetEventSlim(false),
            Fails = _ => true,
        };
        var sharedCache = new PageCache(sharedSource, 1, PageSize, frameCount: 2);
        using var leaderCts = new CancellationTokenSource();

        PinResult leaderResult = default;
        PinResult waiterResult = default;
        Task leaderTask = Task.Run(() => leaderResult = sharedCache.Pin(13, cancellation: leaderCts.Token));
        Assert.True(sharedSource.LoadStarted.Wait(TimeSpan.FromSeconds(5)));
        Task waiterTask = Task.Run(() => waiterResult = sharedCache.Pin(13));
        Assert.True(SpinWait.SpinUntil(() => sharedCache.Counters.CoalescedWaits == 1, TimeSpan.FromSeconds(5)));

        leaderCts.Cancel();
        sharedSource.Gate.Set();
        await Task.WhenAll(leaderTask, waiterTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(sharedSource.SawUnwanted);
        Assert.False(leaderResult.Succeeded);
        Assert.Equal(PinFailureKind.Cancelled, leaderResult.Failure);
        Assert.False(waiterResult.Succeeded);
        Assert.Equal(PinFailureKind.LoadFailed, waiterResult.Failure);
        Assert.Contains("controlled failure", waiterResult.Detail, StringComparison.Ordinal);
        Conservation.Settled(sharedCache);
    }
}