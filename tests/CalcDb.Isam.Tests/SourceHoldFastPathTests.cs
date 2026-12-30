using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Perf-3 lock-free <see cref="SourceHold"/> fast-path tests: verifies that <see cref="SourceHold.TryGetHeld"/> and
/// <see cref="SourceHold.TryGetBytes"/> stay valid across steady-state reads without re-pinning (including when
/// <see cref="PageCache.PublishedSerial"/> starts at <c>0</c>), revalidate cleanly when unrelated pages change, and
/// never return stale bytes after <see cref="PageCache.PublishReuse"/>, <see cref="PageCache.RefreshFromFile"/>, or
/// <see cref="PageCache.Publish(PrivateOverlay, IPositionedFile, PublicationOptions?)"/>.
/// </summary>
public sealed class SourceHoldFastPathTests
{
    private const int PageSize = 4096;

    private static byte[] MakeImage(int pageCount)
    {
        byte[] bytes = new byte[pageCount * PageSize];
        for (int p = 0; p < pageCount; p++)
        {
            bytes.AsSpan(p * PageSize, PageSize).Fill((byte)(0x10 + p));
        }
        return bytes;
    }

    private static byte[] Filled(byte value)
    {
        byte[] bytes = new byte[PageSize];
        bytes.AsSpan().Fill(value);
        return bytes;
    }

    [Fact]
    public void SourceHold_TryGetHeld_and_TryGetBytes_stay_valid_across_steady_state_reads_without_repinning()
    {
        using var file = new MemoryDatabaseFile(MakeImage(8), PageSize);
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        Assert.Equal(0UL, cache.PublishedSerial);

        using var hold = new SourceHold(new PageSource(cache));
        Assert.False(hold.TryGetHeld(2, out _, out _));

        // First TryGetBytes at PublishedSerial == 0 pins page 2 once and validates serial 0.
        Assert.True(hold.TryGetBytes(2, out ReadOnlyMemory<byte> first, out PinFailureKind? failure, out string? detail));
        Assert.Null(failure);
        Assert.Null(detail);
        Assert.Equal(0x12, first.Span[0]);
        long genAfterFirstPin = hold.Generation;
        CacheCounters countersAfterFirstPin = cache.Counters;
        Assert.Equal(1, countersAfterFirstPin.TotalPins);

        // Repeated TryGetHeld and TryGetBytes hit the lock-free fast path without re-pinning or changing Generation.
        for (int i = 0; i < 16; i++)
        {
            Assert.True(hold.TryGetHeld(2, out ReadOnlyMemory<byte> held, out long heldGen));
            Assert.Equal(genAfterFirstPin, heldGen);
            Assert.Equal(0x12, held.Span[0]);

            Assert.True(hold.TryGetBytes(2, out ReadOnlyMemory<byte> got, out _, out _));
            Assert.Equal(genAfterFirstPin, hold.Generation);
            Assert.Equal(0x12, got.Span[0]);
        }

        CacheCounters countersAfterSteady = cache.Counters;
        Assert.Equal(countersAfterFirstPin.Hits, countersAfterSteady.Hits);
        Assert.Equal(countersAfterFirstPin.Misses, countersAfterSteady.Misses);
        Assert.Equal(1, countersAfterSteady.TotalPins);

        // Publishing/reusing an unrelated page advances PublishedSerial; slow-path revalidation keeps the existing lease without re-pinning.
        file.WriteAt(3UL * PageSize, Filled(0x73));
        cache.PublishReuse(3);
        Assert.True(cache.PublishedSerial > 0);

        Assert.True(hold.TryGetHeld(2, out ReadOnlyMemory<byte> stillHeld, out long genAfterUnrelated));
        Assert.Equal(genAfterFirstPin, genAfterUnrelated);
        Assert.Equal(0x12, stillHeld.Span[0]);

        Assert.True(hold.TryGetBytes(2, out ReadOnlyMemory<byte> stillGot, out _, out _));
        Assert.Equal(genAfterFirstPin, hold.Generation);
        Assert.Equal(0x12, stillGot.Span[0]);
        Assert.Equal(countersAfterFirstPin.Hits, cache.Counters.Hits);
        Assert.Equal(countersAfterFirstPin.Misses, cache.Counters.Misses);

        // Release resets validation state; TryGetHeld returns false until pinned again.
        hold.Release();
        Assert.False(hold.TryGetHeld(2, out _, out _));
        Assert.Equal(0, cache.Counters.TotalPins);
    }

    [Fact]
    public void SourceHold_TryGetHeld_and_TryGetBytes_pick_up_PublishReuse_RefreshFromFile_and_Publish_never_returning_stale_bytes()
    {
        using var file = new MemoryDatabaseFile(MakeImage(8), PageSize);
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        ulong page = 4;

        using var hold = new SourceHold(new PageSource(cache));
        Assert.True(hold.TryGetBytes(page, out ReadOnlyMemory<byte> initial, out _, out _));
        Assert.Equal(0x14, initial.Span[0]);
        long gen0 = hold.Generation;

        // 1. PublishReuse (with 0 active views) must invalidate TryGetHeld and cause TryGetBytes to load the new page bytes.
        file.WriteAt(page * PageSize, Filled(0xA4));
        cache.PublishReuse(page);

        Assert.False(hold.TryGetHeld(page, out _, out _));
        Assert.True(hold.TryGetBytes(page, out ReadOnlyMemory<byte> afterReuse, out _, out _));
        Assert.Equal(0xA4, afterReuse.Span[0]);
        Assert.True(hold.Generation > gen0);
        long gen1 = hold.Generation;

        Assert.True(hold.TryGetHeld(page, out ReadOnlyMemory<byte> heldAfterReuse, out long heldGen1));
        Assert.Equal(gen1, heldGen1);
        Assert.Equal(0xA4, heldAfterReuse.Span[0]);

        // 2. RefreshFromFile must invalidate TryGetHeld and cause TryGetBytes to load the refreshed bytes.
        file.WriteAt(page * PageSize, Filled(0xB5));
        cache.RefreshFromFile([page]);

        Assert.False(hold.TryGetHeld(page, out _, out _));
        Assert.True(hold.TryGetBytes(page, out ReadOnlyMemory<byte> afterRefresh, out _, out _));
        Assert.Equal(0xB5, afterRefresh.Span[0]);
        Assert.True(hold.Generation > gen1);
        long gen2 = hold.Generation;

        // 3. Publish via PrivateOverlay must invalidate TryGetHeld and cause TryGetBytes to read the published bytes.
        using (PrivateOverlay overlay = cache.CreateOverlay(new LockerId(1)))
        {
            Assert.True(overlay.Edit(page, new WholePage(Filled(0xC6))).Succeeded);
            Assert.True(cache.Publish(overlay, file).Succeeded);
        }

        Assert.False(hold.TryGetHeld(page, out _, out _));
        Assert.True(hold.TryGetBytes(page, out ReadOnlyMemory<byte> afterPublish, out _, out _));
        Assert.Equal(0xC6, afterPublish.Span[0]);
        Assert.True(hold.Generation > gen2);

        Assert.True(hold.TryGetHeld(page, out ReadOnlyMemory<byte> heldAfterPublish, out _));
        Assert.Equal(0xC6, heldAfterPublish.Span[0]);
    }
}
