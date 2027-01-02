using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Catalog;
using CalcDb.Isam;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Regression tests for the field bug on tightly prefix-compressed index leaves (<c>W-05/growth-structural-closure</c>,
/// <c>gqv4</c>, <c>A-04</c>):
/// <list type="bullet">
///   <item>Two-tier prefix policy in <see cref="SameWidthWriter.TryPickLeafSplit"/> (key-only cap first, full
///   <c>CommonPrefixLength</c> up to <c>min(len) - 1</c> fallback, single-entry leaf prefix 0).</item>
///   <item>General <c>2..K</c>-leaf partitioning (<see cref="SameWidthWriter.TryPartitionLeafEntries"/>,
///   <see cref="SameWidthWriter.SplitRootMulti"/>, <see cref="SameWidthWriter.SplitLeafMulti"/>) including parent
///   interior split cascades mid-way through inserting <c>K - 1</c> separators.</item>
///   <item>Exact reproduction of an <c>1,802</c>-entry <c>11</c>-byte-prefix <c>Date/Time</c> leaf (<c>3,615 / 3,616 B</c>)
///   with uncovered inserts at start, middle, and end across root and non-root leaves, in both Standard ACCDB and
///   Large-File Mode (<c>CalcDbLargeFile=1</c>, including leaf <c>353,649</c> and multi-GiB pages <c>&gt; 32 GiB</c>).</item>
/// </list>
/// </summary>
public sealed class Wave226Gqv4LeafSplitTests
{
    private const int PageSize = 4096;
    private const int PerBitmap = 32_736; // (4096 - 4) * 8
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly TextSortOrder GeneralLegacySort = new(TextSortOrder.GeneralIdentifier, 0, 0);
    private static readonly LockerId LockerA = new(2261);

    private static readonly double BaseDateOa = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();
    private static readonly double EarlierDateOa = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();
    private static readonly double LaterDateOa = new DateTime(2027, 12, 31, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();

    // -------------------------------------------------------------------------
    // 1. Two-tier prefix policy unit tests
    // -------------------------------------------------------------------------

    [Fact]
    public void TryPickLeafSplit_prefers_key_only_prefix_when_2way_fits_and_falls_back_to_full_prefix_for_1802_date_leaf()
    {
        int area = D.IndexPage.EntryAreaBytes; // 3,616
        int rowIdBytes = D.IndexPage.LeafTrailerBytes; // 4
        byte[] baseDateKey = EncodeDateKey(BaseDateOa); // 9 bytes

        // Tier 1 (key-only cap = 9): 400 duplicate-key entries sharing 11 bytes (9B key + 2B page high bytes 0x05, 0x65).
        // Under 9B key-only cap, 200 entries = 13 + 199*4 = 809 B <= 3,616 B, so Tier 1 MUST keep prefix == 9 (not 11).
        List<byte[]> smallGroup = BuildDenseDateEntries(baseDateKey, basePage: 0x056500u, count: 400);
        Assert.True(SameWidthWriter.TryPickLeafSplit(smallGroup, area, rowIdBytes, out int smallSplitAt, out int smallLp, out int smallUp));
        Assert.InRange(smallSplitAt, 1, smallGroup.Count - 1);
        Assert.Equal(9, smallLp);
        Assert.Equal(9, smallUp);

        // Tier 2 (full CommonPrefixLength up to len - 1): 1,802 entries with 11-byte prefix (3,615 / 3,616 B) + 1 uncovered entry.
        // Tier 1 (9B cap) CANNOT fit 1,803 entries in 2 leaves because max(s, 1803 - s) >= 902 and 13 + 901*4 = 3,617 > 3,616!
        List<byte[]> dense1802 = BuildDenseDateEntries(baseDateKey, basePage: 0x056500u, count: 1802);
        Assert.Equal(3615, PayloadBytes(dense1802, 11));

        // 2a: Uncovered earlier Date key at index 0.
        byte[] earlierEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(EarlierDateOa), new RowId(0x000040u, 0));
        List<byte[]> withStart = [earlierEntry, .. dense1802];
        Assert.True(SameWidthWriter.TryPickLeafSplit(withStart, area, rowIdBytes, out int startSplit, out int startLp, out int startUp));
        AssertValidTwoWaySplit(withStart, startSplit, startLp, startUp, area);
        Assert.Equal(11, startUp);

        // 2b: Uncovered same-Date key with lower RowId high byte (0x000040 < 0x056500) at index 0.
        byte[] sameDateOtherPage = IndexEntryInsert.EncodeEntry(baseDateKey, new RowId(0x000040u, 0));
        List<byte[]> withSameDateLow = [sameDateOtherPage, .. dense1802];
        Assert.True(SameWidthWriter.TryPickLeafSplit(withSameDateLow, area, rowIdBytes, out int sameSplit, out int sameLp, out int sameUp));
        AssertValidTwoWaySplit(withSameDateLow, sameSplit, sameLp, sameUp, area);
        Assert.True(sameUp >= 11 || sameLp >= 11);

        // 2c: Uncovered later Date key at index 1802.
        byte[] laterEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(LaterDateOa), new RowId(0x056600u, 0));
        List<byte[]> withEnd = [.. dense1802, laterEntry];
        Assert.True(SameWidthWriter.TryPickLeafSplit(withEnd, area, rowIdBytes, out int endSplit, out int endLp, out int endUp));
        AssertValidTwoWaySplit(withEnd, endSplit, endLp, endUp, area);
        Assert.Equal(11, endLp);

        // 2d: Single-entry partition always stores prefix 0 (2 entries total -> s = 1 -> lp = 0, up = 0).
        List<byte[]> twoEntries = [dense1802[0], dense1802[1]];
        Assert.True(SameWidthWriter.TryPickLeafSplit(twoEntries, area, rowIdBytes, out int twoSplit, out int twoLp, out int twoUp));
        Assert.Equal(1, twoSplit);
        Assert.Equal(0, twoLp);
        Assert.Equal(0, twoUp);
    }

    // -------------------------------------------------------------------------
    // 2. General 2..K-leaf partitioning unit tests (K = 3 and K = 4)
    // -------------------------------------------------------------------------

    [Fact]
    public void TryPartitionLeafEntries_finds_minimum_K3_and_K4_partitions_when_no_2way_split_fits()
    {
        int area = D.IndexPage.EntryAreaBytes; // 3,616
        int rowIdBytes = D.IndexPage.LeafTrailerBytes; // 4

        // Case A: [900 entries with 11B prefix P1] + [1 middle entry M] + [900 entries with 11B prefix P3],
        // where P1, M, P3 have distinct leading key bytes (0 common prefix across groups).
        // Neither [P1 + M] nor [M + P3] can fit on 1 page (901 * 13 = 11,713 > 3,616), so NO 2-way split fits!
        byte[] keyA = EncodeDateKey(EarlierDateOa);
        byte[] keyB = EncodeDateKey(BaseDateOa);
        byte[] keyC = EncodeDateKey(LaterDateOa);
        List<byte[]> groupA = BuildDenseDateEntries(keyA, basePage: 0x056500u, count: 900);
        byte[] midEntry = IndexEntryInsert.EncodeEntry(keyB, new RowId(0x056500u, 0));
        List<byte[]> groupC = BuildDenseDateEntries(keyC, basePage: 0x056500u, count: 900);
        List<byte[]> k3Entries = [.. groupA, midEntry, .. groupC];

        Assert.False(SameWidthWriter.TryPickLeafSplit(k3Entries, area, rowIdBytes, out _, out _, out _));
        Assert.True(SameWidthWriter.TryPartitionLeafEntries(k3Entries, area, rowIdBytes, out List<SameWidthWriter.LeafPartition> k3Parts));
        Assert.Equal(3, k3Parts.Count);
        AssertValidPartitions(k3Entries, k3Parts, area);

        // Case B: Variable-length strict-prefix leaf + uncovered end entry:
        // entries[0] (len 10) is a strict prefix of entries[1..1801] (len 12), followed by uncovered newEntry (len 10).
        // Under len - 1 cap, entries[0..1801] has cap 9 (10 + 1801*3 = 5,413 > 3,616), so NO 2-way split fits -> K = 3!
        List<byte[]> strictPrefixWithUncoveredEnd = BuildStrictPrefixK3Entries();
        Assert.False(SameWidthWriter.TryPickLeafSplit(strictPrefixWithUncoveredEnd, area, rowIdBytes, out _, out _, out _));
        Assert.True(SameWidthWriter.TryPartitionLeafEntries(strictPrefixWithUncoveredEnd, area, rowIdBytes, out List<SameWidthWriter.LeafPartition> strictParts));
        Assert.Equal(3, strictParts.Count);
        AssertValidPartitions(strictPrefixWithUncoveredEnd, strictParts, area);

        // Case C: 4 dense groups needing K = 4 leaves.
        byte[] keyD = EncodeDateKey(new DateTime(2029, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).ToOADate());
        List<byte[]> groupD = BuildDenseDateEntries(keyD, basePage: 0x056500u, count: 900);
        List<byte[]> k4Entries = [.. groupA, .. BuildDenseDateEntries(keyB, basePage: 0x056500u, count: 900), .. groupC, .. groupD];
        Assert.False(SameWidthWriter.TryPickLeafSplit(k4Entries, area, rowIdBytes, out _, out _, out _));
        Assert.True(SameWidthWriter.TryPartitionLeafEntries(k4Entries, area, rowIdBytes, out List<SameWidthWriter.LeafPartition> k4Parts));
        Assert.Equal(4, k4Parts.Count);
        AssertValidPartitions(k4Entries, k4Parts, area);
    }

    // -------------------------------------------------------------------------
    // 3. Standard ACCDB: Root leaf (1,802 entries, 11B prefix, 3,615/3,616 B)
    //    uncovered inserts at start, middle, and end + follow-up Seek & inserts
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("start_diff_date")]
    [InlineData("start_same_date_other_page")]
    [InlineData("middle_covered")]
    [InlineData("end_diff_date")]
    public void StandardAccdb_RootLeaf_1802_entries_11byte_prefix_Date_splits_cleanly_at_start_middle_and_end(string position)
    {
        DateIndexHarness h = CreateStandardDateHarness(nonRootLeaf: false, fullParentInterior: false);
        Assert.Equal(1802, h.InitialLeafEntries.Count);
        Assert.Equal(11, h.InitialLeafPrefix);
        Assert.Equal(3615, PayloadBytes(h.InitialLeafEntries, 11));

        (double insertDate, uint targetDataPage, byte targetSlot) = position switch
        {
            "start_diff_date" => (EarlierDateOa, h.FreeDataPage, (byte)0),
            "start_same_date_other_page" => (BaseDateOa, h.LowFreeDataPage, (byte)0),
            "middle_covered" => (BaseDateOa, h.MidHoleDataPage, h.MidHoleSlot),
            "end_diff_date" => (LaterDateOa, h.FreeDataPage, (byte)0),
            _ => throw new ArgumentOutOfRangeException(nameof(position)),
        };

        // Insert through real SameWidthWriter.CompileInsert (choosing FreeMap so row lands on the requested data page).
        h.SetFreeMapSinglePage(targetDataPage);
        byte[] insertedEntry = InsertRowAndPublish(h, id: 900_001, oaDate: insertDate, out RowId placed);
        Assert.Equal(targetDataPage, placed.Page);
        Assert.Equal(targetSlot, placed.Row);

        List<byte[]> expected = SortedWith(h.InitialLeafEntries, insertedEntry);
        Assert.Equal(1803, expected.Count);

        List<uint> splitLeaves = AssertBTreeInvariants(h.Cache, h.Table, h.PhysicalIndex, expected);
        Assert.True(splitLeaves.Count >= 2, $"Expected root leaf to split into >= 2 leaves, got {splitLeaves.Count}.");

        // Verify Seek + follow-up inserts into EACH split leaf.
        VerifySeekAndFollowUpInserts(h, splitLeaves, expected);
    }

    // -------------------------------------------------------------------------
    // 4. Standard ACCDB: Non-root leaf (1,802 entries, 11B prefix, 3,615/3,616 B)
    //    under existing interior parent, including parent interior split cascade!
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("start_diff_date", false)]
    [InlineData("start_same_date_other_page", false)]
    [InlineData("middle_covered", false)]
    [InlineData("end_diff_date_non_rightmost", false)]
    [InlineData("start_diff_date", true)]
    [InlineData("end_diff_date_non_rightmost", true)]
    public void StandardAccdb_NonRootLeaf_1802_entries_11byte_prefix_Date_splits_with_peer_integrity_and_parent_interior_cascade(
        string position,
        bool fullParentInterior)
    {
        DateIndexHarness h = CreateStandardDateHarness(nonRootLeaf: true, fullParentInterior: fullParentInterior);
        Assert.Equal(1802, h.InitialLeafEntries.Count);
        Assert.Equal(11, h.InitialLeafPrefix);
        Assert.Equal(3615, PayloadBytes(h.InitialLeafEntries, 11));

        (double insertDate, uint targetDataPage) = position switch
        {
            "start_diff_date" => (EarlierDateOa, h.FreeDataPage),
            "start_same_date_other_page" => (BaseDateOa, h.LowFreeDataPage),
            "middle_covered" => (BaseDateOa, h.MidHoleDataPage),
            // Slightly later than BaseDateOa but still <= the stale/higher upper fence of the middle leaf so LeafForInsert lands on the non-rightmost 1,802-entry leaf!
            "end_diff_date_non_rightmost" => (BaseDateOa + 1.0, h.FreeDataPage),
            _ => throw new ArgumentOutOfRangeException(nameof(position)),
        };

        h.SetFreeMapSinglePage(targetDataPage);
        byte[] insertedEntry = InsertRowAndPublish(h, id: 900_002, oaDate: insertDate, out _);

        List<byte[]> expected = SortedWith(h.AllInitialEntries, insertedEntry);
        List<uint> allLeaves = AssertBTreeInvariants(h.Cache, h.Table, h.PhysicalIndex, expected);
        Assert.True(allLeaves.Count > h.InitialLeafCount);

        if (fullParentInterior)
        {
            // Confirm parent interior actually split and grew root to level >= 2!
            using PinLeaseResult rootPin = new PageSource(h.Cache).PinLease(h.PhysicalIndex.RootPage);
            Assert.True(rootPin.Succeeded);
            IndexPage root = IndexPages.Decode(rootPin.Bytes, D, out string? err)!;
            Assert.Null(err);
            Assert.False(root.IsLeaf);
            Assert.True(root.Level >= 2, $"Expected parent interior split cascade to promote root to level >= 2, got level {root.Level}.");
        }

        VerifySeekAndFollowUpInserts(h, allLeaves, expected);
    }

    // -------------------------------------------------------------------------
    // 5. General K = 3 multi-leaf split: Root (SplitRootMulti) + Non-Root
    //    (SplitLeafMulti) including mid-split parent interior split cascade
    //    AND end-to-end GrownTree -> TryPartitionLeafEntries (K = 3)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0)] // Parent has plenty of room for both separators (no parent split)
    [InlineData(1)] // Separator 0 fills parent to 212/212; Separator 1 triggers parent interior split cascade mid-way!
    [InlineData(2)] // Parent already at 212/212; Separator 0 triggers parent split + root promotion to level 2, Separator 1 lands in new depth-2 parent!
    public void SplitLeafMulti_K3_middle_uncovered_split_and_mid_split_parent_interior_cascade(int parentFullnessMode)
    {
        // Construct a 3-group K = 3 dataset: [900 entries P1] + [1 middle entry M] + [900 entries P3]
        // where NO 2-way split fits under either Tier 1 or Tier 2, forcing K = 3 leaves!
        byte[] keyP1 = EncodeDateKey(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Unspecified).ToOADate());
        byte[] keyMid = EncodeDateKey(new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Unspecified).ToOADate());
        byte[] keyP3 = EncodeDateKey(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Unspecified).ToOADate());
        List<byte[]> group1 = BuildDenseDateEntries(keyP1, basePage: 0x000200u, count: 900);
        byte[] midEntry = IndexEntryInsert.EncodeEntry(keyMid, new RowId(0x000200u, 0));
        List<byte[]> group3 = BuildDenseDateEntries(keyP3, basePage: 0x000200u, count: 900);
        List<byte[]> k3All = [.. group1, midEntry, .. group3];

        Assert.False(SameWidthWriter.TryPickLeafSplit(k3All, D.IndexPage.EntryAreaBytes, D.IndexPage.LeafTrailerBytes, out _, out _, out _));
        Assert.True(SameWidthWriter.TryPartitionLeafEntries(k3All, D.IndexPage.EntryAreaBytes, D.IndexPage.LeafTrailerBytes, out List<SameWidthWriter.LeafPartition> parts));
        Assert.Equal(3, parts.Count);

        // Build a non-root B-tree with parent fullness controlled by parentFullnessMode (212 entries = 3,604/3,616 B).
        int extraFences = parentFullnessMode switch
        {
            0 => 2,
            1 => 211, // 211 existing fences (3,587 B): sep 0 fits (212 = 3,604 B), sep 1 overflows (213 = 3,621 > 3,616) -> splits mid-way!
            2 => 212, // 212 existing fences (3,604 B): sep 0 overflows immediately -> splits root to level 2, sep 1 re-locates leaf[1] at depth 2!
            _ => throw new ArgumentOutOfRangeException(nameof(parentFullnessMode)),
        };

        DateIndexHarness h = CreateMultiLeafSplitHarness(extraFences, targetLeafAnchorEntry: group1[0], upperFenceEntry: group3[^1]);
        uint targetLeaf = h.TargetLeafPage;

        using (PrivateOverlay ov = h.Cache.CreateOverlay(LockerA))
        {
            var writer = new SameWidthWriter(new TableFootprints(h.Cache, D, h.Table, h.ExtentPages));
            var alloc = new PageAllocator(h.Cache, D, h.ExtentPages, maxPages: LargeFileMode.StandardMaxPages);
            var edits = new List<PageEdit>();

            using PinLeaseResult leafPin = new PageSource(h.Cache, ov).PinLease(targetLeaf);
            Assert.True(leafPin.Succeeded);
            IndexPage leaf = IndexPages.Decode(leafPin.Bytes, D, out string? decErr)!;
            Assert.Null(decErr);

            Assert.True(writer.SplitLeafMulti(h.PhysicalIndex, targetLeaf, leaf, k3All, parts, alloc, ov, edits, descentPath: null, out string? splitErr), splitErr);
            ApplyAndPublish(h, ov, edits, alloc.ExtentPages);
        }

        // Expected full sorted entries: all neighbor leaves' entries + k3All.
        List<byte[]> expected = [.. h.NeighborEntries, .. k3All];
        expected.Sort((a, b) => IndexKeys.Compare(a, b));

        List<uint> allLeaves = AssertBTreeInvariants(h.Cache, h.Table, h.PhysicalIndex, expected);
        Assert.Equal(h.InitialLeafCount + 2, allLeaves.Count); // +2 new leaves from K = 3 split

        if (parentFullnessMode > 0)
        {
            using PinLeaseResult rootPin = new PageSource(h.Cache).PinLease(h.PhysicalIndex.RootPage);
            Assert.True(rootPin.Succeeded);
            IndexPage root = IndexPages.Decode(rootPin.Bytes, D, out _)!;
            Assert.False(root.IsLeaf);
            Assert.Equal(2, root.Level);
        }

        // Verify Seek on each of the 3 split leaves (group1, midEntry, group3) and follow-up inserts.
        var nav = new IndexNavigator(new PageSource(h.Cache), D, h.PhysicalIndex, h.Table.FirstPage);
        foreach (byte[] probe in new[] { group1[0], group1[^1], midEntry, group3[0], group3[^1] })
        {
            byte[] probeKey = probe[..^4];
            RowId probeRow = ReadTrailerRowId(probe);
            IndexPosition? found = nav.FindEntry(probeKey, probeRow);
            Assert.NotNull(found);
            Assert.Null(nav.LastFailure);
        }
    }

    [Fact]
    public void SplitRootMulti_K3_and_overflowing_separator_cascade_maintain_all_BTree_invariants()
    {
        byte[] keyP1 = EncodeDateKey(EarlierDateOa);
        byte[] keyMid = EncodeDateKey(BaseDateOa);
        byte[] keyP3 = EncodeDateKey(LaterDateOa);
        List<byte[]> group1 = BuildDenseDateEntries(keyP1, basePage: 0x000200u, count: 900);
        byte[] midEntry = IndexEntryInsert.EncodeEntry(keyMid, new RowId(0x000200u, 0));
        List<byte[]> group3 = BuildDenseDateEntries(keyP3, basePage: 0x000200u, count: 900);
        List<byte[]> k3All = [.. group1, midEntry, .. group3];

        Assert.True(SameWidthWriter.TryPartitionLeafEntries(k3All, D.IndexPage.EntryAreaBytes, D.IndexPage.LeafTrailerBytes, out List<SameWidthWriter.LeafPartition> parts));
        Assert.Equal(3, parts.Count);

        DateIndexHarness h = CreateStandardDateHarness(nonRootLeaf: false, fullParentInterior: false);
        using (PrivateOverlay ov = h.Cache.CreateOverlay(LockerA))
        {
            var writer = new SameWidthWriter(new TableFootprints(h.Cache, D, h.Table, h.ExtentPages));
            var alloc = new PageAllocator(h.Cache, D, h.ExtentPages, maxPages: LargeFileMode.StandardMaxPages);
            var edits = new List<PageEdit>();

            using PinLeaseResult rootPin = new PageSource(h.Cache, ov).PinLease(h.PhysicalIndex.RootPage);
            Assert.True(rootPin.Succeeded);
            IndexPage root = IndexPages.Decode(rootPin.Bytes, D, out string? decErr)!;
            Assert.Null(decErr);

            Assert.True(writer.SplitRootMulti(h.PhysicalIndex, root, k3All, parts, alloc, ov, edits, out string? splitErr), splitErr);
            ApplyAndPublish(h, ov, edits, alloc.ExtentPages);
        }

        List<uint> leaves = AssertBTreeInvariants(h.Cache, h.Table, h.PhysicalIndex, k3All);
        Assert.Equal(3, leaves.Count);

        // Also verify SplitRootMulti fallback cascade when K - 1 separators exceed a single interior page
        // (e.g., 10 partitions of 400-byte entries -> 9 separators * 404 B = 3,636 B > 3,616 B).
        DateIndexHarness hCascade = CreateStandardDateHarness(nonRootLeaf: false, fullParentInterior: false);
        List<byte[]> wideEntries = [];
        List<SameWidthWriter.LeafPartition> wideParts = [];
        for (int i = 0; i < 10; i++)
        {
            byte[] entry = new byte[400];
            entry[0] = 0x7F;
            entry[1] = (byte)(0x10 + i);
            for (int b = 2; b < 396; b++) entry[b] = (byte)(0x20 + i);
            entry[396] = 0x00;
            entry[397] = 0x00;
            entry[398] = (byte)(0x50 + i);
            entry[399] = 0;
            wideEntries.Add(entry);
            wideParts.Add(new SameWidthWriter.LeafPartition(i, 1, 0));
        }

        using (PrivateOverlay ov = hCascade.Cache.CreateOverlay(LockerA))
        {
            var writer = new SameWidthWriter(new TableFootprints(hCascade.Cache, D, hCascade.Table, hCascade.ExtentPages));
            var alloc = new PageAllocator(hCascade.Cache, D, hCascade.ExtentPages, maxPages: LargeFileMode.StandardMaxPages);
            var edits = new List<PageEdit>();

            using PinLeaseResult rootPin = new PageSource(hCascade.Cache, ov).PinLease(hCascade.PhysicalIndex.RootPage);
            Assert.True(rootPin.Succeeded);
            IndexPage root = IndexPages.Decode(rootPin.Bytes, D, out string? decErr)!;
            Assert.Null(decErr);

            Assert.True(writer.SplitRootMulti(hCascade.PhysicalIndex, root, wideEntries, wideParts, alloc, ov, edits, out string? splitErr), splitErr);
            ApplyAndPublish(hCascade, ov, edits, alloc.ExtentPages);
        }

        List<uint> cascadeLeaves = AssertBTreeInvariants(hCascade.Cache, hCascade.Table, hCascade.PhysicalIndex, wideEntries);
        Assert.Equal(10, cascadeLeaves.Count);
        using (PinLeaseResult rootPin = new PageSource(hCascade.Cache).PinLease(hCascade.PhysicalIndex.RootPage))
        {
            IndexPage root = IndexPages.Decode(rootPin.Bytes, D, out _)!;
            Assert.False(root.IsLeaf);
            Assert.Equal(2, root.Level); // Cascaded past level-1 root!
        }
    }

    [Fact]
    public void EndToEnd_GrownTree_invokes_TryPartitionLeafEntries_K3_SplitLeafMulti_for_strict_prefix_leaf()
    {
        // End-to-end SameWidthWriter.CompileInsert hitting GrownTree -> TryPickLeafSplit (false) ->
        // TryPartitionLeafEntries (K = 3) -> SplitLeafMulti on a real non-root index leaf!
        // Leaf has 1,802 entries: entries[0] (10B, strict prefix of entries[1..1801]) + entries[1..1801] (12B),
        // stored prefix = 10 -> 10 + 1801 * 2 = 3,612 <= 3,616 B.
        // An uncovered 10B entry > entries[^1] lands on this non-root leaf (under a higher fence) -> K = 3 leaves!
        TextIndexHarness th = CreateStrictPrefixTextHarness(out string insertText, out byte[] expectedInsertedEntry, out uint targetDataPage);

        th.SetFreeMapSinglePage(targetDataPage);
        byte[] insertedEntry = InsertTextRowAndPublish(th, id: 1, text: insertText);
        Assert.Equal(expectedInsertedEntry, insertedEntry);

        List<byte[]> expected = SortedWith(th.AllInitialEntries, insertedEntry);
        List<uint> allLeaves = AssertBTreeInvariants(th.Cache, th.Table, th.PhysicalIndex, expected);
        // Original had 3 leaves (prev, target, next); K = 3 split turns target into 3 leaves -> 5 leaves total!
        Assert.Equal(5, allLeaves.Count);
    }

    // -------------------------------------------------------------------------
    // 6. Large-File Mode (CalcDbLargeFile=1):
    //    - Exact field bug reproduction on leaf 353,649 (0x056571) via .Update (Compile)
    //    - Multi-GiB LargeActive (> 32 GiB, page 0x80_6571) root & non-root splits
    //    - A-04 24-bit RowLocator ceiling refusal at page 2^24 (0x0100_0000)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("start_diff_date")]
    [InlineData("start_same_date_other_page")]
    [InlineData("end_diff_date")]
    public void LargeFileMode_Leaf353649_1802_entries_11byte_prefix_Date_Update_reproduces_and_fixes_field_bug(string position)
    {
        // Exact field bug parameters:
        // Leaf page 353,649 (0x056571), 1,802 Date entries sharing 11-byte prefix (9B Date key + 2B 0x05 0x65),
        // 3,615 / 3,616 B, Large-File Mode (CalcDbLargeFile=1, sealed LargeActive), triggered by .Update (Compile)!
        const uint fieldLeafPage = 353_649u; // 0x056571
        const uint fieldDataBase = 0x056500u; // 353,536..353,791 (shares top 2 bytes 0x05, 0x65)

        DateIndexHarness h = CreateLargeFileDateHarness(
            leafPageNumber: fieldLeafPage,
            denseDataBasePage: fieldDataBase,
            nonRootLeaf: true,
            extentPages: 360_000u);

        Assert.Equal(1802, h.InitialLeafEntries.Count);
        Assert.Equal(11, h.InitialLeafPrefix);
        Assert.Equal(3615, PayloadBytes(h.InitialLeafEntries, 11));

        // Update an existing row (stored on LowUpdateDataPage, originally indexed on prevLeaf with a very early date)
        // so its new Date lands uncovered on leaf 353,649!
        double newDate = position switch
        {
            "start_diff_date" => EarlierDateOa,
            "start_same_date_other_page" => BaseDateOa, // same 9B Date key, RowId page 0x000040 < 0x056500!
            "end_diff_date" => BaseDateOa + 1.0,       // uncovered after last entry on non-rightmost leaf 353,649!
            _ => throw new ArgumentOutOfRangeException(nameof(position)),
        };

        RowId rowToUpdate = h.UpdatableRow;
        byte[] oldEntry = h.UpdatableRowInitialEntry;
        byte[] newEntry = UpdateRowDateAndPublish(h, rowToUpdate, id: 1, newOaDate: newDate);

        List<byte[]> expected = [.. h.AllInitialEntries.Where(e => !e.AsSpan().SequenceEqual(oldEntry)), newEntry];
        expected.Sort((a, b) => IndexKeys.Compare(a, b));

        List<uint> allLeaves = AssertBTreeInvariants(h.Cache, h.Table, h.PhysicalIndex, expected);
        Assert.True(allLeaves.Count > h.InitialLeafCount);
        VerifySeekAndFollowUpInserts(h, allLeaves, expected);
    }

    [Theory]
    [InlineData(false, "start_diff_date")]
    [InlineData(false, "middle_covered")]
    [InlineData(false, "end_diff_date")]
    [InlineData(true, "start_diff_date")]
    [InlineData(true, "start_same_date_other_page")]
    [InlineData(true, "end_diff_date")]
    public void LargeFileMode_Over32GiB_0x806571_1802_entries_11byte_prefix_Date_root_and_nonroot_splits(
        bool nonRootLeaf,
        string position)
    {
        // Multi-GiB LargeActive (> 32 GiB, crossing signed-bit boundary 0x80_0000; A-04 §§1.2, 4.1):
        // Data pages 0x806500..0x8065FF (8,414,464+), leaf page 0x806571 (8,414,577),
        // 11-byte prefix = 9B Date key + [0x80, 0x65], 3,615 / 3,616 B, sealed Version = 0x85!
        const uint highLeafPage = 0x0080_6571u;
        const uint highDataBase = 0x0080_6500u;
        const uint highExtent = 0x0080_6800u;

        DateIndexHarness h = CreateLargeFileDateHarness(
            leafPageNumber: highLeafPage,
            denseDataBasePage: highDataBase,
            nonRootLeaf: nonRootLeaf,
            extentPages: highExtent);

        (double insertDate, uint targetDataPage) = position switch
        {
            "start_diff_date" => (EarlierDateOa, h.FreeDataPage),
            "start_same_date_other_page" => (BaseDateOa, h.LowFreeDataPage),
            "middle_covered" => (BaseDateOa, h.MidHoleDataPage),
            "end_diff_date" => (nonRootLeaf ? BaseDateOa + 1.0 : LaterDateOa, h.FreeDataPage),
            _ => throw new ArgumentOutOfRangeException(nameof(position)),
        };

        h.SetFreeMapSinglePage(targetDataPage);
        byte[] insertedEntry = InsertRowAndPublish(h, id: 900_099, oaDate: insertDate, out RowId placed);
        Assert.Equal(targetDataPage, placed.Page);

        List<byte[]> expected = SortedWith(h.AllInitialEntries, insertedEntry);
        List<uint> allLeaves = AssertBTreeInvariants(h.Cache, h.Table, h.PhysicalIndex, expected);
        Assert.True(allLeaves.Count > h.InitialLeafCount);
        VerifySeekAndFollowUpInserts(h, allLeaves, expected);
    }

    [Fact]
    public void LargeFileMode_RowId_trailer_width_is_4_bytes_and_refuses_pages_at_or_above_2_pow_24()
    {
        // A-04 §§1.1, 1.2, 4.1: 4-byte RowLocator (u24BE page + u8 slot) is the exact 64 GiB ceiling.
        Assert.Equal(4, D.IndexPage.LeafTrailerBytes);
        Assert.Equal(8, D.IndexPage.InteriorTrailerBytes);

        byte[] key = EncodeDateKey(BaseDateOa);
        byte[] maxValid = IndexEntryInsert.EncodeEntry(key, new RowId(LargeFileMode.LargeFileMaxPageNumber, 0xFE));
        Assert.Equal(13, maxValid.Length);
        Assert.Equal(0xFF, maxValid[9]);
        Assert.Equal(0xFF, maxValid[10]);
        Assert.Equal(0xFF, maxValid[11]);
        Assert.Equal(0xFE, maxValid[12]);

        Assert.Throws<InvalidOperationException>(() =>
            IndexEntryInsert.EncodeEntry(key, new RowId(LargeFileMode.LargeFileMaxPages, 0)));
    }

    // -------------------------------------------------------------------------
    // Helpers: B-tree invariant checker, Seek & follow-up insert verifier
    // -------------------------------------------------------------------------

    private static List<uint> AssertBTreeInvariants(
        PageCache cache,
        TableDefinition table,
        PhysicalIndex physical,
        IReadOnlyList<byte[]> expectedSortedEntries)
    {
        var source = new PageSource(cache);
        uint rootPage = physical.RootPage;
        uint owner = table.FirstPage;

        // Decode owned map so we verify every reachable B-tree page is owned by the index.
        RowLocator effectiveOwned = UsageMapRelocator.ResolveEffectiveIndexOwnedMap(owner, physical.Number, physical.OwnedMap, source, D);
        using PinLeaseResult ownedMapPin = source.PinLease(effectiveOwned.Page);
        Assert.True(ownedMapPin.Succeeded);
        var ownedSlot = DataPages.CheckedSlot(ownedMapPin.Bytes, effectiveOwned.Row, D, out string? slotErr)!.Value;
        Assert.Null(slotErr);
        MapDeclaration ownedDecl = MapDeclaration.Decode(ownedMapPin.Bytes.Slice(ownedSlot.Start, ownedSlot.Length), D, out string? mapErr)!;
        Assert.Null(mapErr);

        bool IsOwned(uint page)
        {
            if (ownedDecl.IsInline)
            {
                return ownedDecl.InlineContains(page) == true;
            }
            (uint BitmapPage, long AbsoluteByte, byte Bit)? loc = ownedDecl.ReferenceLocation(page, D);
            if (loc is null) return false;
            using PinLeaseResult bmpPin = source.PinLease(loc.Value.BitmapPage);
            if (!bmpPin.Succeeded) return false;
            int off = (int)(loc.Value.AbsoluteByte - ((long)loc.Value.BitmapPage * PageSize));
            return (bmpPin.Bytes[off] & loc.Value.Bit) != 0;
        }

        // BFS / level-by-level traversal checking interior bounds, levels, peer chains, ownership, and payloads.
        var visited = new HashSet<uint>();
        var levelPages = new Dictionary<int, List<uint>>();
        var leavesInOrder = new List<uint>();
        var scannedEntries = new List<byte[]>(expectedSortedEntries.Count);

        void Walk(uint page, int? expectedLevel, byte[]? minExclusive, byte[]? maxInclusive)
        {
            Assert.True(visited.Add(page), $"Cycle or duplicate reference to index page {page}.");
            Assert.True(IsOwned(page), $"Index page {page} is not marked owned in physical index OwnedMap.");

            using PinLeaseResult pin = source.PinLease(page);
            Assert.True(pin.Succeeded, $"Failed to pin index page {page}.");
            IndexPage node = IndexPages.Decode(pin.Bytes, D, out string? decErr)!;
            Assert.Null(decErr);
            Assert.Equal(owner, node.Owner);

            if (expectedLevel is { } expLvl)
            {
                Assert.Equal(expLvl, node.Level);
            }
            if (!levelPages.TryGetValue(node.Level, out List<uint>? atLevel))
            {
                atLevel = [];
                levelPages[node.Level] = atLevel;
            }
            atLevel.Add(page);

            byte[][] entries = IndexPages.Entries(node);
            int used = PayloadBytes(entries, node.PrefixLength);
            Assert.True(used <= D.IndexPage.EntryAreaBytes, $"Index page {page} payload {used} exceeds {D.IndexPage.EntryAreaBytes}.");
            Assert.Equal(D.IndexPage.EntryAreaBytes - used, node.FreeCount);

            // Verify strict ascending order and prefix coverage on every entry.
            for (int i = 0; i < entries.Length; i++)
            {
                Assert.True(entries[i].Length >= node.PrefixLength);
                if (i > 0)
                {
                    Assert.True(IndexKeys.Compare(entries[i - 1], entries[i]) < 0, $"Page {page}: entry {i} not strictly sorted.");
                    Assert.True(entries[i].AsSpan(0, node.PrefixLength).SequenceEqual(entries[0].AsSpan(0, node.PrefixLength)),
                        $"Page {page}: entry {i} does not share {node.PrefixLength}-byte prefix.");
                }
            }

            if (node.IsLeaf)
            {
                Assert.Equal(0, node.Level);
                if (page != rootPage)
                {
                    Assert.True(entries.Length >= 1, $"Non-root leaf {page} is empty.");
                }
                if (entries.Length <= 1)
                {
                    Assert.Equal(0, node.PrefixLength);
                }
                foreach (byte[] e in entries)
                {
                    if (minExclusive is not null)
                    {
                        Assert.True(IndexKeys.Compare(e, minExclusive) > 0, $"Leaf {page} entry violates minExclusive fence.");
                    }
                    if (maxInclusive is not null)
                    {
                        Assert.True(IndexKeys.Compare(e, maxInclusive) <= 0, $"Leaf {page} entry violates maxInclusive fence.");
                    }
                    scannedEntries.Add(e);
                }
                leavesInOrder.Add(page);
                return;
            }

            Assert.True(node.Level >= 1, $"Interior page {page} has level {node.Level}.");
            byte[]? childMin = minExclusive;
            for (int i = 0; i < entries.Length; i++)
            {
                byte[] fenceFull = entries[i];
                byte[] fenceKeyRow = fenceFull[..^4];
                uint child = BinaryPrimitives.ReadUInt32BigEndian(fenceFull.AsSpan(fenceFull.Length - 4, 4));
                if (childMin is not null)
                {
                    Assert.True(IndexKeys.Compare(fenceKeyRow, childMin) > 0, $"Interior {page} fence {i} not > previous fence.");
                }
                if (maxInclusive is not null)
                {
                    Assert.True(IndexKeys.Compare(fenceKeyRow, maxInclusive) <= 0, $"Interior {page} fence {i} exceeds parent max fence.");
                }
                Walk(child, node.Level - 1, childMin, fenceKeyRow);
                childMin = fenceKeyRow;
            }
            Assert.True(node.TailChild != 0, $"Interior page {page} has zero TailChild.");
            Walk(node.TailChild, node.Level - 1, childMin, maxInclusive);
        }

        Walk(rootPage, expectedLevel: null, minExclusive: null, maxInclusive: null);

        // Verify peer chains (forward NextPeer and backward PreviousPeer) at EVERY level (leaves AND interiors!).
        foreach ((int lvl, List<uint> pages) in levelPages)
        {
            for (int i = 0; i < pages.Count; i++)
            {
                using PinLeaseResult pin = source.PinLease(pages[i]);
                IndexPage p = IndexPages.Decode(pin.Bytes, D, out _)!;
                uint expectedPrev = i == 0 ? 0u : pages[i - 1];
                uint expectedNext = i == pages.Count - 1 ? 0u : pages[i + 1];
                Assert.Equal(expectedPrev, p.PreviousPeer);
                Assert.Equal(expectedNext, p.NextPeer);
            }
            Assert.True(lvl >= 0);
        }

        // Verify exact sorted full entry set from tree walk.
        Assert.Equal(expectedSortedEntries.Count, scannedEntries.Count);
        for (int i = 0; i < expectedSortedEntries.Count; i++)
        {
            Assert.True(expectedSortedEntries[i].AsSpan().SequenceEqual(scannedEntries[i]), $"Tree walk mismatch at entry {i}.");
        }

        // Verify full IndexNavigator forward scan (First -> Next) and backward scan (Last -> Previous).
        var nav = new IndexNavigator(source, D, physical, owner);
        var forwardRows = new List<(byte[] Key, RowId Row)>(expectedSortedEntries.Count);
        IndexPosition? cur = nav.First();
        Assert.Null(nav.LastFailure);
        while (cur is { } pos)
        {
            byte[] k = nav.KeyBytes(pos)!;
            forwardRows.Add((k, pos.Row));
            cur = nav.Next(pos);
            Assert.Null(nav.LastFailure);
        }
        Assert.Equal(expectedSortedEntries.Count, forwardRows.Count);
        for (int i = 0; i < expectedSortedEntries.Count; i++)
        {
            byte[] expectedKey = expectedSortedEntries[i][..^4];
            RowId expectedRow = ReadTrailerRowId(expectedSortedEntries[i]);
            Assert.Equal(expectedKey, forwardRows[i].Key);
            Assert.Equal(expectedRow, forwardRows[i].Row);
        }

        int backIdx = expectedSortedEntries.Count - 1;
        cur = nav.Last();
        Assert.Null(nav.LastFailure);
        while (cur is { } pos)
        {
            Assert.True(backIdx >= 0);
            Assert.Equal(ReadTrailerRowId(expectedSortedEntries[backIdx]), pos.Row);
            backIdx--;
            cur = nav.Previous(pos);
            Assert.Null(nav.LastFailure);
        }
        Assert.Equal(-1, backIdx);

        return leavesInOrder;
    }

    private static void VerifySeekAndFollowUpInserts(DateIndexHarness h, IReadOnlyList<uint> splitLeaves, List<byte[]> expected)
    {
        var source = new PageSource(h.Cache);
        var nav = new IndexNavigator(source, D, h.PhysicalIndex, h.Table.FirstPage);

        // Seek first and last entry of EVERY split leaf via IndexNavigator.FindEntry + LowerBound!
        var followUpDates = new List<double>();
        foreach (uint leafPage in splitLeaves)
        {
            using PinLeaseResult pin = source.PinLease(leafPage);
            Assert.True(pin.Succeeded);
            IndexPage leaf = IndexPages.Decode(pin.Bytes, D, out _)!;
            byte[][] entries = IndexPages.Entries(leaf);
            Assert.True(entries.Length >= 1);

            foreach (byte[] sample in new[] { entries[0], entries[^1] })
            {
                byte[] sampleKey = sample[..^4];
                RowId sampleRow = ReadTrailerRowId(sample);
                IndexPosition? hit = nav.FindEntry(sampleKey, sampleRow);
                Assert.NotNull(hit);
                Assert.Equal(leafPage, hit.Value.Leaf);
                Assert.Equal(sampleRow, hit.Value.Row);

                IndexPosition? lb = nav.LowerBound(KeyBound.Low(sampleKey));
                Assert.NotNull(lb);
                Assert.True(nav.KeyMatches(lb.Value, KeyBound.Low(sampleKey)));
            }

            // Pick a follow-up Date value that targets this leaf's key neighborhood.
            followUpDates.Add(DecodeDateKey(entries[0].AsSpan(0, entries[0].Length - 4)));
        }

        // Perform one follow-up insert per distinct leaf date neighborhood (using fresh data page).
        int nextId = 950_000;
        var seenDates = new HashSet<double>();
        foreach (double d in followUpDates)
        {
            if (!seenDates.Add(d))
            {
                continue;
            }
            h.SetFreeMapSinglePage(h.FollowUpDataPage);
            byte[] followEntry = InsertRowAndPublish(h, id: ++nextId, oaDate: d, out _);
            expected = SortedWith(expected, followEntry);
        }

        AssertBTreeInvariants(h.Cache, h.Table, h.PhysicalIndex, expected);
    }

    // -------------------------------------------------------------------------
    // Harness builders (Standard ACCDB, Large-File Mode, Strict-Prefix Text)
    // -------------------------------------------------------------------------

    private sealed class DateIndexHarness
    {
        public required SparseVirtualDatabaseFile File { get; init; }
        public required PageCache Cache { get; init; }
        public required TableDefinition Table { get; init; }
        public required PhysicalIndex PhysicalIndex { get; init; }
        public required uint TargetLeafPage { get; init; }
        public required uint MapPage { get; init; }
        public required uint FreeDataPage { get; init; }
        public required uint LowFreeDataPage { get; init; }
        public required uint MidHoleDataPage { get; init; }
        public required byte MidHoleSlot { get; init; }
        public required uint FollowUpDataPage { get; init; }
        public required List<byte[]> InitialLeafEntries { get; init; }
        public required int InitialLeafPrefix { get; init; }
        public required List<byte[]> AllInitialEntries { get; init; }
        public required List<byte[]> NeighborEntries { get; init; }
        public required int InitialLeafCount { get; init; }
        public required RowId UpdatableRow { get; init; }
        public required byte[] UpdatableRowInitialEntry { get; init; }
        public required uint MaxPages { get; init; }
        public ulong ExtentPages { get; set; }

        public void SetFreeMapSinglePage(uint dataPage)
        {
            byte[] mapRaw = File.GetPageCopy(MapPage);
            byte[] freeDecl = BuildInlineMapDecl(dataPage, [dataPage]);
            Assert.True(DataPages.TryReplaceRow(mapRaw, Table.FreeMap.Row, freeDecl, D, out string? err), err);
            File.SetPage(MapPage, mapRaw);
            Cache.RefreshFromFile();
        }
    }

    private sealed class TextIndexHarness
    {
        public required SparseVirtualDatabaseFile File { get; init; }
        public required PageCache Cache { get; init; }
        public required TableDefinition Table { get; init; }
        public required PhysicalIndex PhysicalIndex { get; init; }
        public required uint MapPage { get; init; }
        public required List<byte[]> AllInitialEntries { get; init; }
        public ulong ExtentPages { get; set; }

        public void SetFreeMapSinglePage(uint dataPage)
        {
            byte[] mapRaw = File.GetPageCopy(MapPage);
            byte[] freeDecl = BuildInlineMapDecl(dataPage, [dataPage]);
            Assert.True(DataPages.TryReplaceRow(mapRaw, Table.FreeMap.Row, freeDecl, D, out string? err), err);
            File.SetPage(MapPage, mapRaw);
            Cache.RefreshFromFile();
        }
    }

    private static DateIndexHarness CreateStandardDateHarness(bool nonRootLeaf, bool fullParentInterior)
    {
        const uint tdefPage = 42u;
        const uint mapPage = 43u;
        const uint idxRootPage = 44u;
        const uint lowFreeDataPage = 60u;       // 0x00003C (< 0x000200, so same-Date RowId < 0x000200)
        const uint freeDataPage = 61u;          // 0x00003D
        const uint followUpDataPage = 62u;      // 0x00003E
        const uint denseDataBase = 0x000200u;   // 512..767 (256 pages sharing top 2 bytes 0x00, 0x02)
        const uint prevLeafPage = 800u;
        uint targetLeafPage = nonRootLeaf ? 801u : idxRootPage;
        const uint nextLeafPage = 802u;
        const uint extentPages = 1400u;

        var file = new SparseVirtualDatabaseFile(extentPages, PageSize);
        file.SetPage(0, BuildAce2016Header(sealedLarge: false));
        // Page 1 global free map: inline covers 0..2047 with pages [extentPages..2047] free.
        List<uint> freeGlobal = [];
        for (uint p = extentPages; p < 2048; p++) freeGlobal.Add(p);
        byte[] page1Inline = MapDeclaration.EncodeInline(0, freeGlobal.ToArray(), D, bitmapBytes: 256);
        file.SetPage(1, BuildDataPage(0, [page1Inline, BuildInlineMapDecl(0, [])]));

        var columns = new List<ColumnSpec>
        {
            new("ID", NativeTypes.Long, 0, 0, 0, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 0, Length: 4),
            new("D", NativeTypes.DateTime, 1, 1, 1, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 4, Length: 8),
        };
        var physIdx = new PhysicalIndexSpec(
            [new IndexColumn(1, Ascending: true, Flags: 0x01)],
            new RowLocator(mapPage, 2),
            idxRootPage,
            Flags: 0x00,
            EntryCount: 1802,
            UniqueEntryCount: 1);
        var logIdx = new LogicalIndexSpec("IX_Date", 0, 0, IndexType: 0);
        var tdefSpec = new TableDefSpec(0x4E, 1802, 0, 2, 0, new RowLocator(mapPage, 0), new RowLocator(mapPage, 1), columns, [physIdx], [logIdx], []);
        byte[] tdefBytes = new byte[PageSize];
        TableDefEncoder.Encode(tdefBytes, tdefSpec, D);
        file.SetPage(tdefPage, tdefBytes);

        // Build 1,802 Date entries sharing 11-byte prefix (9B Date + [0x00, 0x02]), leaving a clean hole on denseDataBase + 128 slot 0 for middle_covered!
        byte[] baseDateKey = EncodeDateKey(BaseDateOa);
        uint midHolePage = denseDataBase + 128u;
        const byte midHoleSlot = 0;
        List<byte[]> denseEntries = BuildDenseDateEntriesWithHole(baseDateKey, denseDataBase, count: 1802, holePage: midHolePage, holeSlot: midHoleSlot);
        Assert.Equal(1802, denseEntries.Count);
        Assert.Equal(3615, PayloadBytes(denseEntries, 11));

        // Populate empty/valid data pages for lowFreeDataPage, freeDataPage, midHolePage, followUpDataPage.
        foreach (uint dp in new[] { lowFreeDataPage, freeDataPage, midHolePage, followUpDataPage })
        {
            file.SetPage(dp, BuildEmptyDataPage(tdefPage));
        }

        // Write index tree (root leaf OR non-root leaf under level-1 interior root).
        var idxOwnedPages = new List<uint> { idxRootPage };
        var allInitial = new List<byte[]>();
        var neighborEntries = new List<byte[]>();
        int initialLeafCount;

        if (!nonRootLeaf)
        {
            byte[] leafBytes = new byte[PageSize];
            IndexPages.InitializeLeaf(leafBytes, tdefPage, D);
            Assert.True(IndexPages.TryWriteEntries(leafBytes, denseEntries, 11, D, out string? wErr), wErr);
            file.SetPage(idxRootPage, leafBytes);
            allInitial.AddRange(denseEntries);
            initialLeafCount = 1;
        }
        else
        {
            // prevLeafPage holds an entry strictly below EarlierDateOa;
            // targetLeafPage holds the 1,802 BaseDateOa entries (with stale/higher fence BaseDateOa + 2.0 so BaseDateOa + 1.0 lands on targetLeafPage!);
            // nextLeafPage holds an entry strictly above BaseDateOa + 2.0;
            // optionally pad 210 additional right leaves so root interior has 212 entries (3,604 / 3,616 B -> splits on next separator!).
            double veryEarly = EarlierDateOa - 365.0;
            byte[] prevEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(veryEarly), new RowId(55u, 0));
            byte[] staleUpperFenceEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(BaseDateOa + 2.0), new RowId(0x0002FFu, 0xFF));
            byte[] nextEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(BaseDateOa + 10.0), new RowId(56u, 0));

            byte[] prevLeaf = new byte[PageSize];
            IndexPages.InitializeLeaf(prevLeaf, tdefPage, D);
            IndexPages.SetPeers(prevLeaf, 0, targetLeafPage, D);
            Assert.True(IndexPages.TryWriteEntries(prevLeaf, [prevEntry], 0, D, out _));
            file.SetPage(prevLeafPage, prevLeaf);

            byte[] targetLeaf = new byte[PageSize];
            IndexPages.InitializeLeaf(targetLeaf, tdefPage, D);
            IndexPages.SetPeers(targetLeaf, prevLeafPage, nextLeafPage, D);
            Assert.True(IndexPages.TryWriteEntries(targetLeaf, denseEntries, 11, D, out _));
            file.SetPage(targetLeafPage, targetLeaf);

            List<byte[]> rootFences =
            [
                IndexPages.InteriorEntry(prevEntry, prevLeafPage),
                IndexPages.InteriorEntry(staleUpperFenceEntry, targetLeafPage),
            ];
            idxOwnedPages.Add(prevLeafPage);
            idxOwnedPages.Add(targetLeafPage);
            idxOwnedPages.Add(nextLeafPage);

            neighborEntries.Add(prevEntry);
            neighborEntries.Add(nextEntry);

            int extraRightLeaves = fullParentInterior ? 210 : 0; // total fences = 2 + 210 = 212 (212 * 17 = 3,604 / 3,616 B)
            uint prevOfChain = targetLeafPage;
            uint curLeaf = nextLeafPage;
            byte[] curEntry = nextEntry;
            for (int r = 0; r <= extraRightLeaves; r++)
            {
                uint nextOfChain = r < extraRightLeaves ? 803u + (uint)r : 0u;
                byte[] leafRaw = new byte[PageSize];
                IndexPages.InitializeLeaf(leafRaw, tdefPage, D);
                IndexPages.SetPeers(leafRaw, prevOfChain, nextOfChain, D);
                Assert.True(IndexPages.TryWriteEntries(leafRaw, [curEntry], 0, D, out _));
                file.SetPage(curLeaf, leafRaw);
                if (r < extraRightLeaves)
                {
                    rootFences.Add(IndexPages.InteriorEntry(curEntry, curLeaf));
                    prevOfChain = curLeaf;
                    curLeaf = nextOfChain;
                    idxOwnedPages.Add(curLeaf);
                    curEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(BaseDateOa + 11.0 + r), new RowId(57u + (uint)r, 0));
                    neighborEntries.Add(curEntry);
                }
            }
            uint tailChild = curLeaf;
            byte[] rootBytes = new byte[PageSize];
            IndexPages.InitializeLeaf(rootBytes, tdefPage, D);
            Assert.True(IndexPages.TryMakeInterior(rootBytes, rootFences, tailChild, 1, D, out string? rootErr), rootErr);
            file.SetPage(idxRootPage, rootBytes);

            allInitial.AddRange(denseEntries);
            allInitial.AddRange(neighborEntries);
            allInitial.Sort((a, b) => IndexKeys.Compare(a, b));
            initialLeafCount = 3 + extraRightLeaves;
        }

        // OwnedMap (slot 0) covers all data pages via Type 0x01 block 0 bitmap on page 45;
        // FreeMap (slot 1) = inline; Index OwnedMap (slot 2) = Type 0x01 block 0 bitmap on page 46.
        const uint dataBmpPage = 45u;
        const uint idxBmpPage = 46u;
        List<uint> ownedDataPages = [lowFreeDataPage, freeDataPage, midHolePage, followUpDataPage];
        for (uint p = denseDataBase; p < denseDataBase + 256u; p++) ownedDataPages.Add(p);
        file.SetPage(dataBmpPage, BuildBitmapPage(0, ownedDataPages));
        file.SetPage(idxBmpPage, BuildBitmapPage(0, idxOwnedPages));
        file.SetPage(mapPage, BuildDataPage(0,
        [
            BuildReferenceMapDecl(17, [(0, dataBmpPage)]),
            BuildInlineMapDecl(freeDataPage, [freeDataPage]),
            BuildReferenceMapDecl(17, [(0, idxBmpPage)]),
        ]));

        var cache = new PageCache(file, file.Incarnation, PageSize, 512);
        var source = new PageSource(cache);
        TableDefSegmentView segs = TableDefSegmentView.Open(tdefPage, p => source.Pin(p).Pin?.Memory, D, 64, out _)!;
        TableDefinition table = TableDefDecoder.Decode(segs, tdefPage, D, out _)!;

        return new DateIndexHarness
        {
            File = file,
            Cache = cache,
            Table = table,
            PhysicalIndex = table.PhysicalIndexes[0],
            TargetLeafPage = targetLeafPage,
            MapPage = mapPage,
            FreeDataPage = freeDataPage,
            LowFreeDataPage = lowFreeDataPage,
            MidHoleDataPage = midHolePage,
            MidHoleSlot = midHoleSlot,
            FollowUpDataPage = followUpDataPage,
            InitialLeafEntries = denseEntries,
            InitialLeafPrefix = 11,
            AllInitialEntries = allInitial,
            NeighborEntries = neighborEntries,
            InitialLeafCount = initialLeafCount,
            UpdatableRow = default,
            UpdatableRowInitialEntry = [],
            MaxPages = LargeFileMode.StandardMaxPages,
            ExtentPages = extentPages,
        };
    }

    private static DateIndexHarness CreateMultiLeafSplitHarness(int totalParentFences, byte[] targetLeafAnchorEntry, byte[] upperFenceEntry)
    {
        const uint tdefPage = 42u;
        const uint mapPage = 43u;
        const uint idxRootPage = 44u;
        const uint prevLeafPage = 100u;
        const uint targetLeafPage = 101u;
        const uint nextLeafPage = 102u;
        const uint extentPages = 1200u;

        var file = new SparseVirtualDatabaseFile(extentPages, PageSize);
        file.SetPage(0, BuildAce2016Header(sealedLarge: false));
        List<uint> freeGlobal = [];
        for (uint p = extentPages; p < 2048; p++) freeGlobal.Add(p);
        file.SetPage(1, BuildDataPage(0, [MapDeclaration.EncodeInline(0, freeGlobal.ToArray(), D, bitmapBytes: 256), BuildInlineMapDecl(0, [])]));

        var columns = new List<ColumnSpec>
        {
            new("ID", NativeTypes.Long, 0, 0, 0, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 0, Length: 4),
            new("D", NativeTypes.DateTime, 1, 1, 1, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 4, Length: 8),
        };
        var physIdx = new PhysicalIndexSpec(
            [new IndexColumn(1, Ascending: true, Flags: 0x01)],
            new RowLocator(mapPage, 2),
            idxRootPage,
            Flags: 0x00,
            EntryCount: 1801,
            UniqueEntryCount: 3);
        var logIdx = new LogicalIndexSpec("IX_Date", 0, 0, IndexType: 0);
        var tdefSpec = new TableDefSpec(0x4E, 1801, 0, 2, 0, new RowLocator(mapPage, 0), new RowLocator(mapPage, 1), columns, [physIdx], [logIdx], []);
        byte[] tdefBytes = new byte[PageSize];
        TableDefEncoder.Encode(tdefBytes, tdefSpec, D);
        file.SetPage(tdefPage, tdefBytes);

        byte[] prevEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).ToOADate()), new RowId(55u, 0));
        byte[] prevLeaf = new byte[PageSize];
        IndexPages.InitializeLeaf(prevLeaf, tdefPage, D);
        IndexPages.SetPeers(prevLeaf, 0, targetLeafPage, D);
        Assert.True(IndexPages.TryWriteEntries(prevLeaf, [prevEntry], 0, D, out _));
        file.SetPage(prevLeafPage, prevLeaf);

        // targetLeafPage starts with a placeholder entry; SplitLeafMulti will rewrite it with K = 3 partitions.
        byte[] targetLeaf = new byte[PageSize];
        IndexPages.InitializeLeaf(targetLeaf, tdefPage, D);
        IndexPages.SetPeers(targetLeaf, prevLeafPage, nextLeafPage, D);
        Assert.True(IndexPages.TryWriteEntries(targetLeaf, [targetLeafAnchorEntry], 0, D, out _));
        file.SetPage(targetLeafPage, targetLeaf);

        List<byte[]> rootFences =
        [
            IndexPages.InteriorEntry(prevEntry, prevLeafPage),
            IndexPages.InteriorEntry(upperFenceEntry, targetLeafPage),
        ];
        List<uint> idxOwnedPages = [idxRootPage, prevLeafPage, targetLeafPage, nextLeafPage];
        List<byte[]> neighborEntries = [prevEntry];

        int rightFences = totalParentFences - 2;
        uint prevOfChain = targetLeafPage;
        uint curLeaf = nextLeafPage;
        for (int r = 0; r <= rightFences; r++)
        {
            byte[] rightEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(LaterDateOa + 10.0 + r), new RowId(60u + (uint)r, 0));
            neighborEntries.Add(rightEntry);
            uint nextOfChain = r < rightFences ? 103u + (uint)r : 0u;
            byte[] leafRaw = new byte[PageSize];
            IndexPages.InitializeLeaf(leafRaw, tdefPage, D);
            IndexPages.SetPeers(leafRaw, prevOfChain, nextOfChain, D);
            Assert.True(IndexPages.TryWriteEntries(leafRaw, [rightEntry], 0, D, out _));
            file.SetPage(curLeaf, leafRaw);
            if (r < rightFences)
            {
                rootFences.Add(IndexPages.InteriorEntry(rightEntry, curLeaf));
                prevOfChain = curLeaf;
                curLeaf = nextOfChain;
                idxOwnedPages.Add(curLeaf);
            }
        }
        byte[] rootBytes = new byte[PageSize];
        IndexPages.InitializeLeaf(rootBytes, tdefPage, D);
        Assert.True(IndexPages.TryMakeInterior(rootBytes, rootFences, curLeaf, 1, D, out string? rErr), rErr);
        file.SetPage(idxRootPage, rootBytes);

        const uint dataBmpPage = 45u;
        const uint idxBmpPage = 46u;
        file.SetPage(dataBmpPage, BuildBitmapPage(0, [60u]));
        file.SetPage(idxBmpPage, BuildBitmapPage(0, idxOwnedPages));
        file.SetPage(mapPage, BuildDataPage(0,
        [
            BuildReferenceMapDecl(17, [(0, dataBmpPage)]),
            BuildInlineMapDecl(60u, [60u]),
            BuildReferenceMapDecl(17, [(0, idxBmpPage)]),
        ]));

        var cache = new PageCache(file, file.Incarnation, PageSize, 512);
        var source = new PageSource(cache);
        TableDefSegmentView segs = TableDefSegmentView.Open(tdefPage, p => source.Pin(p).Pin?.Memory, D, 64, out _)!;
        TableDefinition table = TableDefDecoder.Decode(segs, tdefPage, D, out _)!;

        return new DateIndexHarness
        {
            File = file,
            Cache = cache,
            Table = table,
            PhysicalIndex = table.PhysicalIndexes[0],
            TargetLeafPage = targetLeafPage,
            MapPage = mapPage,
            FreeDataPage = 60u,
            LowFreeDataPage = 60u,
            MidHoleDataPage = 60u,
            MidHoleSlot = 0,
            FollowUpDataPage = 60u,
            InitialLeafEntries = [targetLeafAnchorEntry],
            InitialLeafPrefix = 0,
            AllInitialEntries = neighborEntries,
            NeighborEntries = neighborEntries,
            InitialLeafCount = 3 + rightFences,
            UpdatableRow = default,
            UpdatableRowInitialEntry = [],
            MaxPages = LargeFileMode.StandardMaxPages,
            ExtentPages = extentPages,
        };
    }

    private static DateIndexHarness CreateLargeFileDateHarness(
        uint leafPageNumber,
        uint denseDataBasePage,
        bool nonRootLeaf,
        uint extentPages)
    {
        const uint tdefPage = 42u;
        const uint mapPage = 43u;
        const uint lowFreeDataPage = 0x000040u; // page 64 (< denseDataBasePage)
        const uint freeDataPage = 0x000041u;    // page 65
        const uint followUpDataPage = 0x000042u; // page 66
        const uint updatableDataPage = 0x000043u; // page 67 (holds existing row for .Update reproduction)
        uint idxRootPage = nonRootLeaf ? 44u : leafPageNumber;
        uint prevLeafPage = leafPageNumber - 1u;
        uint nextLeafPage = leafPageNumber + 1u;
        uint midHolePage = denseDataBasePage + 128u;
        const byte midHoleSlot = 0;

        int highBlock = (int)(leafPageNumber / PerBitmap);
        int allocBlock = (int)(extentPages / PerBitmap);
        int ptrCount = Math.Max(17, Math.Max(highBlock, allocBlock) + 2);

        var file = new SparseVirtualDatabaseFile(extentPages, PageSize);
        file.SetPage(0, BuildAce2016Header(sealedLarge: true));

        // Page 1 GlobalFreeMap: Type 0x01 covering up to allocBlock with free pages at [extentPages .. extentPages + 256).
        const uint globalFullBmp = 2u;
        const uint globalAllocBmp = 3u;
        file.SetPage(globalFullBmp, BuildBitmapPage(0, []));
        List<uint> freePages = [];
        for (uint p = extentPages; p < extentPages + 256u; p++) freePages.Add(p);
        file.SetPage(globalAllocBmp, BuildBitmapPage(allocBlock, freePages));
        var globalPairs = new List<(int, uint)>(ptrCount);
        for (int b = 0; b < ptrCount; b++)
        {
            globalPairs.Add((b, b == allocBlock ? globalAllocBmp : globalFullBmp));
        }
        file.SetPage(1, BuildDataPage(0, [BuildReferenceMapDecl(ptrCount, globalPairs), BuildInlineMapDecl(0, [])]));

        var columns = new List<ColumnSpec>
        {
            new("ID", NativeTypes.Long, 0, 0, 0, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 0, Length: 4),
            new("D", NativeTypes.DateTime, 1, 1, 1, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 4, Length: 8),
        };
        var physIdx = new PhysicalIndexSpec(
            [new IndexColumn(1, Ascending: true, Flags: 0x01)],
            new RowLocator(mapPage, 2),
            idxRootPage,
            Flags: 0x00,
            EntryCount: 1802,
            UniqueEntryCount: 1);
        var logIdx = new LogicalIndexSpec("Date", 0, 0, IndexType: 0);
        var tdefSpec = new TableDefSpec(0x4E, 1802, 0, 2, 0, new RowLocator(mapPage, 0), new RowLocator(mapPage, 1), columns, [physIdx], [logIdx], []);
        byte[] tdefBytes = new byte[PageSize];
        TableDefEncoder.Encode(tdefBytes, tdefSpec, D);
        file.SetPage(tdefPage, tdefBytes);

        // Build 1,802 Date entries sharing 11-byte prefix (9B Date + top 2 bytes of denseDataBasePage).
        byte[] baseDateKey = EncodeDateKey(BaseDateOa);
        List<byte[]> denseEntries = BuildDenseDateEntriesWithHole(baseDateKey, denseDataBasePage, count: 1802, holePage: midHolePage, holeSlot: midHoleSlot);
        Assert.Equal(1802, denseEntries.Count);
        Assert.Equal(3615, PayloadBytes(denseEntries, 11));

        // Populate data pages.
        foreach (uint dp in new[] { lowFreeDataPage, freeDataPage, midHolePage, followUpDataPage })
        {
            file.SetPage(dp, BuildEmptyDataPage(tdefPage));
        }

        // Write an existing row on updatableDataPage slot 0 with date = EarlierDateOa - 365.0 so .Update moves it onto leafPageNumber!
        double oldRowDate = EarlierDateOa - 365.0;
        byte[] oldRowBytes = EncodeIdDateRow(1, oldRowDate);
        file.SetPage(updatableDataPage, BuildDataPage(tdefPage, [oldRowBytes]));
        var updatableRow = new RowId(updatableDataPage, 0);
        byte[] updatableEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(oldRowDate), updatableRow);

        var idxBlock0Pages = new List<uint>();
        var idxHighBlockPages = new List<uint>();
        void AddIdxPage(uint p)
        {
            if ((int)(p / PerBitmap) == 0) idxBlock0Pages.Add(p);
            else idxHighBlockPages.Add(p);
        }

        AddIdxPage(idxRootPage);
        var allInitial = new List<byte[]>();
        var neighborEntries = new List<byte[]>();
        int initialLeafCount;

        if (!nonRootLeaf)
        {
            byte[] leafBytes = new byte[PageSize];
            IndexPages.InitializeLeaf(leafBytes, tdefPage, D);
            Assert.True(IndexPages.TryWriteEntries(leafBytes, denseEntries, 11, D, out string? wErr), wErr);
            file.SetPage(idxRootPage, leafBytes);
            allInitial.AddRange(denseEntries);
            initialLeafCount = 1;
        }
        else
        {
            byte[] prevAnchorEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(oldRowDate - 10.0), new RowId(55u, 0));
            byte[] staleUpperFence = IndexEntryInsert.EncodeEntry(EncodeDateKey(BaseDateOa + 2.0), new RowId(denseDataBasePage + 0xFFu, 0xFF));
            byte[] nextEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(LaterDateOa), new RowId(56u, 0));

            byte[] prevLeaf = new byte[PageSize];
            IndexPages.InitializeLeaf(prevLeaf, tdefPage, D);
            IndexPages.SetPeers(prevLeaf, 0, leafPageNumber, D);
            Assert.True(IndexPages.TryWriteEntries(prevLeaf, [prevAnchorEntry, updatableEntry], 0, D, out _));
            file.SetPage(prevLeafPage, prevLeaf);

            byte[] targetLeaf = new byte[PageSize];
            IndexPages.InitializeLeaf(targetLeaf, tdefPage, D);
            IndexPages.SetPeers(targetLeaf, prevLeafPage, nextLeafPage, D);
            Assert.True(IndexPages.TryWriteEntries(targetLeaf, denseEntries, 11, D, out _));
            file.SetPage(leafPageNumber, targetLeaf);

            byte[] nextLeaf = new byte[PageSize];
            IndexPages.InitializeLeaf(nextLeaf, tdefPage, D);
            IndexPages.SetPeers(nextLeaf, leafPageNumber, 0, D);
            Assert.True(IndexPages.TryWriteEntries(nextLeaf, [nextEntry], 0, D, out _));
            file.SetPage(nextLeafPage, nextLeaf);

            byte[] rootBytes = new byte[PageSize];
            IndexPages.InitializeLeaf(rootBytes, tdefPage, D);
            Assert.True(IndexPages.TryMakeInterior(
                rootBytes,
                [IndexPages.InteriorEntry(updatableEntry, prevLeafPage), IndexPages.InteriorEntry(staleUpperFence, leafPageNumber)],
                nextLeafPage,
                1,
                D,
                out string? rErr), rErr);
            file.SetPage(idxRootPage, rootBytes);

            AddIdxPage(prevLeafPage);
            AddIdxPage(leafPageNumber);
            AddIdxPage(nextLeafPage);
            neighborEntries.Add(prevAnchorEntry);
            neighborEntries.Add(updatableEntry);
            neighborEntries.Add(nextEntry);
            allInitial.AddRange(denseEntries);
            allInitial.AddRange(neighborEntries);
            allInitial.Sort((a, b) => IndexKeys.Compare(a, b));
            initialLeafCount = 3;
        }

        // Dedicated UsageMap pages so large Type 0x01 reference maps (> 17 ptrs) never overflow mapPage (D-LARGE-5).
        const uint dataBmp0 = 45u;
        const uint dataBmpHigh = 46u;
        const uint idxBmp0 = 47u;
        const uint idxBmpHigh = 48u;
        const uint dedicatedIdxMapPage = 49u;
        int dataHighBlock = (int)(denseDataBasePage / PerBitmap);

        file.SetPage(dataBmp0, BuildBitmapPage(0, [lowFreeDataPage, freeDataPage, followUpDataPage, updatableDataPage]));
        List<uint> highDataPages = [];
        for (uint p = denseDataBasePage; p < denseDataBasePage + 256u; p++) highDataPages.Add(p);
        file.SetPage(dataBmpHigh, BuildBitmapPage(dataHighBlock, highDataPages));

        file.SetPage(idxBmp0, BuildBitmapPage(0, idxBlock0Pages));
        file.SetPage(idxBmpHigh, BuildBitmapPage(highBlock, idxHighBlockPages));

        List<(int, uint)> dataMapPairs = dataHighBlock == 0
            ? [(0, dataBmp0)]
            : [(0, dataBmp0), (dataHighBlock, dataBmpHigh)];
        List<(int, uint)> idxMapPairs = highBlock == 0
            ? [(0, idxBmp0)]
            : [(0, idxBmp0), (highBlock, idxBmpHigh)];

        byte[] dataOwnedDecl = BuildReferenceMapDecl(ptrCount, dataMapPairs);
        byte[] freeDecl = BuildInlineMapDecl(freeDataPage, [freeDataPage]);
        byte[] idxOwnedDecl = BuildReferenceMapDecl(ptrCount, idxMapPairs);

        // If dataOwnedDecl + idxOwnedDecl fit on mapPage (<= 3,800 B), keep them together; otherwise put idxOwnedDecl on dedicatedIdxMapPage.
        if (dataOwnedDecl.Length + freeDecl.Length + idxOwnedDecl.Length <= 3800)
        {
            file.SetPage(mapPage, BuildDataPage(0, [dataOwnedDecl, freeDecl, idxOwnedDecl]));
        }
        else
        {
            file.SetPage(mapPage, BuildDataPage(0, [dataOwnedDecl, freeDecl]));
            file.SetPage(dedicatedIdxMapPage, BuildDataPage(0, [idxOwnedDecl]));
            physIdx = physIdx with { OwnedMap = new RowLocator(dedicatedIdxMapPage, 0) };
            tdefSpec = tdefSpec with { PhysicalIndexes = [physIdx] };
            Array.Clear(tdefBytes);
            TableDefEncoder.Encode(tdefBytes, tdefSpec, D);
            file.SetPage(tdefPage, tdefBytes);
        }

        var cache = new PageCache(file, file.Incarnation, PageSize, 512);
        var source = new PageSource(cache);
        TableDefSegmentView segs = TableDefSegmentView.Open(tdefPage, p => source.Pin(p).Pin?.Memory, D, 64, out _)!;
        TableDefinition table = TableDefDecoder.Decode(segs, tdefPage, D, out _)!;

        return new DateIndexHarness
        {
            File = file,
            Cache = cache,
            Table = table,
            PhysicalIndex = table.PhysicalIndexes[0],
            TargetLeafPage = leafPageNumber,
            MapPage = mapPage,
            FreeDataPage = freeDataPage,
            LowFreeDataPage = lowFreeDataPage,
            MidHoleDataPage = midHolePage,
            MidHoleSlot = midHoleSlot,
            FollowUpDataPage = followUpDataPage,
            InitialLeafEntries = denseEntries,
            InitialLeafPrefix = 11,
            AllInitialEntries = allInitial,
            NeighborEntries = neighborEntries,
            InitialLeafCount = initialLeafCount,
            UpdatableRow = updatableRow,
            UpdatableRowInitialEntry = updatableEntry,
            MaxPages = LargeFileMode.LargeFileMaxPages,
            ExtentPages = extentPages,
        };
    }

    private static TextIndexHarness CreateStrictPrefixTextHarness(
        out string insertText,
        out byte[] expectedInsertedEntry,
        out uint targetDataPage)
    {
        const uint tdefPage = 42u;
        const uint mapPage = 43u;
        const uint idxRootPage = 44u;
        const uint prevLeafPage = 100u;
        const uint targetLeafPage = 101u;
        const uint nextLeafPage = 102u;
        const uint freeDataPage = 60u;
        const uint extentPages = 400u;

        var file = new SparseVirtualDatabaseFile(extentPages, PageSize);
        file.SetPage(0, BuildAce2016Header(sealedLarge: false));
        List<uint> freeGlobal = [];
        for (uint p = extentPages; p < 2048; p++) freeGlobal.Add(p);
        file.SetPage(1, BuildDataPage(0, [MapDeclaration.EncodeInline(0, freeGlobal.ToArray(), D, bitmapBytes: 256), BuildInlineMapDecl(0, [])]));

        var columns = new List<ColumnSpec>
        {
            new("ID", NativeTypes.Long, 0, 0, 0, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 0, Length: 4),
            new("T", NativeTypes.Text, 1, 0, 1, TypeInfo: TextSortOrder.GeneralIdentifier, Flags: 0x00, ExtendedFlags: 0x00, FixedOffset: 0, Length: 40),
        };
        var physIdx = new PhysicalIndexSpec(
            [new IndexColumn(1, Ascending: true, Flags: 0x01)],
            new RowLocator(mapPage, 2),
            idxRootPage,
            Flags: 0x00,
            EntryCount: 1804,
            UniqueEntryCount: 4);
        var logIdx = new LogicalIndexSpec("IX_T", 0, 0, IndexType: 0);
        var tdefSpec = new TableDefSpec(0x4E, 1804, 0, 2, 1, new RowLocator(mapPage, 0), new RowLocator(mapPage, 1), columns, [physIdx], [logIdx], []);
        byte[] tdefBytes = new byte[PageSize];
        TableDefEncoder.Encode(tdefBytes, tdefSpec, D);
        file.SetPage(tdefPage, tdefBytes);

        // Decode TableDefinition to get the exact FieldKeyCodec for column "T".
        file.SetPage(freeDataPage, BuildEmptyDataPage(tdefPage));
        var tempCache = new PageCache(file, file.Incarnation, PageSize, 64);
        var tempSource = new PageSource(tempCache);
        TableDefSegmentView tempSegs = TableDefSegmentView.Open(tdefPage, p => tempSource.Pin(p).Pin?.Memory, D, 64, out _)!;
        TableDefinition tempTable = TableDefDecoder.Decode(tempSegs, tdefPage, D, out _)!;
        FieldKeyCodec textCodec = IndexKeys.CodecFor(tempTable.Columns[1], out _, ascending: true)!.Value;

        insertText = "MMMM";
        Span<byte> keyScratch = stackalloc byte[128];
        Assert.True(IndexKeys.TryWriteField(keyScratch, textCodec, ascending: true, KeyValue.OfText(insertText.AsMemory()), out int insertKeyLen));
        byte[] actualUncoveredEnd = IndexEntryInsert.EncodeEntry(keyScratch[..insertKeyLen].ToArray(), new RowId(freeDataPage, 0));
        expectedInsertedEntry = actualUncoveredEnd;

        Assert.True(IndexKeys.TryWriteField(keyScratch, textCodec, ascending: true, KeyValue.OfText("AAA".AsMemory()), out int prevKeyLen));
        byte[] prevEntry = IndexEntryInsert.EncodeEntry(keyScratch[..prevKeyLen].ToArray(), new RowId(55u, 0));

        Assert.True(IndexKeys.TryWriteField(keyScratch, textCodec, ascending: true, KeyValue.OfText("NNNN".AsMemory()), out int fenceKeyLen));
        byte[] upperFence = IndexEntryInsert.EncodeEntry(keyScratch[..fenceKeyLen].ToArray(), new RowId(56u, 0));

        Assert.True(IndexKeys.TryWriteField(keyScratch, textCodec, ascending: true, KeyValue.OfText("ZZZZ".AsMemory()), out int nextKeyLen));
        byte[] nextEntry = IndexEntryInsert.EncodeEntry(keyScratch[..nextKeyLen].ToArray(), new RowId(57u, 0));

        // Build 1,802 strict-prefix entries strictly between prevEntry ("AAA") and actualUncoveredEnd ("MMMM").
        byte midLeading = (byte)(prevEntry[1] + 1);
        List<byte[]> existing1802 = BuildStrictPrefixK3Entries(midLeading).GetRange(0, 1802);
        Assert.Equal(3612, PayloadBytes(existing1802, 10));

        Assert.True(IndexKeys.Compare(prevEntry, existing1802[0]) < 0);
        Assert.True(IndexKeys.Compare(existing1802[^1], actualUncoveredEnd) < 0);
        Assert.True(IndexKeys.Compare(actualUncoveredEnd, upperFence) < 0);
        Assert.True(IndexKeys.Compare(upperFence, nextEntry) < 0);

        byte[] prevLeaf = new byte[PageSize];
        IndexPages.InitializeLeaf(prevLeaf, tdefPage, D);
        IndexPages.SetPeers(prevLeaf, 0, targetLeafPage, D);
        Assert.True(IndexPages.TryWriteEntries(prevLeaf, [prevEntry], 0, D, out _));
        file.SetPage(prevLeafPage, prevLeaf);

        byte[] targetLeaf = new byte[PageSize];
        IndexPages.InitializeLeaf(targetLeaf, tdefPage, D);
        IndexPages.SetPeers(targetLeaf, prevLeafPage, nextLeafPage, D);
        Assert.True(IndexPages.TryWriteEntries(targetLeaf, existing1802, 10, D, out string? tErr), tErr);
        file.SetPage(targetLeafPage, targetLeaf);

        byte[] nextLeaf = new byte[PageSize];
        IndexPages.InitializeLeaf(nextLeaf, tdefPage, D);
        IndexPages.SetPeers(nextLeaf, targetLeafPage, 0, D);
        Assert.True(IndexPages.TryWriteEntries(nextLeaf, [nextEntry], 0, D, out _));
        file.SetPage(nextLeafPage, nextLeaf);

        byte[] rootBytes = new byte[PageSize];
        IndexPages.InitializeLeaf(rootBytes, tdefPage, D);
        Assert.True(IndexPages.TryMakeInterior(
            rootBytes,
            [IndexPages.InteriorEntry(prevEntry, prevLeafPage), IndexPages.InteriorEntry(upperFence, targetLeafPage)],
            nextLeafPage,
            1,
            D,
            out string? rErr), rErr);
        file.SetPage(idxRootPage, rootBytes);

        const uint dataBmp = 45u;
        const uint idxBmp = 46u;
        file.SetPage(dataBmp, BuildBitmapPage(0, [freeDataPage]));
        file.SetPage(idxBmp, BuildBitmapPage(0, [idxRootPage, prevLeafPage, targetLeafPage, nextLeafPage]));
        file.SetPage(mapPage, BuildDataPage(0,
        [
            BuildReferenceMapDecl(17, [(0, dataBmp)]),
            BuildInlineMapDecl(freeDataPage, [freeDataPage]),
            BuildReferenceMapDecl(17, [(0, idxBmp)]),
        ]));

        var cache = new PageCache(file, file.Incarnation, PageSize, 512);
        var source = new PageSource(cache);
        TableDefSegmentView segs = TableDefSegmentView.Open(tdefPage, p => source.Pin(p).Pin?.Memory, D, 64, out _)!;
        TableDefinition table = TableDefDecoder.Decode(segs, tdefPage, D, out _)!;

        List<byte[]> allInitial = [prevEntry, .. existing1802, nextEntry];
        allInitial.Sort((a, b) => IndexKeys.Compare(a, b));
        targetDataPage = freeDataPage;

        // Replace uncoveredEnd content in-place? No, return expected entry from InsertTextRowAndPublish.
        // Verify strict-prefix + actualUncoveredEnd actually forces K = 3!
        List<byte[]> probeAll = [.. existing1802, actualUncoveredEnd];
        Assert.False(SameWidthWriter.TryPickLeafSplit(probeAll, D.IndexPage.EntryAreaBytes, D.IndexPage.LeafTrailerBytes, out _, out _, out _));
        Assert.True(SameWidthWriter.TryPartitionLeafEntries(probeAll, D.IndexPage.EntryAreaBytes, D.IndexPage.LeafTrailerBytes, out List<SameWidthWriter.LeafPartition> p3));
        Assert.Equal(3, p3.Count);

        return new TextIndexHarness
        {
            File = file,
            Cache = cache,
            Table = table,
            PhysicalIndex = table.PhysicalIndexes[0],
            MapPage = mapPage,
            AllInitialEntries = allInitial,
            ExtentPages = extentPages,
        };
    }

    // -------------------------------------------------------------------------
    // RowWriter execution helpers
    // -------------------------------------------------------------------------

    private static byte[] InsertRowAndPublish(DateIndexHarness h, int id, double oaDate, out RowId placed)
    {
        using PrivateOverlay ov = h.Cache.CreateOverlay(LockerA);
        using MutationSemantics semantics = MutationSemantics.Compile("T", h.Table, properties: null, NoRules.Instance, D.IndexDescriptor);
        var writer = new SameWidthWriter(new TableFootprints(h.Cache, D, h.Table, h.ExtentPages));
        NativeValue[] values =
        [
            new NativeValue(NativeKind.Long) { Integer = id },
            new NativeValue(NativeKind.DateTime) { Bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(oaDate)) },
        ];
        CompiledChange compiled = writer.CompileInsert(semantics, values, autoNumberFloor: null, seen: ov);
        Assert.True(compiled.Change is not null, $"CompileInsert failed: {compiled.NotWritten}");
        Assert.NotNull(compiled.Change.InsertedRow);
        placed = compiled.Change.InsertedRow.Value;

        ApplyAndPublish(h, ov, compiled.Change.Edits, h.ExtentPages);
        return IndexEntryInsert.EncodeEntry(EncodeDateKey(oaDate), placed);
    }

    private static byte[] UpdateRowDateAndPublish(DateIndexHarness h, RowId row, int id, double newOaDate)
    {
        using PrivateOverlay ov = h.Cache.CreateOverlay(LockerA);
        using MutationSemantics semantics = MutationSemantics.Compile("T", h.Table, properties: null, NoRules.Instance, D.IndexDescriptor);
        var writer = new SameWidthWriter(new TableFootprints(h.Cache, D, h.Table, h.ExtentPages));
        NativeValue[] values =
        [
            new NativeValue(NativeKind.Long) { Integer = id },
            new NativeValue(NativeKind.DateTime) { Bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(newOaDate)) },
        ];
        CompiledChange compiled = writer.Compile(semantics, row, values, seen: ov);
        Assert.True(compiled.Change is not null, $"Compile (Update) failed: {compiled.NotWritten}");

        ApplyAndPublish(h, ov, compiled.Change.Edits, h.ExtentPages);
        return IndexEntryInsert.EncodeEntry(EncodeDateKey(newOaDate), row);
    }

    private static byte[] InsertTextRowAndPublish(TextIndexHarness h, int id, string text)
    {
        using PrivateOverlay ov = h.Cache.CreateOverlay(LockerA);
        using MutationSemantics semantics = MutationSemantics.Compile("T", h.Table, properties: null, NoRules.Instance, D.IndexDescriptor);
        var writer = new SameWidthWriter(new TableFootprints(h.Cache, D, h.Table, h.ExtentPages));
        NativeValue[] values =
        [
            new NativeValue(NativeKind.Long) { Integer = id },
            new NativeValue(NativeKind.Text) { Text = text },
        ];
        CompiledChange compiled = writer.CompileInsert(semantics, values, autoNumberFloor: null, seen: ov);
        Assert.True(compiled.Change is not null, $"CompileInsert (Text) failed: {compiled.NotWritten}");
        Assert.NotNull(compiled.Change.InsertedRow);

        foreach (PageEdit pe in compiled.Change.Edits)
        {
            EditResult er = ov.Edit(pe.Page, pe.Delta);
            Assert.True(er.Succeeded, $"Overlay edit page {pe.Page} failed: {er.Failure} {er.Detail}");
        }
        PublicationOutcome pub = h.Cache.Publish(ov, h.File);
        Assert.True(pub.Succeeded, $"Publish failed: {pub.Failure}");
        h.ExtentPages = Math.Max(h.ExtentPages, h.File.GetExtent() / PageSize);

        FieldKeyCodec codec = IndexKeys.CodecFor(h.Table.Columns[1], out _, ascending: true)!.Value;
        Span<byte> buf = stackalloc byte[128];
        Assert.True(IndexKeys.TryWriteField(buf, codec, ascending: true, KeyValue.OfText(text.AsMemory()), out int kLen));
        return IndexEntryInsert.EncodeEntry(buf[..kLen].ToArray(), compiled.Change.InsertedRow.Value);
    }

    private static void ApplyAndPublish(DateIndexHarness h, PrivateOverlay ov, IReadOnlyList<PageEdit> edits, ulong newExtentPages)
    {
        foreach (PageEdit pe in edits)
        {
            EditResult er = ov.Edit(pe.Page, pe.Delta);
            Assert.True(er.Succeeded, $"Overlay edit page {pe.Page} failed: {er.Failure} {er.Detail}");
        }
        PublicationOutcome pub = h.Cache.Publish(ov, h.File);
        Assert.True(pub.Succeeded, $"Publish failed: {pub.Failure}");
        h.ExtentPages = Math.Max(h.ExtentPages, Math.Max(newExtentPages, h.File.GetExtent() / PageSize));
    }

    // -------------------------------------------------------------------------
    // Encoding & synthetic entry helpers
    // -------------------------------------------------------------------------

    private static byte[] EncodeDateKey(double oaDate)
    {
        Span<byte> buf = stackalloc byte[9];
        ulong bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(oaDate));
        Assert.True(IndexKeys.TryWriteField(buf, NativeTypes.DateTime, ascending: true, new KeyValue(KeyValueKind.FloatBits, Bits: bits), out int len));
        Assert.Equal(9, len);
        return buf.ToArray();
    }

    private static double DecodeDateKey(ReadOnlySpan<byte> key)
    {
        Assert.Equal(9, key.Length);
        Assert.Equal(0x7F, key[0]);
        ulong encoded = BinaryPrimitives.ReadUInt64BigEndian(key.Slice(1, 8));
        ulong bits = (encoded & 0x8000_0000_0000_0000ul) != 0
            ? encoded ^ 0x8000_0000_0000_0000ul
            : ~encoded;
        return BitConverter.Int64BitsToDouble(unchecked((long)bits));
    }

    private static List<byte[]> BuildDenseDateEntries(byte[] dateKey, uint basePage, int count)
    {
        var list = new List<byte[]>(count);
        uint page = basePage;
        int slot = 0;
        for (int i = 0; i < count; i++)
        {
            list.Add(IndexEntryInsert.EncodeEntry(dateKey, new RowId(page, (byte)slot)));
            slot++;
            if (slot >= 10)
            {
                slot = 0;
                page++;
            }
        }
        return list;
    }

    private static List<byte[]> BuildDenseDateEntriesWithHole(byte[] dateKey, uint basePage, int count, uint holePage, byte holeSlot)
    {
        var list = new List<byte[]>(count);
        uint page = basePage;
        int slot = 0;
        while (list.Count < count)
        {
            if (!(page == holePage && slot == holeSlot))
            {
                list.Add(IndexEntryInsert.EncodeEntry(dateKey, new RowId(page, (byte)slot)));
            }
            slot++;
            if (slot >= 10)
            {
                slot = 0;
                page++;
            }
        }
        return list;
    }

    private static List<byte[]> BuildStrictPrefixK3Entries(byte leadByte = 0x30)
    {
        // entries[0] (len 10): [0x7F, leadByte, 0x31, 0x32, 0x33, 0x34, 0x00, 0x02, 0x00, 0x00]
        // entries[1..1801] (len 12): entries[0] || [hi, lo] (strictly > entries[0], sharing 10-byte prefix -> 10 + 1801*2 = 3,612 B)
        // entries[1802] (len 10): uncovered entry starting with [0x7F, (byte)(leadByte + 0x15), ...] strictly > entries[1801]
        byte[] prefix10 = [0x7F, leadByte, 0x31, 0x32, 0x33, 0x34, 0x00, 0x02, 0x00, 0x00];
        var list = new List<byte[]>(1803) { prefix10 };
        for (int i = 0; i < 1801; i++)
        {
            byte[] e = new byte[12];
            prefix10.CopyTo(e, 0);
            e[10] = (byte)(i / 200);
            e[11] = (byte)(i % 200);
            list.Add(e);
        }
        byte[] uncovered = [0x7F, (byte)(leadByte + 0x15), 0x01, 0x02, 0x03, 0x04, 0x00, 0x00, 0x3C, 0x00];
        list.Add(uncovered);
        return list;
    }

    private static RowId ReadTrailerRowId(byte[] entry)
    {
        uint raw = BinaryPrimitives.ReadUInt32BigEndian(entry.AsSpan(entry.Length - 4, 4));
        return new RowId(raw >> 8, (byte)raw);
    }

    private static int PayloadBytes(IReadOnlyList<byte[]> entries, int prefixLength)
    {
        int used = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            used += i == 0 ? entries[i].Length : entries[i].Length - prefixLength;
        }
        return used;
    }

    private static List<byte[]> SortedWith(IReadOnlyList<byte[]> existing, byte[] added)
    {
        var list = new List<byte[]>(existing.Count + 1);
        list.AddRange(existing);
        list.Add(added);
        list.Sort((a, b) => IndexKeys.Compare(a, b));
        return list;
    }

    private static void AssertValidTwoWaySplit(IReadOnlyList<byte[]> all, int splitAt, int lp, int up, int area)
    {
        Assert.InRange(splitAt, 1, all.Count - 1);
        List<byte[]> lower = [.. all.Take(splitAt)];
        List<byte[]> upper = [.. all.Skip(splitAt)];
        if (lower.Count == 1) Assert.Equal(0, lp);
        if (upper.Count == 1) Assert.Equal(0, up);
        Assert.True(PayloadBytes(lower, lp) <= area);
        Assert.True(PayloadBytes(upper, up) <= area);
        byte[] dummy = new byte[PageSize];
        IndexPages.InitializeLeaf(dummy, 42, D);
        Assert.True(IndexPages.TryWriteEntries(dummy, lower, lp, D, out string? lErr), lErr);
        IndexPages.InitializeLeaf(dummy, 42, D);
        Assert.True(IndexPages.TryWriteEntries(dummy, upper, up, D, out string? uErr), uErr);
    }

    private static void AssertValidPartitions(IReadOnlyList<byte[]> all, IReadOnlyList<SameWidthWriter.LeafPartition> parts, int area)
    {
        Assert.True(parts.Count >= 2);
        int cursor = 0;
        byte[] dummy = new byte[PageSize];
        foreach (SameWidthWriter.LeafPartition p in parts)
        {
            Assert.Equal(cursor, p.Start);
            Assert.True(p.Count >= 1);
            if (p.Count == 1) Assert.Equal(0, p.PrefixLength);
            List<byte[]> slice = [.. all.Skip(p.Start).Take(p.Count)];
            Assert.True(PayloadBytes(slice, p.PrefixLength) <= area);
            IndexPages.InitializeLeaf(dummy, 42, D);
            Assert.True(IndexPages.TryWriteEntries(dummy, slice, p.PrefixLength, D, out string? err), err);
            cursor += p.Count;
        }
        Assert.Equal(all.Count, cursor);
    }

    private static byte[] EncodeIdDateRow(int id, double oaDate)
    {
        // Jet4/ACE fixed-only 2-column row: [colCount(2)] [ID(4)] [Date(8)] [varCount(2)=0] [nullMask(1)=0x03]
        byte[] row = new byte[17];
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(0, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(2, 4), id);
        BinaryPrimitives.WriteInt64LittleEndian(row.AsSpan(6, 8), BitConverter.DoubleToInt64Bits(oaDate));
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(14, 2), 0);
        row[16] = 0x03;
        return row;
    }

    private static byte[] BuildAce2016Header(bool sealedLarge)
    {
        byte[] page0 = new byte[PageSize];
        DatabaseHeaderEncoder.Encode(page0, FileFormat.Ace2016, GeneralLegacySort, 1252, 0UL, D, stackalloc byte[2]);
        if (sealedLarge)
        {
            byte[] decoded = HeaderMask.Decode(page0, D);
            byte cur = (byte)D.Header.Version.Read(decoded);
            D.Header.Version.Write(decoded, (ulong)(byte)(cur | LargeFileMode.LargeSealBit));
            HeaderMask.Encode(decoded, D).CopyTo(page0);
        }
        return page0;
    }

    private static byte[] BuildEmptyDataPage(uint owner)
    {
        byte[] page = new byte[PageSize];
        DataPages.Initialize(page, owner, D);
        return page;
    }

    private static byte[] BuildDataPage(uint owner, IReadOnlyList<byte[]> rows)
    {
        byte[] page = new byte[PageSize];
        DataPages.Initialize(page, owner, D);
        foreach (byte[] row in rows)
        {
            Assert.True(DataPages.TryAppendRow(page, row, D, out _, out string? err), err);
        }
        return page;
    }

    private static byte[] BuildInlineMapDecl(uint basePage, IReadOnlyList<uint> pages)
    {
        byte[] decl = new byte[69];
        decl[0] = 0x00;
        BinaryPrimitives.WriteUInt32LittleEndian(decl.AsSpan(1, 4), basePage);
        foreach (uint p in pages)
        {
            uint bit = p - basePage;
            decl[5 + (int)(bit / 8)] |= (byte)(1 << (int)(bit % 8));
        }
        return decl;
    }

    private static byte[] BuildReferenceMapDecl(int pointerCount, IReadOnlyList<(int Block, uint BmpPage)> entries)
    {
        byte[] decl = new byte[1 + (pointerCount * 4)];
        decl[0] = 0x01;
        foreach ((int block, uint bmpPage) in entries)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(decl.AsSpan(1 + (block * 4), 4), bmpPage);
        }
        return decl;
    }

    private static byte[] BuildBitmapPage(int blockIndex, IReadOnlyList<uint> setPages)
    {
        byte[] bmp = new byte[PageSize];
        bmp[0] = 0x05;
        bmp[1] = 0x01;
        long blockBase = (long)blockIndex * PerBitmap;
        foreach (uint p in setPages)
        {
            long within = p - blockBase;
            if (within >= 0 && within < PerBitmap)
            {
                bmp[4 + (int)(within / 8)] |= (byte)(1 << (int)(within % 8));
            }
        }
        return bmp;
    }

    private sealed class SparseVirtualDatabaseFile(ulong virtualExtentPages, int pageSize = 4096) : IPositionedFile, IPageSource
    {
        private readonly Dictionary<ulong, byte[]> _pages = [];
        private ulong _extent = virtualExtentPages * (ulong)pageSize;
        private ulong _requestSeq;

        public ulong Incarnation => 1;
        public FileIdentity Identity { get; } = new("VOL-226", "FILE-GQV4", "VirtualSparse");

        public void SetPage(ulong pageNumber, byte[] pageBytes)
        {
            _pages[pageNumber] = pageBytes.ToArray();
            ulong needed = (pageNumber + 1UL) * (ulong)pageSize;
            if (needed > _extent)
            {
                _extent = needed;
            }
        }

        public byte[] GetPageCopy(ulong pageNumber) =>
            _pages.TryGetValue(pageNumber, out byte[]? stored) ? stored.ToArray() : new byte[pageSize];

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            TransferReceipt r = ReadAt(image.Page.PageNumber * (ulong)pageSize, frame[..pageSize], unwanted);
            return r.Status == TransferStatus.Complete ? PageLoad.Complete : new PageLoad(false, "eof");
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong ps = (ulong)pageSize;
            ulong end = offset + (ulong)buffer.Length;
            ulong reqId = ++_requestSeq;
            if (offset >= _extent)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, end),
                    Status = TransferStatus.EndOfFile,
                    BackendReportedCount = 0,
                    ProvenPrefixBytes = 0,
                };
            }
            ulong readable = Math.Min((ulong)buffer.Length, _extent - offset);
            int copied = 0;
            while ((ulong)copied < readable)
            {
                ulong curOff = offset + (ulong)copied;
                ulong pg = curOff / ps;
                int inPage = (int)(curOff % ps);
                int chunk = (int)Math.Min((ulong)(pageSize - inPage), readable - (ulong)copied);
                if (_pages.TryGetValue(pg, out byte[]? data))
                {
                    data.AsSpan(inPage, chunk).CopyTo(buffer.Span.Slice(copied, chunk));
                }
                else
                {
                    buffer.Span.Slice(copied, chunk).Clear();
                }
                copied += chunk;
            }
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, end),
                Status = (ulong)copied == (ulong)buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
                BackendReportedCount = (ulong)copied,
                ProvenPrefixBytes = (ulong)copied,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong ps = (ulong)pageSize;
            ulong end = offset + (ulong)buffer.Length;
            ulong reqId = ++_requestSeq;
            int written = 0;
            while (written < buffer.Length)
            {
                ulong curOff = offset + (ulong)written;
                ulong pg = curOff / ps;
                int inPage = (int)(curOff % ps);
                int chunk = Math.Min(pageSize - inPage, buffer.Length - written);
                if (!_pages.TryGetValue(pg, out byte[]? data))
                {
                    data = new byte[pageSize];
                    _pages[pg] = data;
                }
                buffer.Span.Slice(written, chunk).CopyTo(data.AsSpan(inPage, chunk));
                written += chunk;
            }
            if (end > _extent)
            {
                _extent = end;
            }
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, end),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public FileOperationResult Flush() => new(true, null, "Flush");
        public ulong GetExtent() => _extent;

        public FileOperationResult SetExtent(ulong extent)
        {
            _extent = extent;
            return new FileOperationResult(true, null, "SetExtent");
        }

        public void Dispose() { }
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static readonly NoRules Instance = new();

        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // 8. Sealed r-q130-gqv4-prefix-leaf-split ACE 16 frozen-fixture replays
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("5db66da6dd52afdb9abe1b04ce488a59a5157a1dd4ecab698741398dedd7ff94", 1803, 2024, 1, 1, new[] { 278, 1525 }, new[] { 0, 11 }, new[] { 2, 555 })] // gqv4-date-prefix-leaf-split-start-accdb
    [InlineData("5cf93994e5ef29041924ef72249c905f34287fedc7e4075f750888994b686a8b", 1803, 2024, 1, 1, new[] { 278, 1525 }, new[] { 0, 11 }, new[] { 2, 555 })] // gqv4-date-prefix-leaf-split-start-mdb
    [InlineData("5db66da6dd52afdb9abe1b04ce488a59a5157a1dd4ecab698741398dedd7ff94", 1803, 2026, 1, 1, new[] { 1802, 1 }, new[] { 11, 0 }, new[] { 1, 3603 })] // gqv4-date-prefix-leaf-split-end-accdb
    [InlineData("5cf93994e5ef29041924ef72249c905f34287fedc7e4075f750888994b686a8b", 1803, 2026, 1, 1, new[] { 1802, 1 }, new[] { 11, 0 }, new[] { 1, 3603 })] // gqv4-date-prefix-leaf-split-end-mdb
    [InlineData("f8a7592610a14fc72902fd99c84ca2cacbac23579edf64b80d36917cd8ab3906", 4001, 2024, 1, 1, new[] { 1802, 278, 1525 }, new[] { 11, 0, 11 }, new[] { 1, 2, 555 })] // gqv4-date-prefix-leaf-split-middle-accdb
    [InlineData("c37ac97d68370a07ffa25f477f3056584d4175f3fa35c1306d94beaf906cd040", 4001, 2024, 1, 1, new[] { 1802, 278, 1525 }, new[] { 11, 0, 11 }, new[] { 1, 2, 555 })] // gqv4-date-prefix-leaf-split-middle-mdb
    [InlineData("134ea20e833d5a0bd34a6e00ff5961c553c6720a4ecfdf1b35b98762b07d93d3", 601, 2024, 1, 1, new[] { 278, 323 }, new[] { 0, 11 }, new[] { 2, 2959 })] // gqv4-date-prefix-leaf-split-nonfull-600-accdb
    public void RQ130_FrozenFixtures_DatePrefixLeafSplit_MatchesAce16Exact2LeafShape(
        string fixtureSha256,
        int insertId,
        int year,
        int month,
        int day,
        int[] expectedLeafCounts,
        int[] expectedLeafPrefixes,
        int[] expectedLeafFreeBytes)
    {
        // Replays all 7 sealed ACE 16 probe cases in evidence/r-q130-gqv4-prefix-leaf-split/:
        // gqv4-date-prefix-leaf-split-start-accdb, gqv4-date-prefix-leaf-split-start-mdb,
        // gqv4-date-prefix-leaf-split-end-accdb, gqv4-date-prefix-leaf-split-end-mdb,
        // gqv4-date-prefix-leaf-split-middle-accdb, gqv4-date-prefix-leaf-split-middle-mdb,
        // gqv4-date-prefix-leaf-split-nonfull-600-accdb (R-FMT-2 gqv4).
        byte[] raw = NativeFixtures.Read(fixtureSha256);
        ulong pageCount = (ulong)(raw.Length / PageSize);
        using var file = new SparseVirtualDatabaseFile(pageCount, PageSize);
        for (uint p = 0; p < pageCount; p++)
        {
            file.SetPage(p, raw[(int)(p * PageSize)..(int)((p + 1) * PageSize)]);
        }
        var cache = new PageCache(file, file.Incarnation, PageSize, 256);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, pageCount, out CatalogFailure? catErr)!;
        Assert.Null(catErr);
        CatalogEntry entry = catalog.LocalTables(D).Single(e => string.Equals(e.Name, "T", StringComparison.OrdinalIgnoreCase));
        TableDefinition table = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p =>
            {
                using PinLeaseResult lease = new PageSource(cache).PinLease(p);
                return lease.Succeeded ? lease.Bytes.ToArray() : (ReadOnlyMemory<byte>?)null;
            }, D, 8, out string? segErr)!,
            (uint)entry.Id,
            D,
            out string? tdefErr)!;
        Assert.Null(segErr);
        Assert.Null(tdefErr);

        LogicalIndex logicalIx = table.LogicalIndexes.Single(ix => string.Equals(ix.Name, "IX_D", StringComparison.OrdinalIgnoreCase));
        PhysicalIndex physical = table.PhysicalIndexes.Single(p => p.Number == logicalIx.PhysicalNumber);

        // Collect all initial leaf entries before the uncovered insert via IndexNavigator.
        var initialEntries = new List<byte[]>();
        var preNav = new IndexNavigator(new PageSource(cache), D, physical, table.FirstPage);
        IndexPosition? pos = preNav.First();
        Assert.Null(preNav.LastFailure);
        while (pos is { } cur)
        {
            initialEntries.Add(IndexEntryInsert.EncodeEntry(preNav.KeyBytes(cur)!, cur.Row));
            pos = preNav.Next(cur);
            Assert.Null(preNav.LastFailure);
        }

        double insertOa = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();
        NativeValue[] values =
        [
            new NativeValue(NativeKind.Long) { Integer = insertId },
            new NativeValue(NativeKind.DateTime) { Bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(insertOa)) },
        ];
        using PrivateOverlay ov = cache.CreateOverlay(LockerA);
        using MutationSemantics semantics = MutationSemantics.Compile("T", table, properties: null, NoRules.Instance, D.IndexDescriptor);
        var writer = new SameWidthWriter(new TableFootprints(cache, D, table, pageCount));
        CompiledChange compiled = writer.CompileInsert(semantics, values, autoNumberFloor: null, seen: ov);
        Assert.True(compiled.Change is not null, $"CompileInsert failed: {compiled.NotWritten}");
        Assert.NotNull(compiled.Change.InsertedRow);
        RowId placed = compiled.Change.InsertedRow.Value;

        foreach (PageEdit pe in compiled.Change.Edits)
        {
            EditResult er = ov.Edit(pe.Page, pe.Delta);
            Assert.True(er.Succeeded, $"Overlay edit page {pe.Page} failed: {er.Failure} {er.Detail}");
        }
        PublicationOutcome pub = cache.Publish(ov, file);
        Assert.True(pub.Succeeded, $"Publish failed: {pub.Failure}");

        byte[] insertedEntry = IndexEntryInsert.EncodeEntry(EncodeDateKey(insertOa), placed);
        List<byte[]> expected = SortedWith(initialEntries, insertedEntry);
        List<uint> leaves = AssertBTreeInvariants(cache, table, physical, expected);

        Assert.Equal(expectedLeafCounts.Length, leaves.Count);
        var source = new PageSource(cache);
        for (int i = 0; i < leaves.Count; i++)
        {
            using PinLeaseResult pin = source.PinLease(leaves[i]);
            Assert.True(pin.Succeeded);
            IndexPage leaf = IndexPages.Decode(pin.Bytes, D, out string? leafErr)!;
            Assert.Null(leafErr);
            Assert.True(leaf.IsLeaf);
            Assert.Equal(expectedLeafCounts[i], IndexPages.Entries(leaf).Length);
            Assert.Equal(expectedLeafPrefixes[i], leaf.PrefixLength);
            Assert.Equal(expectedLeafFreeBytes[i], leaf.FreeCount);
        }
    }
}
