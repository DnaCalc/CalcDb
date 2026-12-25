namespace CalcDb.Storage.Tests;

/// <summary>
/// Demand-allocated frame blocks on <see cref="PageCache"/> (II-03 §3.2): a large frame cap (e.g. 16,384 frames = 64 MiB)
/// allocates pinned blocks only as pages are touched while keeping zero evictions across multi-hundred-page random-access
/// working sets and preserving all conservation / CLOCK / scan-admission invariants.
/// </summary>
public sealed class PageCacheDemandAllocationTests
{
    private const int PageSize = 4096;

    [Fact]
    public void Large_capacity_cache_over_small_working_set_allocates_only_touched_blocks()
    {
        var source = new MarkerPageSource();
        var cache = new PageCache(source, fileIncarnation: 1, PageSize, frameCount: 16_384);

        // Before any pin: zero pinned blocks allocated, conservation quiescent.
        Assert.Equal(16_384, cache.FrameCount);
        Assert.Equal(0, cache.AllocatedFrameCount);
        Assert.Equal(0, cache.AllocatedFrameBytes);
        CacheConservation initial = cache.CheckConservation();
        Assert.True(initial.Quiescent);
        Assert.Empty(initial.Violations);

        // Touch 42 unique pages (typical small ACCDB): only 1 block of 64 frames (256 KiB) allocated, never 64 MiB.
        for (ulong p = 0; p < 42; p++)
        {
            using PinLeaseResult pin = cache.PinLease(p);
            Assert.True(pin.Succeeded);
            Assert.Equal((byte)(p & 0xFF), pin.Bytes[0]);
        }

        Assert.Equal(64, cache.AllocatedFrameCount);
        Assert.Equal(64L * PageSize, cache.AllocatedFrameBytes);
        Assert.Equal(42, cache.Counters.ResidentImages);
        Assert.Equal(42, cache.Counters.Misses);
        Assert.Equal(0, cache.Counters.Evictions);
        Assert.Empty(cache.CheckConservation().Violations);

        // Re-reading all 42 pages hits 100% in RAM with 0 additional loads or allocations.
        for (ulong p = 0; p < 42; p++)
        {
            using PinLeaseResult pin = cache.PinLease(p);
            Assert.True(pin.Succeeded);
            Assert.Equal((byte)(p & 0xFF), pin.Bytes[0]);
        }
        Assert.Equal(64, cache.AllocatedFrameCount);
        Assert.Equal(42, cache.Counters.Hits);
        Assert.Equal(42, cache.Counters.Misses);
        Assert.Equal(42, source.Loads);
        Assert.Empty(cache.CheckConservation().Violations);
    }

    [Fact]
    public void Random_access_400_page_working_set_grows_on_demand_with_zero_evictions_and_zero_post_warmup_misses()
    {
        var source = new MarkerPageSource();
        var cache = new PageCache(source, fileIncarnation: 1, PageSize, frameCount: 16_384);

        // Warm-up: 400 pages touched in pseudo-random non-sequential order.
        for (int i = 0; i < 400; i++)
        {
            ulong page = (ulong)((i * 73) % 400);
            using PinLeaseResult pin = cache.PinLease(page);
            Assert.True(pin.Succeeded);
            Assert.Equal((byte)(page & 0xFF), pin.Bytes[0]);
        }

        // 400 pages -> ceil(400 / 64) = 7 blocks = 448 frames allocated (~1.75 MiB), 0 evictions.
        Assert.Equal(448, cache.AllocatedFrameCount);
        Assert.Equal(400, cache.Counters.ResidentImages);
        Assert.Equal(400, cache.Counters.Misses);
        Assert.Equal(0, cache.Counters.Evictions);
        Assert.Equal(400, source.Loads);

        // Post-warmup: 2,000 mixed random accesses across all 400 pages -> 100% hits, 0 misses, 0 evictions, 0 loads.
        for (int i = 0; i < 2000; i++)
        {
            ulong page = (ulong)((i * 197 + 13) % 400);
            using PinLeaseResult pin = cache.PinLease(page);
            Assert.True(pin.Succeeded);
            Assert.Equal((byte)(page & 0xFF), pin.Bytes[0]);
        }

        Assert.Equal(448, cache.AllocatedFrameCount);
        Assert.Equal(2000, cache.Counters.Hits);
        Assert.Equal(400, cache.Counters.Misses);
        Assert.Equal(0, cache.Counters.Evictions);
        Assert.Equal(400, source.Loads);
        CacheConservation conservation = cache.CheckConservation();
        Assert.True(conservation.Quiescent);
        Assert.Empty(conservation.Violations);
    }

    [Fact]
    public void Small_capacity_cache_transitions_cleanly_from_demand_growth_to_clock_eviction()
    {
        var source = new MarkerPageSource();
        var cache = new PageCache(source, fileIncarnation: 1, PageSize, frameCount: 10, framesPerBlock: 4);

        // Pin pages 0..3 -> 1st block (4 frames).
        for (ulong p = 0; p < 4; p++)
        {
            using PinLeaseResult pin = cache.PinLease(p);
            Assert.True(pin.Succeeded);
        }
        Assert.Equal(4, cache.AllocatedFrameCount);
        Assert.Equal(0, cache.Counters.Evictions);

        // Pin pages 4..9 -> 2nd block (+4 = 8), 3rd tail block (+2 = 10), still 0 evictions.
        for (ulong p = 4; p < 10; p++)
        {
            using PinLeaseResult pin = cache.PinLease(p);
            Assert.True(pin.Succeeded);
        }
        Assert.Equal(10, cache.AllocatedFrameCount);
        Assert.Equal(0, cache.Counters.Evictions);

        // Pin pages 10..14 -> triggers CLOCK eviction; AllocatedFrameCount stays capped at 10.
        for (ulong p = 10; p < 15; p++)
        {
            using PinLeaseResult pin = cache.PinLease(p);
            Assert.True(pin.Succeeded);
        }
        Assert.Equal(10, cache.AllocatedFrameCount);
        Assert.Equal(5, cache.Counters.Evictions);
        Assert.Equal(10, cache.Counters.ResidentImages);
        Assert.Empty(cache.CheckConservation().Violations);
    }

    [Fact]
    public void Invalid_frames_per_block_or_block_byte_overflow_is_rejected_eagerly()
    {
        var source = new MarkerPageSource();
        Assert.Throws<ArgumentOutOfRangeException>(() => new PageCache(source, 1, PageSize, frameCount: 16, framesPerBlock: 0));
        Assert.Throws<OverflowException>(() => new PageCache(source, 1, PageSize, frameCount: int.MaxValue, framesPerBlock: int.MaxValue));
    }

    private sealed class MarkerPageSource : IPageSource
    {
        public int Loads { get; private set; }

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            Loads++;
            frame.Span.Fill((byte)(image.Page.PageNumber & 0xFF));
            return PageLoad.Complete;
        }
    }
}
