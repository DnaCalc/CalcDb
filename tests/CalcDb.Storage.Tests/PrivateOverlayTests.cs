using System.Buffers.Binary;

namespace CalcDb.Storage.Tests;

/// <summary>W-03/private-images-coherence, slice "Private overlay" (II-03 §5.1, §8; II-09 §23).</summary>
public sealed class PrivateOverlayTests
{
    private const int PageSize = 4096;
    private static readonly LockerId A = new(1);
    private static readonly LockerId B = new(2);

    [Fact]
    public void The_first_edit_copies_the_complete_page_and_unknown_bytes_survive()
    {
        var file = new ControlledFile(PageSize);
        byte[] page = new byte[PageSize];
        Random.Shared.NextBytes(page); // bytes the pager does not understand
        file.Set(17, page);
        var cache = new PageCache(file, 1, PageSize, 8);
        using (PrivateOverlay a = cache.CreateOverlay(A))
        {
            EditResult edit = a.Edit(17, new BytePatch(0x0FFB, [9, 0, 0, 0]));
            Assert.True(edit.Succeeded);
            using (PagePin mine = a.Pin(17).Pin!)
            {
                byte[] expected = page.ToArray();
                new byte[] { 9, 0, 0, 0 }.CopyTo(expected, 0x0FFB);
                Assert.True(mine.Bytes.SequenceEqual(expected));
                Assert.NotEqual(cache.CurrentImage(17), mine.Image);
            }
            using (PagePin committed = cache.Pin(17).Pin!)
            {
                Assert.True(committed.Bytes.SequenceEqual(page)); // the committed image is untouched
            }
            Conservation.Quiescent(cache);
        }
        Assert.Equal(0, file.Writes);
        Conservation.Settled(cache);
    }

