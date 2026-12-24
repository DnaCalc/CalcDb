namespace CalcDb.Storage.Tests;

/// <summary>
/// Regression and concurrency tests for <see cref="PagePinLease"/>, <see cref="PageHold.TryGetLease"/>, and
/// <see cref="PageCache"/> miss-path pooling (II-03 §3.3, §4.1–§4.3, W-03, RQ-PERF-01/02, perf-pagepin-struct, tgpb).
/// </summary>
public sealed class Wave111StoragePerfTests
{
    private const int PageSize = 4096;

    [Fact]
    public void PagePinLease_double_dispose_is_idempotent_and_stale_copy_cannot_corrupt_other_pins()
    {
        var source = new ControlledSource();
        var cache = new PageCache(source, 1, PageSize, 8);

        // Default empty lease is safe to dispose and throws on Bytes/Memory access.
        PagePinLease empty = default;
        Assert.False(empty.IsHeld);
        empty.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = empty.Bytes.Length);
        Assert.Throws<ObjectDisposedException>(() => _ = empty.Memory.Length);

        PinLeaseResult firstRes = cache.PinLease(5);
        Assert.True(firstRes.Succeeded);
        PagePinLease first = firstRes.TakeLease();
        firstRes.Dispose(); // moving cleared firstRes, so disposing it is a no-op
        Assert.Equal(1, cache.Counters.TotalPins);

        // Second lease on the same frame stays valid even if a stale copy of the first is disposed twice.
        using PinLeaseResult second = cache.PinLease(5);
        Assert.True(second.Succeeded);
        Assert.Equal(2, cache.Counters.TotalPins);

        PagePinLease staleCopy = first;
        PagePinLease moved = first.Move();
        Assert.False(first.IsHeld);
        first.Dispose(); // source of Move is cleared: safe no-op
        Assert.Equal(2, cache.Counters.TotalPins);

        moved.Dispose();
        moved.Dispose(); // double-Dispose on same variable: idempotent no-op
        Assert.Equal(1, cache.Counters.TotalPins);
        Assert.Throws<ObjectDisposedException>(() => _ = moved.Bytes.Length);

        // Stale copy must NOT steal second's pin count; it throws InvalidOperationException and leaves TotalPins == 1.
        Assert.Throws<InvalidOperationException>(() => staleCopy.Dispose());
        Assert.Equal(1, cache.Counters.TotalPins);
        Assert.Equal(ControlledSource.Marker(second.Image), second.Bytes[0]);

        second.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void PagePinLease_exceeding_64_concurrent_leases_on_same_frame_falls_back_safely()
    {
        var source = new ControlledSource();
        var cache = new PageCache(source, 1, PageSize, 4);

        const int leaseCount = 72;
        var leases = new PagePinLease[leaseCount];
        for (int i = 0; i < leaseCount; i++)
        {
            PinLeaseResult res = cache.PinLease(3);
            Assert.True(res.Succeeded);
            leases[i] = res.TakeLease();
        }
        Assert.Equal(leaseCount, cache.Counters.TotalPins);
        Assert.Equal(1, cache.Counters.PinnedFrames);

        byte expected = ControlledSource.Marker(cache.CurrentImage(3));
        for (int i = 0; i < leaseCount; i++)
        {
            Assert.Equal(expected, leases[i].Bytes[0]);
        }

        // Release in interleaved order (fallback leases + bit-tracked leases mixed).
        // Verify fallback (>64) lease double-dispose and stale-copy dispose are idempotent via PagePin._released
        // and leave all 64 bit-tracked leases intact.
        PagePinLease fallbackCopy = leases[65];
        leases[65].Dispose();
        leases[65].Dispose();
        fallbackCopy.Dispose();
        Assert.Equal(leaseCount - 1, cache.Counters.TotalPins);

        for (int i = leaseCount - 1; i >= 0; i -= 2)
        {
            leases[i].Dispose();
        }
        for (int i = 0; i < leaseCount; i += 2)
        {
            leases[i].Dispose();
        }

        // Re-acquiring after full release must reuse bit tracking cleanly.
        using (PinLeaseResult after = cache.PinLease(3))
        {
            Assert.True(after.Succeeded);
            Assert.Equal(expected, after.Bytes[0]);
        }
        Conservation.Settled(cache);
    }

    [Fact]
    public void PagePinLease_works_with_PrivateOverlay_ReadView_PageHold_and_Decode()
    {
        var source = new ControlledSource();
        var cache = new PageCache(source, 1, PageSize, 8);

        using (ReadView view = cache.RegisterView().View!)
        using (PrivateOverlay overlay = cache.CreateOverlay(new LockerId(1)))
        {
            Assert.True(overlay.Edit(2, new WriteByteDelta(0, 0xCC)).Succeeded);

            using PinLeaseResult overlayLease = overlay.PinLease(2);
            Assert.True(overlayLease.Succeeded);
            Assert.Equal(0xCC, overlayLease.Bytes[0]);

            using PinLeaseResult viewLease = view.PinLease(2);
            Assert.True(viewLease.Succeeded);
            Assert.Equal(ControlledSource.Marker(cache.CurrentImage(2)), viewLease.Bytes[0]);

            byte[] decoded = new byte[PageSize];
            PagePinLease owned = viewLease.TakeLease();
            using (owned)
            {
                cache.Decode(in owned, decoded);
                Assert.Equal(ControlledSource.Marker(cache.CurrentImage(2)), decoded[0]);
            }
        }

        using (var hold = new PageHold(cache))
        {
            Assert.True(hold.TryGetLease(0, out ReadOnlyMemory<byte> p0, out ImageId img0, out _, out _));
            Assert.Equal(ControlledSource.Marker(img0), p0.Span[0]);
            Assert.Equal(1, hold.Pins);

            // Second lookup on the same page reuses the held lease without re-pinning.
            Assert.True(hold.TryGetLease(0, out ReadOnlyMemory<byte> p0Again, out _, out _, out _));
            Assert.Equal(p0.Span[0], p0Again.Span[0]);
            Assert.Equal(1, hold.Pins);

            // Moving to page 1 releases page 0's lease and acquires page 1's lease.
            Assert.True(hold.TryGetLease(1, out ReadOnlyMemory<byte> p1, out ImageId img1, out _, out _));
            Assert.Equal(ControlledSource.Marker(img1), p1.Span[0]);
            Assert.Equal(2, hold.Pins);
        }

        Conservation.Settled(cache);
    }

