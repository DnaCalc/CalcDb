using System.Diagnostics;

using Xunit.Abstractions;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Equivalence, coherence, spill-safety, and O(1) scaling tests for <see cref="PageCache.Prepare"/>'s non-rebased fast
/// copy path (II-09 §23, w195-speed).
/// </summary>
[Collection(StorageAllocationBudgets.Name)]
public sealed class Wave195PrepareFastCopyTests(ITestOutputHelper output)
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);

    [Fact]
    public void NonRebased_Prepare_fast_copy_matches_delta_replay_across_resident_spilled_wholepage_and_encoded_pages()
    {
        // 1. Multi-hundred-delta single-page commit (resident, with nested CommitScope + RollbackScope).
        {
            var file = new ControlledFile(PageSize);
            var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 8);
            byte[] expected = file.Page(17).ToArray();
            List<CountingBytePatch> committedDeltas = [];

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            for (int i = 0; i < 300; i++)
            {
                int offset = (i * 13) % (PageSize - 4);
                byte[] bytes = [(byte)(i & 0xFF), (byte)((i * 7) & 0xFF), (byte)((i ^ 0x5A) & 0xFF), (byte)(i >> 1)];
                var delta = new CountingBytePatch(offset, bytes);
                Assert.True(overlay.Edit(17, delta).Succeeded);
                bytes.CopyTo(expected, offset);
                committedDeltas.Add(delta);
            }

            overlay.BeginScope();
            for (int i = 0; i < 50; i++)
            {
                int offset = (i * 31) % (PageSize - 2);
                byte[] bytes = [(byte)(0xC0 + (i & 0x1F)), (byte)(0x80 + (i & 0x3F))];
                var delta = new CountingBytePatch(offset, bytes);
                Assert.True(overlay.Edit(17, delta).Succeeded);
                bytes.CopyTo(expected, offset);
                committedDeltas.Add(delta);
            }
            overlay.CommitScope();

            overlay.BeginScope();
            Assert.True(overlay.Edit(17, new CountingBytePatch(0, [0xDE, 0xAD, 0xBE, 0xEF])).Succeeded);
            overlay.RollbackScope();

            PublicationOutcome outcome = cache.Publish(overlay, file);
            Assert.True(outcome.Succeeded, outcome.Failure);
            Assert.Equal(expected, file.Page(17).ToArray());
            // Every committed delta was applied once during EditOverlay and 0 times during Prepare.
            Assert.All(committedDeltas, d => Assert.Equal(1, d.ApplyCount));
            overlay.Dispose();
            Conservation.Settled(cache);
        }

        // 2. Newly allocated page beyond file extent (WholePage + 200 subsequent deltas, non-rebased).
        {
            var file = new ControlledFile(PageSize) { Extent = 20UL * PageSize };
            var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 8);
            const ulong newPage = 20;
            cache.NoteExtent(newPage + 1);

            byte[] seed = new byte[PageSize];
            for (int i = 0; i < PageSize; i++)
            {
                seed[i] = (byte)((i * 3 + 11) & 0xFF);
            }
            byte[] expected = seed.ToArray();
            var whole = new CountingWholePage(seed);
            List<CountingBytePatch> patches = [];

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            Assert.True(overlay.Edit(newPage, whole).Succeeded);
            for (int i = 0; i < 200; i++)
            {
                int offset = (i * 19) % (PageSize - 3);
                byte[] bytes = [(byte)i, (byte)(i ^ 0xA5), (byte)(255 - (i & 0xFF))];
                var patch = new CountingBytePatch(offset, bytes);
                Assert.True(overlay.Edit(newPage, patch).Succeeded);
                bytes.CopyTo(expected, offset);
                patches.Add(patch);
            }

            PublicationOutcome outcome = cache.Publish(overlay, file);
            Assert.True(outcome.Succeeded, outcome.Failure);
            Assert.Equal(21UL * PageSize, file.Extent);
            Assert.Equal(expected, file.Page(newPage).ToArray());
            Assert.Equal(1, whole.ApplyCount);
            Assert.All(patches, d => Assert.Equal(1, d.ApplyCount));
            overlay.Dispose();
            Conservation.Settled(cache);
        }

        // 3a. Tight spill-backed cache (FrameCount == 1): two WholePage pages + 120 in-place deltas each, spilled
        // before Publish, so SelectAndReserve sets SpillBacked == true and Prepare runs the dynamic-slot path with
        // zero spare RAM frames.
        {
            var spill = new PositionedSpillStore(new MemoryFile(), PageSize);
            var file = new ControlledFile(PageSize);
            var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 1, spill: spill);
            byte[] seed5 = file.Page(5).ToArray();
            byte[] seed6 = file.Page(6).ToArray();
            byte[] expected5 = seed5.ToArray();
            byte[] expected6 = seed6.ToArray();
            var whole5 = new CountingWholePage(seed5);
            var whole6 = new CountingWholePage(seed6);
            List<CountingBytePatch> patches = [];

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            Assert.True(overlay.Edit(5, whole5).Succeeded);
            for (int i = 0; i < 120; i++)
            {
                int offset = (i * 29) % (PageSize - 2);
                byte[] bytes = [(byte)(i + 1), (byte)(i ^ 0x3C)];
                var patch = new CountingBytePatch(offset, bytes);
                Assert.True(overlay.Edit(5, patch).Succeeded);
                bytes.CopyTo(expected5, offset);
                patches.Add(patch);
            }
            Assert.True(overlay.Edit(6, whole6).Succeeded);
            for (int i = 0; i < 120; i++)
            {
                int offset = (i * 31) % (PageSize - 2);
                byte[] bytes = [(byte)(i + 7), (byte)(i ^ 0x5A)];
                var patch = new CountingBytePatch(offset, bytes);
                Assert.True(overlay.Edit(6, patch).Succeeded);
                bytes.CopyTo(expected6, offset);
                patches.Add(patch);
            }

            // Force both overlayPage.Current images out of the single RAM frame into spill before Publish.
            ImageId rev5 = overlay.PrivateImage(5)!.Value;
            ImageId rev6 = overlay.PrivateImage(6)!.Value;
            using (PagePin other = cache.Pin(9).Pin!)
            {
                Assert.False(cache.IsResident(rev5));
                Assert.True(cache.IsSpilled(rev5));
                Assert.False(cache.IsResident(rev6));
                Assert.True(cache.IsSpilled(rev6));
            }

            using PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
            PublicationOutcome outcome = attempt.Run(file);
            Assert.True(outcome.Succeeded, outcome.Failure);
            Assert.True(attempt.SpillBacked);
            Assert.Equal(expected5, file.Page(5).ToArray());
            Assert.Equal(expected6, file.Page(6).ToArray());
            Assert.Equal(1, whole5.ApplyCount);
            Assert.Equal(1, whole6.ApplyCount);
            Assert.All(patches, d => Assert.Equal(1, d.ApplyCount));
            Assert.True(cache.Counters.SpillLoads >= 2);
            overlay.Dispose();
            Conservation.Settled(cache, spill);
        }

        // 3a-ii. Spill-backed dynamic-slot path with NeedsBase == true (3 edited pages on a 2-frame cache so
        // SelectAndReserve selects SpillBacked == true and Prepare uses spilledBaseCopy + dynamicSlot).
        {
            var spill = new PositionedSpillStore(new MemoryFile(), PageSize);
            var file = new ControlledFile(PageSize);
            var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 2, spill: spill);
            Dictionary<ulong, byte[]> expectedByPage = new()
            {
                [5] = file.Page(5).ToArray(),
                [6] = file.Page(6).ToArray(),
                [7] = file.Page(7).ToArray(),
            };
            List<CountingBytePatch> patches = [];

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            foreach (ulong pg in expectedByPage.Keys)
            {
                for (int i = 0; i < 40; i++)
                {
                    int offset = (i * 41 + (int)pg) % (PageSize - 2);
                    byte[] bytes = [(byte)(((int)pg * 17) + i), (byte)(i ^ 0x6D)];
                    var patch = new CountingBytePatch(offset, bytes);
                    Assert.True(overlay.Edit(pg, patch).Succeeded);
                    bytes.CopyTo(expectedByPage[pg], offset);
                    patches.Add(patch);
                }
            }

            using PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
            PublicationOutcome outcome = attempt.Run(file);
            Assert.True(outcome.Succeeded, outcome.Failure);
            Assert.True(attempt.SpillBacked);
            foreach ((ulong pg, byte[] expected) in expectedByPage)
            {
                Assert.Equal(expected, file.Page(pg).ToArray());
            }
            Assert.All(patches, d => Assert.Equal(1, d.ApplyCount));
            Assert.True(cache.Counters.SpillLoads >= 1);
            overlay.Dispose();
            Conservation.Settled(cache, spill);
        }

        // 3b. Exact 2-frame cache where page.Input + page.FinalSlot occupy both frames while overlayPage.Current is spilled.
        {
            var spill = new PositionedSpillStore(new MemoryFile(), PageSize);
            var file = new ControlledFile(PageSize);
            var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 2, spill: spill);
            byte[] expected = file.Page(6).ToArray();
            List<CountingBytePatch> patches = [];

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            for (int i = 0; i < 64; i++)
            {
                int offset = i * 40;
                byte[] bytes = [(byte)(0x40 + i), (byte)(0x80 + i)];
                var patch = new CountingBytePatch(offset, bytes);
                Assert.True(overlay.Edit(6, patch).Succeeded);
                bytes.CopyTo(expected, offset);
                patches.Add(patch);
            }

            ImageId currentRev = overlay.PrivateImage(6)!.Value;
            Assert.True(cache.Spill(currentRev).Succeeded);
            using (PagePin p1 = cache.Pin(10).Pin!)
            using (PagePin p2 = cache.Pin(11).Pin!)
            {
                Assert.False(cache.IsResident(currentRev));
            }

            // BeginPublication pins page 6's Old image (slot 0); SelectAndReserve reserves FinalSlot (slot 1).
            // Prepare must load spilled currentRev directly into FinalSlot without reserving a 3rd frame.
            using PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
            PublicationOutcome outcome = attempt.Run(file);
            Assert.True(outcome.Succeeded, outcome.Failure);
            Assert.False(attempt.SpillBacked);
            Assert.Equal(expected, file.Page(6).ToArray());
            Assert.All(patches, d => Assert.Equal(1, d.ApplyCount));
            Assert.Equal(1, cache.Counters.SpillLoads);
            overlay.Dispose();
            Conservation.Settled(cache, spill);
        }

        // 3c. Damaged spill record for overlayPage.Current falls back to base + delta replay and never writes corrupt bytes.
        {
            var disk = new MemoryFile();
            var spill = new PositionedSpillStore(disk, PageSize);
            var file = new ControlledFile(PageSize);
            var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 2, spill: spill);
            byte[] expected = file.Page(8).ToArray();
            var patch = new CountingBytePatch(100, [0x77, 0x88, 0x99]);
            byte[] patchBytes = [0x77, 0x88, 0x99];
            patchBytes.CopyTo(expected, 100);

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            ImageId currentRev = overlay.Edit(8, patch).Image!.Value;
            Assert.True(cache.Spill(currentRev).Succeeded);
            using (PagePin p1 = cache.Pin(12).Pin!)
            using (PagePin p2 = cache.Pin(13).Pin!)
            {
                Assert.False(cache.IsResident(currentRev));
            }

            disk.Damage(SpillRecordFormat.HeaderSize + 100);
            PublicationOutcome outcome = cache.Publish(overlay, file);
            Assert.True(outcome.Succeeded, outcome.Failure);
            Assert.Equal(expected, file.Page(8).ToArray());
            Assert.Equal(1, cache.Counters.SpillRejects);
            Assert.Equal(2, patch.ApplyCount); // 1 during EditOverlay + 1 fallback replay in Prepare
            overlay.Dispose();
            Conservation.Settled(cache, spill);
        }

        // 4. Codec-transformed (encrypted) page: non-rebased fast copy preserves stored-domain encoding without re-encoding.
        {
            var codec = new CountingXorCodec();
            var file = new ControlledFile(PageSize);
            var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 8, codec: codec);
            byte[] expectedDecoded = new byte[PageSize];
            codec.Decode(3, file.Page(3), expectedDecoded);
            List<CountingBytePatch> patches = [];

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            for (int i = 0; i < 150; i++)
            {
                int offset = (i * 23) % (PageSize - 4);
                byte[] bytes = [(byte)(i ^ 0x11), (byte)(i + 5), (byte)(0xFF - i), (byte)(i * 3)];
                var patch = new CountingBytePatch(offset, bytes);
                Assert.True(overlay.Edit(3, patch).Succeeded);
                bytes.CopyTo(expectedDecoded, offset);
                patches.Add(patch);
            }

            int decodeBeforePublish = codec.DecodeCount;
            int encodeBeforePublish = codec.EncodeCount;
            PublicationOutcome outcome = cache.Publish(overlay, file);
            Assert.True(outcome.Succeeded, outcome.Failure);
            Assert.Equal(decodeBeforePublish, codec.DecodeCount);
            Assert.Equal(encodeBeforePublish, codec.EncodeCount);

            byte[] expectedStored = new byte[PageSize];
            codec.Encode(3, expectedDecoded, expectedStored);
            Assert.Equal(expectedStored, file.Page(3).ToArray());
            Assert.All(patches, d => Assert.Equal(1, d.ApplyCount));
            overlay.Dispose();
            Conservation.Settled(cache);
        }

        // 5. RetainBeforeImages + PageBracket ChangedSpan equivalence on non-rebased fast copy.
        {
            var file = new ControlledFile(PageSize);
            var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 8);
            byte[] originalPage1 = file.Page(1).ToArray();
            byte[] expectedPage1 = originalPage1.ToArray();
            expectedPage1[20] = 0xAA; // inside bracket [16, 32)
            expectedPage1[500] = 0xBB; // outside bracket

            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
            var pBracket = new CountingBytePatch(20, [0xAA]);
            var pBody = new CountingBytePatch(500, [0xBB]);
            Assert.True(overlay.Edit(1, pBracket).Succeeded);
            Assert.True(overlay.Edit(1, pBody).Succeeded);

            var options = new PublicationOptions
            {
                Bracket = new PageBracket(1, new PageSpan(16, 32)),
                RetainBeforeImages = true,
            };
            using PublicationAttempt attempt = cache.BeginPublication(overlay, retainBeforeImages: true).Attempt!;
            Assert.True(attempt.Run(file, options).Succeeded);
            Assert.Equal(expectedPage1, file.Page(1).ToArray());
            Assert.Equal(1, pBracket.ApplyCount);
            Assert.Equal(1, pBody.ApplyCount);
            // Bracket page had non-bracket changes at 500 -> before-bracket + full body + after-bracket (3 transfers).
            Assert.Equal(3, attempt.Program!.Effects.Count(e => e.Kind == EffectKind.Transfer && e.PageNumber == 1));
            overlay.Dispose();
            Conservation.Settled(cache);
        }
    }

    [Fact]
    public void Rebased_Prepare_still_replays_deltas_and_revalidates_footprints()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 16);

        // Disjoint rebase: Locker A edits offsets 100..299, Locker B commits offset 500 first, then Locker A publishes.
        using PrivateOverlay a = cache.CreateOverlay(LockerA);
        using PrivateOverlay b = cache.CreateOverlay(LockerB);
        List<CountingBytePatch> aPatches = [];
        for (int i = 0; i < 100; i++)
        {
            var patch = new CountingBytePatch(100 + (i * 2), [(byte)(i + 1), (byte)(0xFF - i)]);
            Assert.True(a.Edit(17, patch).Succeeded);
            aPatches.Add(patch);
        }
        Assert.True(b.Edit(17, new BytePatch(500, [0x5B, 0x6C])).Succeeded);
        Assert.True(cache.Publish(b, file).Succeeded);

        PublicationOutcome aOutcome = cache.Publish(a, file);
        Assert.True(aOutcome.Succeeded, aOutcome.Failure);
        // Every delta of A ran once in EditOverlay AND once in Prepare because page 17 was rebased.
        Assert.All(aPatches, p => Assert.Equal(2, p.ApplyCount));
        ReadOnlySpan<byte> committed = file.Page(17);
        Assert.Equal(0x5B, committed[500]);
        Assert.Equal(0x6C, committed[501]);
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal((byte)(i + 1), committed[100 + (i * 2)]);
            Assert.Equal((byte)(0xFF - i), committed[101 + (i * 2)]);
        }

        // Conflicting rebase: Locker B changes byte 200 after Locker A accepted a delta over byte 200 -> RebaseConflict.
        Assert.True(a.Edit(17, new CountingBytePatch(200, [0xAA])).Succeeded);
        Assert.True(b.Edit(17, new BytePatch(200, [0xBB])).Succeeded);
        Assert.True(cache.Publish(b, file).Succeeded);

        PublicationOutcome conflict = cache.Publish(a, file);
        Assert.False(conflict.Succeeded);
        Assert.NotNull(conflict.Conflict);
        Assert.Equal(17UL, conflict.Conflict!.Value.Page);
        Assert.Equal(0, conflict.Conflict!.Value.DeltaIndex);
        Assert.Equal(0xBB, file.Page(17)[200]);

        a.Dispose();
        b.Dispose();
        Conservation.Settled(cache);
    }

    [Fact]
    public void NonRebased_Prepare_time_stays_O1_independent_of_delta_count()
    {
        // Warm JIT before timing.
        _ = MeasurePrepareUs(deltaCount: 4, iterations: 16);

        double t1 = MeasurePrepareBestOf(deltaCount: 1, iterations: 200);
        double t2000 = MeasurePrepareBestOf(deltaCount: 2_000, iterations: 200);
        double ratio = t2000 / Math.Max(t1, 0.01);
        output.WriteLine($"Non-rebased Prepare: 1 delta={t1:F2} us, 2000 deltas={t2000:F2} us, ratio={ratio:F2}x");

        // Replaying 2,000 deltas over a page scales ~O(N) (hundreds of x slower); fast copy is a single 4 KB memcpy
        // independent of delta count. Keep a generous ceiling for OS scheduling jitter while still catching O(N) regression.
        Assert.True(ratio < 8.0, $"Non-rebased Prepare grew {ratio:F2}x from 1 delta ({t1:F2} us) to 2000 deltas ({t2000:F2} us)");
    }

    private static double MeasurePrepareBestOf(int deltaCount, int iterations, int attempts = 3)
    {
        double best = MeasurePrepareUs(deltaCount, iterations);
        for (int i = 1; i < attempts; i++)
        {
            double sample = MeasurePrepareUs(deltaCount, iterations);
            if (sample < best)
            {
                best = sample;
            }
        }
        return best;
    }

    private static double MeasurePrepareUs(int deltaCount, int iterations)
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 16);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        var patches = new CountingBytePatch[deltaCount];
        for (int i = 0; i < deltaCount; i++)
        {
            int offset = (i * 17) % (PageSize - 4);
            var patch = new CountingBytePatch(offset, [(byte)i, (byte)(i >> 8), 0x55, 0xAA]);
            Assert.True(overlay.Edit(4, patch).Succeeded);
            patches[i] = patch;
        }

        long totalTicks = 0;
        for (int iter = 0; iter < iterations; iter++)
        {
            using PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
            Assert.True(attempt.ClaimAdmission().Succeeded);
            Assert.True(attempt.SelectAndReserve().Succeeded);

            long t0 = Stopwatch.GetTimestamp();
            PublicationOutcome prepared = attempt.Prepare();
            totalTicks += Stopwatch.GetTimestamp() - t0;
            Assert.True(prepared.Succeeded, prepared.Failure);
        }

        Assert.All(patches, p => Assert.Equal(1, p.ApplyCount));
        overlay.Dispose();
        Conservation.Settled(cache);
        return totalTicks * (1_000_000.0 / Stopwatch.Frequency) / iterations;
    }

    private sealed class CountingBytePatch(int offset, byte[] bytes) : IPageDelta
    {
        public int ApplyCount { get; private set; }

        public DeltaFootprint Footprint => new(offset, bytes.Length);

        public void Apply(Span<byte> decodedPage)
        {
            ApplyCount++;
            bytes.CopyTo(decodedPage[offset..]);
        }
    }

    private sealed class CountingWholePage(byte[] bytes) : IPageDelta
    {
        public int ApplyCount { get; private set; }

        public bool ReplacesPage => true;

        public DeltaFootprint Footprint => DeltaFootprint.None;

        public void Apply(Span<byte> decodedPage)
        {
            ApplyCount++;
            bytes.CopyTo(decodedPage);
        }
    }

    private sealed class CountingXorCodec : IPageCodec
    {
        public int DecodeCount { get; private set; }
        public int EncodeCount { get; private set; }

        public bool Transforms(ulong pageNumber) => pageNumber > 0;

        public void Decode(ulong pageNumber, ReadOnlySpan<byte> stored, Span<byte> decoded)
        {
            DecodeCount++;
            byte key = (byte)((pageNumber * 37) ^ 0xA5);
            for (int i = 0; i < stored.Length; i++)
            {
                decoded[i] = (byte)(stored[i] ^ key ^ (byte)i);
            }
        }

        public void Encode(ulong pageNumber, ReadOnlySpan<byte> decoded, Span<byte> stored)
        {
            EncodeCount++;
            byte key = (byte)((pageNumber * 37) ^ 0xA5);
            for (int i = 0; i < decoded.Length; i++)
            {
                stored[i] = (byte)(decoded[i] ^ key ^ (byte)i);
            }
        }
    }
}