    [Fact]
    public void A_pinned_revision_is_sealed_and_the_next_edit_makes_a_new_revision()
    {
        // II-03 §5.1: a private image exposed to a reader becomes immutable.
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);
        using PrivateOverlay a = cache.CreateOverlay(A);
        ImageId first = a.Edit(17, new BytePatch(10, [1])).Image!.Value;
        Assert.Equal(first, a.Edit(17, new BytePatch(11, [2])).Image); // unsealed and unshared: mutated in place
        using PagePin reader = a.Pin(17).Pin!;
        ImageId second = a.Edit(17, new BytePatch(12, [3])).Image!.Value;
        Assert.NotEqual(first, second);
        Assert.Equal(ControlledFile.Marker(17), reader.Bytes[12]); // the reader's sealed bytes did not change
        Assert.Equal(1, reader.Bytes[10]);
        reader.Dispose();
        a.Rollback();
        Conservation.Settled(cache);
    }

    [Fact]
    public void Rolling_back_a_scope_restores_its_before_images_and_keeps_the_outer_scope()
    {
        // II-03 §5.1 scope-before images; nested scopes commit into their parent.
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 12);
        using PrivateOverlay a = cache.CreateOverlay(A);
        Assert.True(a.Edit(17, new BytePatch(100, [0x11])).Succeeded);
        Assert.Equal(1, a.BeginScope());
        Assert.True(a.Edit(17, new BytePatch(101, [0x22])).Succeeded);
        Assert.True(a.Edit(18, new BytePatch(100, [0x33])).Succeeded); // first touched in the inner scope
        Conservation.Conserved(cache);
        a.RollbackScope();
        Assert.Equal(0, a.Depth);
        using (PagePin p17 = a.Pin(17).Pin!)
        {
            Assert.Equal(0x11, p17.Bytes[100]);
            Assert.Equal(ControlledFile.Marker(17), p17.Bytes[101]);
        }
        Assert.Null(a.PrivateImage(18));
        using (PagePin p18 = a.Pin(18).Pin!)
        {
            Assert.Equal(ControlledFile.Marker(18), p18.Bytes[100]);
        }

        a.BeginScope();
        a.Edit(17, new BytePatch(101, [0x44]));
        a.BeginScope();
        a.Edit(17, new BytePatch(102, [0x55]));
        a.CommitScope(); // depth 2 into depth 1: its before image is not needed by depth 1, which has its own
        a.RollbackScope(); // depth 1 removes both
        using (PagePin p17 = a.Pin(17).Pin!)
        {
            Assert.Equal(0x11, p17.Bytes[100]);
            Assert.Equal(ControlledFile.Marker(17), p17.Bytes[101]);
            Assert.Equal(ControlledFile.Marker(17), p17.Bytes[102]);
        }
        a.BeginScope();
        a.Edit(17, new BytePatch(103, [0x66]));
        a.CommitScope(); // into the transaction scope
        Assert.True(cache.Publish(a, file).Succeeded);
        byte[] written = file.Page(17);
        Assert.Equal(new byte[] { 0x11, ControlledFile.Marker(17), ControlledFile.Marker(17), 0x66 }, written[100..104]);
        Assert.Equal(1, file.Writes);
        Conservation.Settled(cache);
    }

    [Fact]
    public void Two_lockers_have_separate_overlays_of_the_same_page()
    {
        // II-03 §5.1: the overlay belongs to a LockerId, not to the file session.
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);
        using PrivateOverlay a = cache.CreateOverlay(A);
        using PrivateOverlay b = cache.CreateOverlay(B);
        Assert.Throws<InvalidOperationException>(() => cache.CreateOverlay(A));
        a.Edit(17, new BytePatch(0, [0xAA]));
        b.Edit(17, new BytePatch(1, [0xBB]));
        Assert.NotEqual(a.PrivateImage(17), b.PrivateImage(17));
        using (PagePin pa = a.Pin(17).Pin!)
        using (PagePin pb = b.Pin(17).Pin!)
        {
            Assert.Equal(new byte[] { 0xAA, ControlledFile.Marker(17) }, pa.Bytes[..2].ToArray());
            Assert.Equal(new byte[] { ControlledFile.Marker(17), 0xBB }, pb.Bytes[..2].ToArray());
        }
        b.Rollback(); // removes only B's scope
        using (PagePin pa = a.Pin(17).Pin!)
        {
            Assert.Equal(0xAA, pa.Bytes[0]);
        }
        a.Dispose();
        b.Dispose();
        Assert.Equal(0, file.Writes);
        Conservation.Settled(cache);
    }

    /// <summary>
    /// T-PAGER-17 over F-76 (II-09 §23): two local lockers own separate overlays of page 17. A changes row 0 (7→9) and
    /// allocates page 80 (clears 01 at 0x0FCA); B changes row 1 (100→101) and allocates page 81 (clears 02). Every
    /// commit/rollback combination in both orders: the fresh-base rebase preserves both admitted deltas, and rollback
    /// removes only its own scope with no native write. Page/record conflict policy (TXN-LOCAL) is not the pager's.
    /// </summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void T_PAGER_17_fresh_base_rebase_preserves_both_lockers_deltas(bool aCommits, bool bCommits, bool aFirst)
    {
        var file = new ControlledFile(PageSize);
        file.Set(17, F76Page());
        var cache = new PageCache(file, 1, PageSize, 12);
        PrivateOverlay a = cache.CreateOverlay(A);
        PrivateOverlay b = cache.CreateOverlay(B);
        Assert.True(a.Edit(17, new BytePatch(0x0FFB, Long(9))).Succeeded);
        Assert.True(a.Edit(17, new BitDelta(0x0FCA, 0, 0x01)).Succeeded);
        Assert.True(b.Edit(17, new BytePatch(0x0FF4, Long(101))).Succeeded);
        Assert.True(b.Edit(17, new BitDelta(0x0FCA, 0, 0x02)).Succeeded);

        // A's private candidate: only its own row changed (F-76 row 2).
        using (PagePin candidate = a.Pin(17).Pin!)
        {
            Assert.Equal(9, Row(candidate.Bytes, 0x0FFB));
            Assert.Equal(100, Row(candidate.Bytes, 0x0FF4));
            Assert.Equal(0xFE, candidate.Bytes[0x0FCA]);
        }

        (PrivateOverlay first, bool firstCommits, PrivateOverlay second, bool secondCommits) =
            aFirst ? (a, aCommits, b, bCommits) : (b, bCommits, a, aCommits);
        Finish(first, firstCommits);
        if (firstCommits)
        {
            // The second locker's private image is still built from P0; its view of the sibling row is unchanged.
            using PagePin stale = second.Pin(17).Pin!;
            Assert.Equal(aFirst ? 7 : 100, Row(stale.Bytes, aFirst ? 0x0FFB : 0x0FF4));
        }
        Finish(second, secondCommits);

        byte[] final = file.Page(17);
        Assert.Equal(aCommits ? 9 : 7, Row(final, 0x0FFB));
        Assert.Equal(bCommits ? 101 : 100, Row(final, 0x0FF4));
        Assert.Equal((byte)(0xFF & ~(aCommits ? 0x01 : 0) & ~(bCommits ? 0x02 : 0)), final[0x0FCA]);
        Assert.Equal((aCommits ? 1 : 0) + (bCommits ? 1 : 0), file.Writes);
        byte[] p0 = F76Page();
        for (int i = 0; i < PageSize; i++)
        {
            if (i is not (>= 0x0FF4 and < 0x0FF8) and not (>= 0x0FFB and < 0x0FFF) and not 0x0FCA)
            {
                Assert.Equal(p0[i], final[i]); // every other byte, known or not, is P0's
            }
        }
        using (PagePin current = cache.Pin(17).Pin!)
        {
            Assert.True(current.Bytes.SequenceEqual(final));
        }
        a.Dispose();
        b.Dispose();
        Conservation.Settled(cache);

        void Finish(PrivateOverlay overlay, bool commit)
        {
            if (commit)
            {
                Assert.True(cache.Publish(overlay, file).Succeeded);
            }
            else
            {
                overlay.Rollback();
            }
            Conservation.Quiescent(cache);
        }
    }

    [Fact]
    public void A_whole_page_edit_does_not_read_the_base()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 4);
        using PrivateOverlay a = cache.CreateOverlay(A);
        byte[] index = new byte[PageSize];
        index[0] = 0x04;
        Assert.True(a.Edit(17, new WholePage(index)).Succeeded);
        Assert.True(a.Edit(17, new BytePatch(1, [0x01])).Succeeded);
        Assert.Equal(0, file.Loads(17));
        Assert.True(cache.Publish(a, file).Succeeded);
        Assert.Equal(0, file.Loads(17)); // nobody selected the old image: nothing to preserve
        Assert.Equal(new byte[] { 0x04, 0x01, 0x00 }, file.Page(17)[..3]);
        Conservation.Settled(cache);
    }

    [Fact]
    public void Nested_scope_promotion_and_rollback_preserve_delta_boundaries_and_conservation()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 16);
        using PrivateOverlay a = cache.CreateOverlay(A);

        Assert.True(a.Edit(17, new BytePatch(100, [0x11])).Succeeded);

        // Depth 1 touches page 20, skips page 17 and page 19.
        Assert.Equal(1, a.BeginScope());
        Assert.True(a.Edit(20, new BytePatch(0, [0xA1])).Succeeded);

        // Depth 2 edits existing page 17, creates page 19, and edits depth-1 page 20.
        Assert.Equal(2, a.BeginScope());
        Assert.True(a.Edit(17, new BytePatch(101, [0x22])).Succeeded);
        Assert.True(a.Edit(17, new BytePatch(102, [0x23])).Succeeded);
        Assert.True(a.Edit(19, new BytePatch(10, [0x91])).Succeeded);
        Assert.True(a.Edit(20, new BytePatch(1, [0xA2])).Succeeded);

        // Empty nested scopes commit and roll back cleanly.
        Assert.Equal(3, a.BeginScope());
        a.CommitScope();
        Assert.Equal(3, a.BeginScope());
        a.RollbackScope();
        Conservation.Conserved(cache);

        // Commit depth 2 -> depth 1: promotes pages 17 and 19 into depth 1, drops depth 2's before for page 20.
        a.CommitScope();
        Assert.Equal(1, a.Depth);
        Conservation.Conserved(cache);

        // Further edits in depth 1 reuse the promoted ScopeBefore entries without duplicating them.
        Assert.True(a.Edit(17, new BytePatch(103, [0x34])).Succeeded);
        Assert.True(a.Edit(19, new BytePatch(11, [0x92])).Succeeded);
        Conservation.Conserved(cache);

        // Second depth-2 scope edits already-tracked pages 17 and 19, then commits into depth 1.
        Assert.Equal(2, a.BeginScope());
        Assert.True(a.Edit(17, new BytePatch(104, [0x45])).Succeeded);
        Assert.True(a.Edit(19, new BytePatch(12, [0x93])).Succeeded);
        a.CommitScope();
        Conservation.Conserved(cache);

        // Rolling back depth 1 must drop all depth-1 and promoted depth-2 deltas on page 17, and remove pages 19 and 20.
        a.RollbackScope();
        Assert.Equal(0, a.Depth);
        Conservation.Conserved(cache);
        Assert.Null(a.PrivateImage(19));
        Assert.Null(a.PrivateImage(20));

        // Page 20 created in depth 1, edited in depth 2, depth 2 rolled back, depth 1 committed to transaction scope.
        Assert.Equal(1, a.BeginScope());
        Assert.True(a.Edit(20, new BytePatch(0, [0xB1])).Succeeded);
        Assert.Equal(2, a.BeginScope());
        Assert.True(a.Edit(20, new BytePatch(1, [0xB2])).Succeeded);
        a.RollbackScope();
        Conservation.Conserved(cache);
        a.CommitScope();
        Conservation.Conserved(cache);

        Assert.True(a.Edit(17, new BytePatch(105, [0x56])).Succeeded);
        Assert.True(cache.Publish(a, file).Succeeded);

        byte m17 = ControlledFile.Marker(17);
        Assert.Equal(new byte[] { 0x11, m17, m17, m17, m17, 0x56 }, file.Page(17)[100..106]);
        Assert.Equal(ControlledFile.Marker(19), file.Page(19)[10]);
        Assert.Equal(new byte[] { 0xB1, ControlledFile.Marker(20) }, file.Page(20)[..2]);
        Conservation.Settled(cache);
    }

    [Fact]
    public void Failed_edit_inside_nested_scope_and_overlay_rollback_conserve_owners()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 2);
        using PrivateOverlay a = cache.CreateOverlay(A);

        Assert.True(a.Edit(17, new BytePatch(0, [0xAA])).Succeeded);

        // Path A: NoFrame inside depth 1 (twice on the same page), then RollbackScope.
        a.BeginScope();
        using (PagePin blocker = cache.Pin(18).Pin!)
        {
            EditResult fail1 = a.Edit(17, new BytePatch(1, [0xBB]));
            Assert.False(fail1.Succeeded);
            Assert.Equal(PinFailureKind.NoFrame, fail1.Failure);
            Conservation.Conserved(cache);

            EditResult fail2 = a.Edit(17, new BytePatch(2, [0xCC]));
            Assert.False(fail2.Succeeded);
            Assert.Equal(PinFailureKind.NoFrame, fail2.Failure);
            Conservation.Conserved(cache);
        }
        a.RollbackScope();
        Conservation.Conserved(cache);

        // Path B: NoFrame inside depth 1, then CommitScope into transaction scope.
        a.BeginScope();
        using (PagePin blocker = cache.Pin(18).Pin!)
        {
            Assert.Equal(PinFailureKind.NoFrame, a.Edit(17, new BytePatch(1, [0xBB])).Failure);
            Conservation.Conserved(cache);
        }
        a.CommitScope();
        Conservation.Conserved(cache);

        // Path C: NoFrame inside depth 2, promoted to depth 1, then full overlay.Rollback() with open scope.
        a.BeginScope();
        a.BeginScope();
        using (PagePin blocker = cache.Pin(18).Pin!)
        {
            Assert.Equal(PinFailureKind.NoFrame, a.Edit(17, new BytePatch(1, [0xBB])).Failure);
            Conservation.Conserved(cache);
        }
        a.CommitScope();
        Assert.Equal(1, a.Depth);
        Conservation.Conserved(cache);

        a.Rollback();
        Assert.Equal(0, a.Depth);
        Conservation.Settled(cache);
    }

    /// <summary>
    /// F-76's constructed 4096-byte data page: owner 0x20, two slots naming 0x0FF9 and 0x0FF2, free space 4064, each row
    /// one non-null Long (7 and 100); a global declaration byte at 0x0FCA starts at FF.
    /// </summary>
    internal static byte[] F76Page()
    {
        byte[] page = new byte[PageSize];
        page[0] = 0x01;
        page[1] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(2), 4064);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4), 0x20);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(12), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(14), 0x0FF9);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(16), 0x0FF2);
        byte[] row0 = [0x01, 0x00, 0x07, 0x00, 0x00, 0x00, 0x01];
        byte[] row1 = [0x01, 0x00, 0x64, 0x00, 0x00, 0x00, 0x01];
        row0.CopyTo(page, 0x0FF9);
        row1.CopyTo(page, 0x0FF2);
        page[0x0FCA] = 0xFF;
        return page;
    }

    private static byte[] Long(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static int Row(ReadOnlySpan<byte> page, int payload) => BinaryPrimitives.ReadInt32LittleEndian(page[payload..]);

    private sealed class MutateThenThrowDelta : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            decodedPage[0] = 0xAA;
            throw new InvalidOperationException("Simulated delta failure after partial write.");
        }
    }

    [Fact]
    public void Throwing_delta_on_in_place_and_copy_paths_releases_lease_and_reserved_frame_without_tearing_bytes()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 4);

        using (PrivateOverlay o = cache.CreateOverlay(A))
        {
            // Copy path: fresh page 7 with throwing delta must return the reserved frame cleanly.
            Assert.Throws<ArgumentException>(() => o.Edit(7, new WholePage(new byte[10])));
            Assert.Equal(0, cache.Counters.ReservedFrames);
            Assert.Null(o.PrivateImage(7));
            Conservation.Conserved(cache);

            // In-place path: establish a MutablePrivate revision, then throw after mutating scratch.
            Assert.True(o.Edit(7, new BytePatch(0, [1])).Succeeded);
            Assert.Throws<InvalidOperationException>(() => o.Edit(7, new MutateThenThrowDelta()));

            // Frame bytes must remain untouched ([1], not 0xAA) and Delta list must stay consistent.
            using (PagePin pin = o.Pin(7).Pin!)
            {
                Assert.Equal(1, pin.Bytes[0]);
            }

            o.Rollback();
            Conservation.Quiescent(cache);
        }

        // Cache must be able to reclaim all 4 frames without NoFrame.
        for (ulong p = 100; p < 104; p++)
        {
            using PagePin? pin = cache.Pin(p).Pin;
            Assert.NotNull(pin);
        }
    }

    private sealed class CountOnlyPatchDelta(int offset, byte value) : IPageDelta
    {
        public bool PreservesTableDefMapLocators => true;
        public DeltaFootprint Footprint => DeltaFootprint.None;
        public void Apply(Span<byte> decodedPage) => decodedPage[offset] = value;
    }

    private sealed class ThrowingPreservesDelta : IPageDelta
    {
        public bool PreservesTableDefMapLocators => throw new InvalidOperationException("Simulated getter failure.");
        public void Apply(Span<byte> decodedPage) => decodedPage[0] = 0xEE;
    }

    [Fact]
    public void CountOnly_and_structural_deltas_track_HasStructuralPageChange_across_scopes_and_commit()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);

        using PrivateOverlay o = cache.CreateOverlay(A);

        // Throwing PreservesTableDefMapLocators getter must fail before touching overlay or frames.
        Assert.Throws<InvalidOperationException>(() => o.Edit(5, new ThrowingPreservesDelta()));
        Assert.False(o.ContainsChangedPage(5));
        Assert.False(o.HasStructuralPageChange(5));
        Conservation.Conserved(cache);

        // Count-only delta on base scope (create + in-place): page is changed, but NOT structurally changed.
        Assert.True(o.Edit(5, new CountOnlyPatchDelta(16, 1)).Succeeded);
        Assert.True(o.Edit(5, new CountOnlyPatchDelta(16, 2)).Succeeded);
        Assert.True(o.ContainsChangedPage(5));
        Assert.False(o.HasStructuralPageChange(5));
        Conservation.Conserved(cache);

        // Nested scope 1 adds a structural delta; rolling back scope 1 restores HasStructuralPageChange to false.
        o.BeginScope();
        Assert.True(o.Edit(5, new BytePatch(32, [0x77])).Succeeded);
        Assert.True(o.HasStructuralPageChange(5));
        Conservation.Conserved(cache);

        o.BeginScope();
        Assert.True(o.Edit(5, new CountOnlyPatchDelta(16, 3)).Succeeded);
        Assert.True(o.HasStructuralPageChange(5));
        Conservation.Conserved(cache);

        // Promote scope 2 into scope 1, then roll back scope 1.
        o.CommitScope();
        Assert.True(o.HasStructuralPageChange(5));
        Conservation.Conserved(cache);

        o.RollbackScope();
        Assert.True(o.ContainsChangedPage(5));
        Assert.False(o.HasStructuralPageChange(5));
        Conservation.Conserved(cache);

        // Nested scope with structural edit committed into base scope keeps HasStructuralPageChange == true.
        o.BeginScope();
        Assert.True(o.Edit(5, new BytePatch(32, [0x88])).Succeeded);
        o.CommitScope();
        Assert.True(o.HasStructuralPageChange(5));
        Conservation.Conserved(cache);

        // DiscardPage removes both changed and structural status.
        Assert.True(o.DiscardPage(5));
        Assert.False(o.ContainsChangedPage(5));
        Assert.False(o.HasStructuralPageChange(5));
        Conservation.Quiescent(cache);
    }

    private sealed class WholeFootprintWriteDelta(int offset, byte value) : IPageDelta
    {
        public bool IsDeterministicWholePageCompactable => true;
        public void Apply(Span<byte> decodedPage) => decodedPage[offset] = value;
    }

    private sealed class NoOpCompactableWholeDelta : IPageDelta
    {
        public bool IsDeterministicWholePageCompactable => true;
        public void Apply(Span<byte> decodedPage) { }
    }

    private sealed class XorCodec(byte key) : IPageCodec
    {
        public bool Transforms(ulong pageNumber) => pageNumber != 0;
        public void Decode(ulong pageNumber, ReadOnlySpan<byte> stored, Span<byte> decoded)
        {
            for (int i = 0; i < stored.Length; i++) decoded[i] = (byte)(stored[i] ^ key);
        }
        public void Encode(ulong pageNumber, ReadOnlySpan<byte> decoded, Span<byte> stored)
        {
            for (int i = 0; i < decoded.Length; i++) stored[i] = (byte)(decoded[i] ^ key);
        }
    }

    [Fact]
    public void Wave14_derived_whole_page_footprints_preserve_rebase_conflicts_skipDeltas_and_scope_rollbacks()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 16);

        // 1. Multiple consecutive WholePage-footprint deltas share one concrete anchor, survive nested WholePage
        //    replace + scope promotion + RollbackScope, and detect exact RebaseConflict indices on both Prepare and TryRebaseOverlayPageInto.
        byte[] initialPage9;
        using (PagePin p9 = cache.Pin(9).Pin!)
        {
            initialPage9 = p9.Bytes.ToArray();
        }
        using (PrivateOverlay a = cache.CreateOverlay(A))
        using (PrivateOverlay b = cache.CreateOverlay(B))
        {
            var d0 = new BytePatch(10, [0x11]);
            var d1 = new WholeFootprintWriteDelta(20, 0x22);
            var dNoop = new NoOpCompactableWholeDelta();
            var d2 = new WholeFootprintWriteDelta(30, 0x33);
            var d3 = new WholeFootprintWriteDelta(40, 0x44);

            Assert.True(a.Edit(9, d0).Succeeded);
            Assert.True(a.Edit(9, d1).Succeeded); // concrete whole-page anchor
            Assert.True(a.Edit(9, dNoop).Succeeded); // derived whole-page no-op
            Assert.True(a.Edit(9, d2).Succeeded); // derived whole-page sentinel
            Assert.True(a.Edit(9, d3).Succeeded); // derived whole-page sentinel
            Conservation.Conserved(cache);

            // Nested scope 1 -> scope 2 (promoted into scope 1) -> rolled back cleanly.
            a.BeginScope();
            byte[] replaced = new byte[PageSize];
            replaced[0] = 0x99;
            Assert.True(a.Edit(9, new WholePage(replaced)).Succeeded);
            Assert.True(a.Edit(9, new WholeFootprintWriteDelta(50, 0x55)).Succeeded);
            a.BeginScope();
            Assert.True(a.Edit(9, new WholeFootprintWriteDelta(60, 0x66)).Succeeded);
            Conservation.Conserved(cache);
            a.CommitScope();
            Conservation.Conserved(cache);
            a.RollbackScope();
            Conservation.Conserved(cache);

            // Locker B commits an unrelated byte 100 change on page 9 -> A must conflict on d1 (index 1, WholePage)
            // because d0 only depended on byte 10.
            Assert.True(b.Edit(9, new BytePatch(100, [0xAB])).Succeeded);
            using (PublicationAttempt pubB = cache.BeginPublication(b).Attempt!)
            {
                Assert.True(pubB.Run(file).Succeeded);
            }

            // Skipping a no-op derived delta (dNoop) with incremental scratch reconstruction succeeds across d2 and d3!
            byte[] freshSkipNoop = initialPage9.ToArray();
            Assert.True(cache.TryRebaseOverlayPageInto(a, 9, freshSkipNoop, out RebaseConflict? noopConflict, out string? noopFail, skipDeltas: new HashSet<IPageDelta> { dNoop }), noopFail);
            Assert.Null(noopConflict);
            Assert.Equal(0x11, freshSkipNoop[10]);
            Assert.Equal(0x22, freshSkipNoop[20]);
            Assert.Equal(0x33, freshSkipNoop[30]);
            Assert.Equal(0x44, freshSkipNoop[40]);

            // TryRebaseOverlayPageInto with skipDeltas skipping d1 (the anchor itself!) on an unmodified base:
            // dNoop (index 2) expects byte 20 == 0x22 (from d1), while freshBase still has initialPage9[20], so index 2 conflicts!
            byte[] freshUnmodified = initialPage9.ToArray();
            Assert.False(cache.TryRebaseOverlayPageInto(a, 9, freshUnmodified, out RebaseConflict? skipConflict, out _, skipDeltas: new HashSet<IPageDelta> { d1 }));
            Assert.NotNull(skipConflict);
            Assert.Equal(2, skipConflict!.Value.DeltaIndex);

            // TryRebaseOverlayPageInto with skipDeltas skipping d2 (intermediate derived delta):
            // d3 (index 4) expects byte 30 == 0x33 (from d2), so index 4 must conflict!
            byte[] freshUnmodified2 = initialPage9.ToArray();
            Assert.False(cache.TryRebaseOverlayPageInto(a, 9, freshUnmodified2, out RebaseConflict? skipMidConflict, out _, skipDeltas: new HashSet<IPageDelta> { d2 }));
            Assert.NotNull(skipMidConflict);
            Assert.Equal(4, skipMidConflict!.Value.DeltaIndex);

            // Prepare rebase against B's committed byte 100 must fail at exact delta index 1 (d1).
            using PublicationAttempt pubA = cache.BeginPublication(a).Attempt!;
            PublicationOutcome outcomeA = pubA.Run(file);
            Assert.False(outcomeA.Succeeded);
            Assert.NotNull(outcomeA.Conflict);
            Assert.Equal(1, outcomeA.Conflict!.Value.DeltaIndex);
            Assert.Equal(DeltaFootprint.WholePage, outcomeA.Conflict.Value.Footprint);
        }

        // 2. Non-compactable BytePatch resets the anchor so caller mutation of BytePatch.Bytes still triggers conflict on later delta.
        using (PrivateOverlay c = cache.CreateOverlay(A))
        using (PrivateOverlay d = cache.CreateOverlay(B))
        {
            byte[] mutablePatchBytes = [0x71];
            Assert.True(c.Edit(11, new WholeFootprintWriteDelta(20, 0x22)).Succeeded);
            Assert.True(c.Edit(11, new BytePatch(25, mutablePatchBytes)).Succeeded);
            Assert.True(c.Edit(11, new WholeFootprintWriteDelta(30, 0x33)).Succeeded); // must capture concrete anchor after BytePatch!
            Conservation.Conserved(cache);

            mutablePatchBytes[0] = 0x72; // mutate BytePatch payload after acceptance
            Assert.True(d.Edit(11, new BitDelta(200, 0, 0)).Succeeded); // advance committed image without changing bytes
            using (PublicationAttempt pubD = cache.BeginPublication(d).Attempt!)
            {
                Assert.True(pubD.Run(file).Succeeded);
            }
            using PublicationAttempt pubC = cache.BeginPublication(c).Attempt!;
            PublicationOutcome outcomeC = pubC.Run(file);
            Assert.False(outcomeC.Succeeded);
            Assert.Equal(2, outcomeC.Conflict!.Value.DeltaIndex);
        }

        // 3. Transformed (encrypted) codec round-trip with derived whole-page footprints.
        var encFile = new ControlledFile(PageSize);
        var encCache = new PageCache(encFile, 1, PageSize, 8, codec: new XorCodec(0x5A));
        using (PrivateOverlay e = encCache.CreateOverlay(A))
        {
            Assert.True(e.Edit(3, new WholeFootprintWriteDelta(12, 0xA1)).Succeeded);
            Assert.True(e.Edit(3, new WholeFootprintWriteDelta(13, 0xB2)).Succeeded);
            Assert.True(e.Edit(3, new WholeFootprintWriteDelta(14, 0xC3)).Succeeded);
            Conservation.Conserved(encCache);
            using PublicationAttempt pubE = encCache.BeginPublication(e).Attempt!;
            Assert.True(pubE.Run(encFile).Succeeded);
        }
        using (PagePin encPin = encCache.Pin(3).Pin!)
        {
            Assert.Equal((byte)(0xA1 ^ 0x5A), encPin.Bytes[12]);
            Assert.Equal((byte)(0xB2 ^ 0x5A), encPin.Bytes[13]);
            Assert.Equal((byte)(0xC3 ^ 0x5A), encPin.Bytes[14]);
        }
        Conservation.Settled(encCache);
        Conservation.Settled(cache);
    }

    [Fact]
    public void BeginAdmissionTracking_distinguishes_preexisting_reloads_from_newly_admitted_and_published_pages()
    {
        // Wave 17B (M1/m2): pre-existing resident pages that get evicted and reloaded during a scope are excluded,
        // while previously unresident pages loaded from disk or published through FinalSlot are collected.
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, frameCount: 3);

        // Pre-warm pages 1 and 2 before tracking begins.
        using (PagePin p1 = cache.Pin(1).Pin!) { Assert.NotNull(p1); }
        using (PagePin p2 = cache.Pin(2).Pin!) { Assert.NotNull(p2); }

        PageCache.ResidentAdmissionScope scope = cache.BeginAdmissionTracking();

        // Force cache pressure (3 frames total): loading pages 3, 4, 5 evicts pre-existing pages 1 and 2.
        using (PagePin p3 = cache.Pin(3).Pin!) { Assert.NotNull(p3); }
        using (PagePin p4 = cache.Pin(4).Pin!) { Assert.NotNull(p4); }
        using (PagePin p5 = cache.Pin(5).Pin!) { Assert.NotNull(p5); }

        // Reload pre-existing page 1 (was resident before scope -> must NOT be collected) and publish unresident page 6 via FinalSlot.
        using (PagePin p1Again = cache.Pin(1).Pin!) { Assert.NotNull(p1Again); }
        using (PrivateOverlay ov = cache.CreateOverlay(A))
        {
            Assert.True(ov.Edit(6, new BitDelta(10, 0x01, 0)).Succeeded);
            using PublicationAttempt pub = cache.BeginPublication(ov).Attempt!;
            Assert.True(pub.Run(file).Succeeded);
        }

        List<ulong>? collected = cache.EndAdmissionTrackingAndCollect(scope, collect: true, excludedPages: [5UL]);
        Assert.NotNull(collected);
        Assert.DoesNotContain(1UL, collected); // pre-existing page reloaded after eviction -> retained
        Assert.DoesNotContain(5UL, collected); // excluded page
        Assert.Contains(6UL, collected);       // previously unresident page published via FinalSlot -> collected

        // Zero-admission steady-state scope returns null.
        PageCache.ResidentAdmissionScope idleScope = cache.BeginAdmissionTracking();
        using (PagePin p6Hit = cache.Pin(6).Pin!) { Assert.NotNull(p6Hit); }
        Assert.Null(cache.EndAdmissionTrackingAndCollect(idleScope, collect: true));

        Conservation.Settled(cache);
    }

    [Fact]
    public void Wave18_superseded_private_frames_are_recycled_without_growing_demand_allocated_blocks()
    {
        // Wave 18: committing inner operation scopes releases superseded private revisions, whose frames must be
        // recycled before AllocateNextBlock() allocates additional 256 KiB blocks, while preserving nested rollback,
        // active-pin safety, repin unlisting, and full cache conservation.
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, frameCount: 4096, framesPerBlock: 64);

        using (PrivateOverlay ov = cache.CreateOverlay(A))
        {
            // Simulate 500 transactional operations each touching 4 pages inside an operation scope (2,000 private revisions).
            for (int op = 0; op < 500; op++)
            {
                byte[]? beforeRollback1 = null;
                if (op % 25 == 24)
                {
                    using PagePin snap = ov.Pin(1).Pin!;
                    beforeRollback1 = snap.Bytes.ToArray();
                }
                ov.BeginScope();
                for (ulong pg = 1; pg <= 4; pg++)
                {
                    Assert.True(ov.Edit(pg, new BytePatch((int)(10 + (op % 200)), [(byte)(op & 0xFF)])).Succeeded);
                }
                if (op % 25 == 24)
                {
                    ov.RollbackScope();
                    using PagePin afterRb = ov.Pin(1).Pin!;
                    Assert.Equal(beforeRollback1, afterRb.Bytes.ToArray());
                }
                else
                {
                    ov.CommitScope();
                }
            }

            // Must stay within a single 64-frame block instead of growing to 2,000+ frames!
            Assert.Equal(64, cache.AllocatedFrameCount);
            Assert.True(cache.Counters.PrivateFrameReuses >= 1500, $"Expected >= 1500 private frame reuses, got {cache.Counters.PrivateFrameReuses}");
            Conservation.Conserved(cache);

            // Verify pinned dead private frame is NOT recycled while pinned, retains exact bytes, and becomes reusable once unpinned.
            ov.BeginScope();
            ImageId heldImage;
            FrameHandle heldFrame;
            byte[] heldSnapshot;
            using (PagePin held = ov.Pin(1).Pin!)
            {
                heldImage = held.Image;
                heldFrame = held.Frame;
                heldSnapshot = held.Bytes.ToArray();

                Assert.True(ov.Edit(1, new BytePatch(50, [0xAB])).Succeeded);
                ov.CommitScope();
                Conservation.Conserved(cache);

                // Competing edits must not touch held's frame while pinned.
                for (int k = 0; k < 80; k++)
                {
                    ov.BeginScope();
                    Assert.True(ov.Edit(2, new BytePatch(60, [(byte)k])).Succeeded);
                    ov.CommitScope();
                }
                Assert.Equal(heldSnapshot, held.Bytes.ToArray());
                Assert.True(cache.IsResident(heldImage));
                Conservation.Conserved(cache);
            }
            // Now held is disposed -> listed on _reclaimablePrivateHead; verify repin via both Pin and PinLease unlists cleanly.
            Conservation.Conserved(cache);
            using (PagePin repin = cache.Pin(heldImage).Pin!)
            {
                Assert.Equal(heldFrame, repin.Frame);
                Assert.Equal(heldSnapshot, repin.Bytes.ToArray());
                Conservation.Conserved(cache);
            }
            using (PinLeaseResult releasePin = cache.PinLease(heldImage))
            {
                Assert.True(releasePin.Succeeded);
                Assert.Equal(heldFrame, releasePin.Frame);
                Assert.Equal(heldSnapshot, releasePin.Bytes.ToArray());
                Conservation.Conserved(cache);
            }
            // Subsequent edit consumes the freed private frame, retiring heldImage.
            ov.BeginScope();
            Assert.True(ov.Edit(3, new BytePatch(70, [0xCD])).Succeeded);
            ov.CommitScope();
            Assert.False(cache.IsResident(heldImage));
            Conservation.Conserved(cache);

            using PublicationAttempt pub = cache.BeginPublication(ov).Attempt!;
            Assert.True(pub.Run(file).Succeeded);
        }

        using (PagePin published1 = cache.Pin(1).Pin!)
        {
            Assert.Equal((byte)0xAB, published1.Bytes[50]);
        }
        using (PagePin published3 = cache.Pin(3).Pin!)
        {
            Assert.Equal((byte)0xCD, published3.Bytes[70]);
        }
        Conservation.Settled(cache);
    }

    [Fact]
    public void Wave18_repeated_publications_recycle_superseded_committed_frames_without_growing_blocks()
    {
        // Wave 18 Major 1: repeated independent publications on the same page without views or RetainBeforeImages must
        // enlist the superseded committed frame onto the recycling list so AllocatedFrameCount stays at 1 block (3 frames).
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, frameCount: 6, framesPerBlock: 3);

        for (int round = 1; round <= 20; round++)
        {
            using PrivateOverlay ov = cache.CreateOverlay(A);
            Assert.True(ov.Edit(1, new BytePatch(16, [(byte)round])).Succeeded);
            using PublicationAttempt pub = cache.BeginPublication(ov).Attempt!;
            Assert.True(pub.Run(file).Succeeded);
            Conservation.Settled(cache);
        }

        Assert.Equal(3, cache.AllocatedFrameCount);
        using (PagePin latest = cache.Pin(1).Pin!)
        {
            Assert.Equal((byte)20, latest.Bytes[16]);
        }
        Conservation.Settled(cache);
    }

    [Fact]
    public void Wave18_fresh_current_pin_retries_when_prior_image_is_published_and_recycled()
    {
        // Wave 18 Major 2: a fresh Pin(ulong) / PinLease(ulong) / viewless overlay edit whose selected committed image
        // is superseded and recycled still succeeds by retrying against the new current binding.
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, frameCount: 6, framesPerBlock: 3);

        ImageId initial;
        using (PagePin p0 = cache.Pin(1).Pin!)
        {
            initial = p0.Image;
        }
        // Publish replacement B and pin pages 2..3 so all 3 frames in the block are consumed, forcing initial frame A to be recycled.
        for (int round = 1; round <= 4; round++)
        {
            using PrivateOverlay ov = cache.CreateOverlay(A);
            Assert.True(ov.Edit(1, new BytePatch(24, [(byte)(0x40 + round)])).Succeeded);
            using PublicationAttempt pub = cache.BeginPublication(ov).Attempt!;
            Assert.True(pub.Run(file).Succeeded);
        }
        using (PagePin p2 = cache.Pin(2).Pin!) { Assert.NotNull(p2); }
        using (PagePin p3 = cache.Pin(3).Pin!) { Assert.NotNull(p3); }
        Assert.False(cache.IsResident(initial));
        // Explicit Pin(oldImageId) still honestly returns NoSource.
        Assert.Equal(PinFailureKind.NoSource, cache.Pin(initial).Failure);
        // Fresh Pin(ulong) and PinLease(ulong) always return the current binding.
        PinResult fresh = cache.Pin(1UL);
        Assert.True(fresh.Succeeded);
        using (PagePin freshPin = fresh.Pin!)
        {
            Assert.Equal((byte)0x44, freshPin.Bytes[24]);
        }
        using (PinLeaseResult freshLease = cache.PinLease(1UL))
        {
            Assert.True(freshLease.Succeeded);
            Assert.Equal((byte)0x44, freshLease.Bytes[24]);
        }
        Conservation.Settled(cache);
    }

    [Fact]
    public void Wave20_SnapshotPageImages_caches_by_generation_and_invalidates_on_edit_and_rollback()
    {
        var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, frameCount: 16);
        using PrivateOverlay ov = cache.CreateOverlay(A);

        // Empty overlay returns non-default empty snapshot.
        (ulong gen0, var snap0) = ov.SnapshotPageImages();
        Assert.False(snap0.IsDefault);
        Assert.Empty(snap0);

        // Edit page 1 -> generation advances, new snapshot returned and cached on repeat calls.
        Assert.True(ov.Edit(1, new BytePatch(8, [0x11])).Succeeded);
        (ulong gen1, var snap1a) = ov.SnapshotPageImages();
        (ulong gen1b, var snap1b) = ov.SnapshotPageImages();
        Assert.True(gen1 > gen0);
        Assert.Equal(gen1, gen1b);
        Assert.Equal(snap1a, snap1b);
        Assert.Single(snap1a);
        Assert.Equal(1UL, snap1a[0].Page);

        // Nested scope edit + rollback advances generation and drops previous snapshot cleanly.
        ov.BeginScope();
        Assert.True(ov.Edit(2, new BytePatch(16, [0x22])).Succeeded);
        (ulong gen2, var snap2) = ov.SnapshotPageImages();
        Assert.True(gen2 > gen1);
        Assert.Equal(2, snap2.Length);
        ov.RollbackScope();
        (ulong gen3, var snap3) = ov.SnapshotPageImages();
        Assert.True(gen3 > gen2);
        Assert.Single(snap3);
        Assert.Equal(1UL, snap3[0].Page);
        Conservation.Conserved(cache);
    }
}