    [Fact]
    public async Task LoadToken_lazy_events_and_pooling_preserve_concurrent_coalescing_and_cancellation()
    {
        var source = new ControlledSource();
        var cache = new PageCache(source, 1, PageSize, 8);

        // Warm pools with uncontended misses and evictions.
        for (ulong p = 0; p < 24; p++)
        {
            using PinLeaseResult warm = cache.PinLease(p);
            Assert.True(warm.Succeeded);
        }

        // 1. Concurrent lead + coalesced followers on a pooled LoadToken (verifies lazy Done event creation).
        using var gate1 = new ManualResetEventSlim(false);
        source.Gate = gate1;
        source.LoadStarted.Reset();
        var leadTask = Task.Factory.StartNew(() =>
        {
            using PinLeaseResult res = cache.PinLease(100);
            Assert.True(res.Succeeded);
            return res.Bytes[0];
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(source.LoadStarted.Wait(TimeSpan.FromSeconds(30)));

        Task<byte>[] followers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
        {
            using PinLeaseResult res = cache.PinLease(100);
            Assert.True(res.Succeeded);
            return res.Bytes[0];
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        Assert.True(SpinWait.SpinUntil(() => cache.Counters.CoalescedWaits == 4, TimeSpan.FromSeconds(30)));
        gate1.Set();

        byte expected100 = ControlledSource.Marker(cache.CurrentImage(100));
        Assert.Equal(expected100, await leadTask);
        foreach (Task<byte> f in followers)
        {
            Assert.Equal(expected100, await f);
        }

        // 2. Cancelable leader + follower cancellation (verifies lazy Unwanted CTS fires when all cancel).
        using var gate2 = new ManualResetEventSlim(false);
        source.Gate = gate2;
        source.LoadStarted.Reset();
        using var leadCts = new CancellationTokenSource();
        using var followerCts = new CancellationTokenSource();

        var cancelLead = Task.Factory.StartNew(() =>
        {
            using PinLeaseResult res = cache.PinLease(200, cancellation: leadCts.Token);
            return res.Failure;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(source.LoadStarted.Wait(TimeSpan.FromSeconds(30)));

        var cancelFollower = Task.Factory.StartNew(() =>
        {
            using PinLeaseResult res = cache.PinLease(200, cancellation: followerCts.Token);
            return res.Failure;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(SpinWait.SpinUntil(() => cache.Counters.CoalescedWaits == 5, TimeSpan.FromSeconds(30)));

        leadCts.Cancel();
        Assert.False(source.SawUnwanted); // follower still wants it
        followerCts.Cancel();
        Assert.Equal(PinFailureKind.Cancelled, await cancelFollower);
        Assert.True(SpinWait.SpinUntil(() => source.SawUnwanted, TimeSpan.FromSeconds(30)));

        gate2.Set();
        Assert.Equal(PinFailureKind.Cancelled, await cancelLead);

        source.Gate = null;
        Conservation.Settled(cache);
    }

    [Fact]
    public async Task NonCancelable_leader_with_canceling_follower_completes_cleanly_without_unwanted_signal()
    {
        var source = new ControlledSource();
        var cache = new PageCache(source, 1, PageSize, 8);

        // Warm pool with an uncontended miss first.
        using (PinLeaseResult warm = cache.PinLease(0))
        {
            Assert.True(warm.Succeeded);
        }

        using var gate = new ManualResetEventSlim(false);
        source.Gate = gate;
        source.LoadStarted.Reset();

        // Non-cancelable leader (_unwanted stays null) coalesced with a cancelable follower that cancels mid-load.
        var leadTask = Task.Factory.StartNew(() =>
        {
            using PinLeaseResult res = cache.PinLease(77, cancellation: CancellationToken.None);
            Assert.True(res.Succeeded);
            return res.Bytes[0];
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(source.LoadStarted.Wait(TimeSpan.FromSeconds(30)));

        using var followerCts = new CancellationTokenSource();
        var followerTask = Task.Factory.StartNew(() =>
        {
            using PinLeaseResult res = cache.PinLease(77, cancellation: followerCts.Token);
            return res.Failure;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(SpinWait.SpinUntil(() => cache.Counters.CoalescedWaits == 1, TimeSpan.FromSeconds(30)));

        followerCts.Cancel();
        Assert.Equal(PinFailureKind.Cancelled, await followerTask);
        Assert.False(source.SawUnwanted);

        gate.Set();
        Assert.Equal(ControlledSource.Marker(cache.CurrentImage(77)), await leadTask);

        source.Gate = null;
        Conservation.Settled(cache);
    }

    private sealed class WriteByteDelta(int offset, byte value) : IPageDelta
    {
        public void Apply(Span<byte> page) => page[offset] = value;
    }
}
