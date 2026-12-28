using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Browser;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 123 Track 2 regression tests for <c>BUG-CRB-081</c>, <c>BUG-CRB-089</c>, and Wave 122 Track 2 follow-up:
/// <list type="bullet">
/// <item><see cref="PageAllocator"/> inline <c>_pendingPage1</c> coherence on <c>TryAllocateCore</c> and <c>Free</c>,
/// <c>_reservedBlockPages</c> preservation during promotion, and <c>targetBlock &gt; 0</c> explicit refusal.</item>
/// <item><see cref="IndexNavigator"/> &amp; <see cref="IndexRowSource"/> leaf validation (<c>IsLeaf</c> and
/// <see cref="PhysicalIndex.OwnedMap"/>) across <c>SplitRoot</c>, <c>UnlinkEmptyIndexLeaf</c>, and <c>soleChild</c> collapse.</item>
/// <item><see cref="SameWidthWriter.CompileDelete"/> <c>ReleasedAtClose</c> lock footprint, redundant <c>soleChild</c>
/// peer <see cref="BytePatch"/> stripping, and non-root interior single-child underflow refusal.</item>
/// <item><see cref="TableCursor.Read(string)"/> and <see cref="BrowserTableCursor"/> / <see cref="BrowserPopulationCursor"/>
/// case-insensitive field lookup.</item>
/// <item><see cref="AssignmentConversion"/> safe <see cref="OwnedVariant.TryReadDecimal"/> and
/// <see cref="SafeArrays.TryGetShape"/> migration for malformed <c>VT_DECIMAL</c> and 0-dimension SAFEARRAYs.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave123IsamAllocatorBTreeCursorTests
{
    private const int PageSize = 4096;
    private const string EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly LockerId LockerA = new(201);

    // -------------------------------------------------------------------------
    // Bundle 1 Items 1 & 2: PageAllocator inline _pendingPage1, _reservedBlockPages, targetBlock > 0 (BUG-CRB-081)
    // -------------------------------------------------------------------------

    [Fact]
    public void PageAllocator_inline_pendingPage1_stays_coherent_across_Free_TryAllocate_and_Promote()
    {
        // Build a 48-page database with inline Page 1 covering pages 0..47 (6 bytes):
        // pages 0..15 allocated (0x00, 0x00), pages 16..47 free (0xFF, 0xFF, 0xFF, 0xFF).
        byte[] image = BuildBaseDatabaseImage(pageCount: 48);
        byte[] inlineDecl = new byte[D.Map.InlineBitmapOffset + 6];
        D.Map.Type.Write(inlineDecl, 0);
        D.Map.InlineBase.Write(inlineDecl, 0);
        inlineDecl[D.Map.InlineBitmapOffset + 0] = 0x00;
        inlineDecl[D.Map.InlineBitmapOffset + 1] = 0x00;
        inlineDecl[D.Map.InlineBitmapOffset + 2] = 0xFF;
        inlineDecl[D.Map.InlineBitmapOffset + 3] = 0xFF;
        inlineDecl[D.Map.InlineBitmapOffset + 4] = 0xFF;
        inlineDecl[D.Map.InlineBitmapOffset + 5] = 0xFF;
        WriteMinimalDataPage(image.AsSpan(1 * PageSize, PageSize), owner: 0, inlineDecl);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 48, (ulong)image.Length), file.Incarnation, PageSize, 32);
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);

        // 1. TryAllocateNextExtent allocates page 16, reserves 17..47, and caches _pendingPage1.
        var allocator = new PageAllocator(cache, D, extentPages: 16);
        var edits = new List<PageEdit>();
        Assert.True(allocator.TryAllocateNextExtent(overlay, edits, out uint p16, out string? extErr), extErr);
        Assert.Equal(16u, p16);
        ApplyEdits(overlay, edits);
        edits.Clear();

        // 1b. CanFree validates allocated interior page 12 without mutating _pendingPage1.
        Assert.True(allocator.CanFree(overlay, 12, out string? canFreeErr), canFreeErr);
        Assert.True(allocator.CanFree(overlay, 12, out _)); // still allocated in _pendingPage1!

        // 2. Free interior page 10 while _pendingPage1 is non-null: must set bit 10 in _pendingPage1!
        PageEdit? free10 = allocator.Free(overlay, 10, out string? freeErr);
        Assert.Null(freeErr);
        Assert.NotNull(free10);
        Assert.True(overlay.Edit(free10!.Value.Page, free10.Value.Delta).Succeeded);

        // Second immediate Free(10) must observe bit 10 == 1 in _pendingPage1 and reject double-free.
        Assert.Null(allocator.Free(overlay, 10, out string? doubleFreeErr));
        Assert.Contains("already free", doubleFreeErr, StringComparison.OrdinalIgnoreCase);

        // 3. Inline TryAllocate must reuse interior hole 10 (from coherent _pendingPage1) AND clear bit 10 in _pendingPage1!
        Assert.True(allocator.TryAllocate(overlay, edits, out uint reused10, out string? reuseErr), reuseErr);
        Assert.Equal(10u, reused10);
        ApplyEdits(overlay, edits);
        edits.Clear();

        // 4. Now Free interior page 11 and promote inline->reference with skipFirstFree=true so page 11 stays free in _pendingPage1:
        //    the promoted 0x05 bitmap must carry bit 11 == 1 (free) and bit 10 == 0 (allocated, NOT stale 1!).
        PageEdit? free11 = allocator.Free(overlay, 11, out string? free11Err);
        Assert.Null(free11Err);
        Assert.NotNull(free11);
        Assert.True(overlay.Edit(free11!.Value.Page, free11.Value.Delta).Succeeded);

        Assert.True(allocator.TryAllocate(overlay, edits, out uint promotedPage, out string? promoErr, skipFirstFree: true), promoErr);
        Assert.True(allocator.PromotedOrExtendedGlobalMap);
        Assert.Equal(48u, promotedPage);

        PageEdit bmpEdit = Assert.Single(edits, e => e.Page == 49u);
        byte[] bmpBytes = new byte[PageSize];
        bmpEdit.Delta.Apply(bmpBytes);
        Assert.Equal(0x05, bmpBytes[0]);
        Assert.False(IsBitmapBitSet(bmpBytes, 10), "Reallocated page 10 must be marked allocated (0) in promoted 0x05 bitmap.");
        Assert.True(IsBitmapBitSet(bmpBytes, 11), "Freed interior hole 11 must be preserved as free (1) in promoted 0x05 bitmap.");
        Assert.False(IsBitmapBitSet(bmpBytes, 16), "Extent-allocated page 16 must stay allocated (0).");
        Assert.False(IsBitmapBitSet(bmpBytes, 17), "Reserved extent page 17 must stay reserved/allocated (0).");
    }

    [Fact]
    public void PageAllocator_TryPromoteInlineToReference_preserves_reservedBlockPages_and_promotes_targetBlock_above_zero()
    {
        // Case A: skipFreePages (_reservedBlockPages) must NOT be re-marked free in the promoted 0x05 bitmap!
        {
            byte[] image = BuildBaseDatabaseImage(pageCount: 16);
            byte[] inlineDecl = new byte[D.Map.InlineBitmapOffset + 2]; // 16 bits covering pages 0..15
            D.Map.Type.Write(inlineDecl, 0);
            D.Map.InlineBase.Write(inlineDecl, 0);
            inlineDecl[D.Map.InlineBitmapOffset + 0] = 0x00;
            // Mark bit 14 free in Page 1, but pass page 14 in skipFreePages so TryAllocateCore skips it and promotes.
            inlineDecl[D.Map.InlineBitmapOffset + 1] = 1 << (14 - 8);
            WriteMinimalDataPage(image.AsSpan(1 * PageSize, PageSize), owner: 0, inlineDecl);

            using var file = new MemoryDatabaseFile(image, PageSize);
            var cache = new PageCache(new FilePageSource(file, PageSize, 16, (ulong)image.Length), file.Incarnation, PageSize, 16);
            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);

            var allocator = new PageAllocator(cache, D, extentPages: 16, sessionReservedPages: null, skipFreePages: [14u]);
            var edits = new List<PageEdit>();
            Assert.True(allocator.TryAllocate(overlay, edits, out uint allocPage, out string? err), err);
            Assert.True(allocator.PromotedOrExtendedGlobalMap);
            Assert.Equal(16u, allocPage);

            PageEdit bmpEdit = Assert.Single(edits, e => e.Page == 17u);
            byte[] bmpBytes = new byte[PageSize];
            bmpEdit.Delta.Apply(bmpBytes);
            Assert.False(IsBitmapBitSet(bmpBytes, 14), "Reserved skipFreePages page 14 must NOT be re-marked free in promoted 0x05 bitmap.");
            Assert.False(IsBitmapBitSet(bmpBytes, 16));
            Assert.False(IsBitmapBitSet(bmpBytes, 17));
            Assert.True(IsBitmapBitSet(bmpBytes, 18));
        }

        // Case B: allocPage >= perBitmap (targetBlock > 0) now promotes inline Page 1 to 69-byte Type 0x01
        // creating valid 0x05 bitmaps for BOTH block 0 and block 1 (evidence/r-q114-engine-edges/global-map-multiblock-promotion-accdb d1e84b9e43.a1.json).
        {
            uint perBitmap = (uint)((PageSize - D.Map.BitmapPageBodyOffset) * 8); // 32736
            byte[] image = BuildBaseDatabaseImage(pageCount: 16);
            byte[] inlineDecl = new byte[D.Map.InlineBitmapOffset + 2];
            D.Map.Type.Write(inlineDecl, 0);
            D.Map.InlineBase.Write(inlineDecl, 0);
            inlineDecl[D.Map.InlineBitmapOffset + 0] = 0x00;
            inlineDecl[D.Map.InlineBitmapOffset + 1] = 0x00;
            WriteMinimalDataPage(image.AsSpan(1 * PageSize, PageSize), owner: 0, inlineDecl);

            using var file = new MemoryDatabaseFile(image, PageSize);
            var cache = new PageCache(new FilePageSource(file, PageSize, 16, (ulong)image.Length), file.Incarnation, PageSize, 16);
            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);

            var allocator = new PageAllocator(cache, D, extentPages: perBitmap);
            var edits = new List<PageEdit>();
            Assert.True(allocator.TryAllocate(overlay, edits, out uint allocPage, out string? err), err);
            Assert.Equal(perBitmap, allocPage);
            Assert.True(allocator.PromotedOrExtendedGlobalMap);
            Assert.Equal(perBitmap + 3UL, allocator.ExtentPages);

            PageEdit bmp0Edit = Assert.Single(edits, e => e.Page == perBitmap + 1);
            PageEdit bmp1Edit = Assert.Single(edits, e => e.Page == perBitmap + 2);
            byte[] bmp0 = new byte[PageSize];
            byte[] bmp1 = new byte[PageSize];
            bmp0Edit.Delta.Apply(bmp0);
            bmp1Edit.Delta.Apply(bmp1);
            Assert.Equal(0x05, bmp0[0]);
            Assert.Equal(0x05, bmp1[0]);
            Assert.False(IsBitmapBitSet(bmp0, 0));
            Assert.False(IsBitmapBitSet(bmp0, (int)perBitmap - 1));
            Assert.False(IsBitmapBitSet(bmp1, 0), "allocPage must be cleared in block 1 bitmap.");
            Assert.False(IsBitmapBitSet(bmp1, 1), "block 0 bitmap page must be cleared in block 1 bitmap.");
            Assert.False(IsBitmapBitSet(bmp1, 2), "block 1 bitmap page must be cleared in block 1 bitmap.");
            Assert.True(IsBitmapBitSet(bmp1, 3), "next page perBitmap+3 must be free in block 1 bitmap.");

            PageEdit page1Edit = Assert.Single(edits, e => e.Page == D.Map.GlobalMapPage);
            byte[] page1After = image.AsSpan(1 * PageSize, PageSize).ToArray();
            page1Edit.Delta.Apply(page1After);
            var slot0 = DataPages.CheckedSlot(page1After, D.Map.GlobalFreeSlot, D, out string? slotErr)!.Value;
            Assert.Null(slotErr);
            Assert.Equal(69, slot0.Length);
            MapDeclaration decl = MapDeclaration.Decode(page1After.AsSpan(slot0.Start, slot0.Length), D, out string? declErr)!;
            Assert.Null(declErr);
            Assert.False(decl.IsInline);
            Assert.Equal(perBitmap + 1, decl.BitmapPages[0]);
            Assert.Equal(perBitmap + 2, decl.BitmapPages[1]);
        }

        // Case C: TryAllocateNewBitmapBlock also preserves _reservedBlockPages (skipFreePages) in newly allocated block 1.
        {
            MapRules m = D.Map;
            uint perBitmap = (uint)((PageSize - m.BitmapPageBodyOffset) * 8); // 32736
            byte[] image = BuildBaseDatabaseImage(pageCount: 4);
            image[2 * PageSize] = 0x05;
            image[(2 * PageSize) + 1] = 0x01; // block 0 bitmap full (all 0)
            byte[] refDecl = new byte[m.ReferencePointersOffset + (17 * m.ReferencePointerBytes)];
            m.Type.Write(refDecl, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(m.ReferencePointersOffset, 4), 2u);
            WriteMinimalDataPage(image.AsSpan(1 * PageSize, PageSize), owner: 0, refDecl);

            using var file = new MemoryDatabaseFile(image, PageSize);
            var cache = new PageCache(new FilePageSource(file, PageSize, 4, (ulong)image.Length), file.Incarnation, PageSize, 16);
            using PrivateOverlay overlay = cache.CreateOverlay(LockerA);

            uint reservedInBlock1 = perBitmap + 5;
            var allocator = new PageAllocator(cache, D, extentPages: perBitmap, sessionReservedPages: null, skipFreePages: [reservedInBlock1]);
            var edits = new List<PageEdit>();
            Assert.True(allocator.TryAllocate(overlay, edits, out uint allocPage, out string? err), err);
            Assert.Equal(perBitmap, allocPage);
            PageEdit bmpEdit = Assert.Single(edits, e => e.Page == perBitmap + 1);
            byte[] bmpBytes = new byte[PageSize];
            bmpEdit.Delta.Apply(bmpBytes);
            Assert.False(IsBitmapBitSet(bmpBytes, 0));
            Assert.False(IsBitmapBitSet(bmpBytes, 1));
            Assert.True(IsBitmapBitSet(bmpBytes, 2));
            Assert.False(IsBitmapBitSet(bmpBytes, 5), "Reserved skipFreePages page in block 1 must stay cleared in new 0x05 bitmap.");
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 1: IndexNavigator & IndexRowSource coherence across SplitRoot, ghost leaf, soleChild collapse (BUG-CRB-089)
    // -------------------------------------------------------------------------

    [Fact]
    public void IndexNavigator_and_IndexRowSource_handle_SplitRoot_promotion_ghost_leaf_and_soleChild_collapse()
    {
        using var db = new TempTestDb();
        db.CreateTable(
            "T",
            [new NewField("id", NewFieldType.Long), new NewField("k", NewFieldType.Text, 200)],
            [new NewIndex("PK_T", ["id"], PrimaryKey: true)]);
        db.CreateIndex("T", new NewIndex("IX_K", ["k"], PrimaryKey: false));

        string KeyFor(int bucket, int seq) => $"{bucket:D2}-{seq:D4}-" + new string((char)('a' + (bucket % 26)), 170);

        // 1. Insert 4 initial rows (fits inside single-leaf RootPage for IX_K).
        (EditFrame frame, TableCursor writerCursor, TableDefinition table) = db.OpenTable("T");
        using (frame)
        using (writerCursor)
        {
            for (int i = 0; i < 4; i++)
            {
                InsertRow(frame, table, id: i, k: KeyFor(10, i));
            }
        }
        db.SyncExtent();
        TableDefinition tInitial = db.LoadTable("T");
        PhysicalIndex ixK = tInitial.PhysicalOf(tInitial.FindIndex("IX_K")!)!;
        using (PagePin rootPin = db.Cache.Pin(ixK.RootPage).Pin!)
        {
            Assert.True(IndexPages.Decode(rootPin.Bytes, D, out _)!.IsLeaf, "IX_K root must start as a 0x04 leaf.");
        }

        // Open a reader navigator, IndexRowSource, and TableCursor BEFORE SplitRoot!
        var readerNav = new IndexNavigator(db.Cache, D, ixK, tInitial.FirstPage);
        IndexPosition posRow1OnRoot = readerNav.Next(readerNav.First()!.Value)!.Value;
        Assert.Equal(ixK.RootPage, posRow1OnRoot.Leaf);
        byte[] keyRow1 = readerNav.KeyBytes(posRow1OnRoot)!;

        var rowSource = new IndexRowSource(new IndexNavigator(db.Cache, D, ixK, tInitial.FirstPage));
        RowId firstRow = rowSource.Next(null)!.Value;
        RowId secondRow = rowSource.Next(firstRow)!.Value;
        Assert.Equal(posRow1OnRoot.Row, secondRow);

        using TableCursor readerCursor = TableCursor.Open(db.Cache, D, tInitial, db.Pages, 1, out _)!;
        Assert.Equal(IndexRefusal.None, readerCursor.SetIndex("IX_K"));
        Assert.Equal(MoveOutcome.Moved, readerCursor.MoveNext()); // standing on row 1 (cached leaf == RootPage)
        Assert.Equal(1, readerCursor.Read("id").Value.Integer);

        // 2. Insert enough wide keys to force SplitRoot on IX_K (RootPage 0x04 -> 0x03 interior with 2+ leaf children).
        (EditFrame growFrame, TableCursor growCursor, TableDefinition growTable) = db.OpenTable("T");
        const int totalRows = 30;
        using (growFrame)
        using (growCursor)
        {
            for (int i = 4; i < totalRows; i++)
            {
                int bucket = i < 15 ? 10 : 20;
                InsertRow(growFrame, growTable, id: i, k: KeyFor(bucket, i));
            }
        }
        db.SyncExtent();
        using (PagePin rootAfterSplit = db.Cache.Pin(ixK.RootPage).Pin!)
        {
            Assert.False(IndexPages.Decode(rootAfterSplit.Bytes, D, out _)!.IsLeaf, "IX_K root must now be a 0x03 interior page.");
        }

        // 2a. Direct leaf operations on the stale RootPage position MUST reject 0x03 interior with LastFailure!
        Assert.Null(readerNav.Next(posRow1OnRoot));
        Assert.NotNull(readerNav.LastFailure);
        Assert.Contains("interior page", readerNav.LastFailure!.Predicate, StringComparison.OrdinalIgnoreCase);
        Assert.Null(readerNav.Previous(posRow1OnRoot));
        Assert.NotNull(readerNav.LastFailure);
        Assert.Null(readerNav.AtOrAfter(posRow1OnRoot));
        Assert.NotNull(readerNav.LastFailure);
        Assert.Null(readerNav.BeforeDeleted(posRow1OnRoot));
        Assert.NotNull(readerNav.LastFailure);
        Assert.Null(readerNav.KeyBytes(posRow1OnRoot));
        Assert.NotNull(readerNav.LastFailure);
        Assert.False(readerNav.KeyEquals(posRow1OnRoot, keyRow1));
        Assert.NotNull(readerNav.LastFailure);

        // 2b. Revalidate / NextAfterMovedOrDeleted / PreviousBeforeMovedOrDeleted MUST fall back cleanly from RootPage!
        IndexPosition? revalidatedAfterSplit = readerNav.Revalidate(posRow1OnRoot);
        Assert.Null(readerNav.LastFailure);
        Assert.NotNull(revalidatedAfterSplit);
        Assert.NotEqual(ixK.RootPage, revalidatedAfterSplit!.Value.Leaf);
        Assert.Equal(posRow1OnRoot.Row, revalidatedAfterSplit.Value.Row);

        IndexPosition? nextAfterSplit = readerNav.NextAfterMovedOrDeleted(posRow1OnRoot, keyRow1);
        Assert.Null(readerNav.LastFailure);
        Assert.NotNull(nextAfterSplit);
        Assert.NotEqual(ixK.RootPage, nextAfterSplit!.Value.Leaf);

        IndexPosition? prevBeforeSplit = readerNav.PreviousBeforeMovedOrDeleted(posRow1OnRoot, keyRow1);
        Assert.Null(readerNav.LastFailure);
        Assert.NotNull(prevBeforeSplit);
        Assert.Equal(firstRow, prevBeforeSplit!.Value.Row);

        // 2c. IndexRowSource parked on old RootPage continues seamlessly across SplitRoot!
        RowId? thirdRow = rowSource.Next(secondRow);
        Assert.Null(rowSource.LastFailure);
        Assert.NotNull(thirdRow);
        Assert.Equal(nextAfterSplit.Value.Row, thirdRow!.Value);

        // 2d. TableCursor parked on old RootPage continues seamlessly across SplitRoot!
        Assert.Equal(MoveOutcome.Moved, readerCursor.MoveNext());
        Assert.Equal(2, readerCursor.Read("id").Value.Integer);

        // 3. Identify the leftmost and rightmost leaves and test ghost-leaf + soleChild collapse!
        IndexPosition firstPos = readerNav.First()!.Value;
        IndexPosition lastPos = readerNav.Last()!.Value;
        uint leftLeaf = firstPos.Leaf;
        uint rightLeaf = lastPos.Leaf;
        Assert.NotEqual(ixK.RootPage, leftLeaf);
        Assert.NotEqual(leftLeaf, rightLeaf);

        // Cache positions on BOTH leftLeaf (will become unlinked ghost leaf) and rightLeaf (will collapse into RootPage as soleChild).
        byte[] leftLastKey = [];
        IndexPosition? leftLastPos = null;
        var leftRows = new List<RowId>();
        for (IndexPosition? p = firstPos; p is { } cur && cur.Leaf == leftLeaf; p = readerNav.Next(cur))
        {
            leftRows.Add(cur.Row);
            leftLastPos = cur;
            leftLastKey = readerNav.KeyBytes(cur)!;
        }
        Assert.NotEmpty(leftRows);
        Assert.NotNull(leftLastPos);

        // Park a fresh IndexRowSource on leftLastPos BEFORE leftLeaf is unlinked and deleted!
        var ghostSource = new IndexRowSource(new IndexNavigator(db.Cache, D, ixK, tInitial.FirstPage));
        RowId? walked = null;
        foreach (RowId r in leftRows)
        {
            walked = ghostSource.Next(walked);
            Assert.Equal(r, walked);
        }

        byte[] rightKey = readerNav.KeyBytes(lastPos)!;

        Assert.True(readerNav.TryGetLeafCount(out int leafCountBeforeDrain));
        Assert.True(leafCountBeforeDrain >= 2);

        // Drain all leaves except rightLeaf so we exercise both unlinked ghost leaf and soleChild collapse (2 -> 1)!
        var rowsToDelete = new List<RowId>();
        for (IndexPosition? p = firstPos; p is { } cur && cur.Leaf != rightLeaf; p = readerNav.Next(cur))
        {
            rowsToDelete.Add(cur.Row);
        }
        Assert.NotEmpty(rowsToDelete);

        (EditFrame delFrame, TableCursor delCursor, TableDefinition _) = db.OpenTable("T");
        using (delFrame)
        using (delCursor)
        using (StatementScope stmt = db.Workspace.BeginStatement())
        {
            foreach (RowId row in rowsToDelete)
            {
                Assert.Null(delCursor.SetBookmark(TableBookmark.Encode(row)));
                UpdateOutcome delRes = delFrame.Delete();
                Assert.True(delRes.Succeeded, delRes.ToString());
            }
            ResolutionOutcome end = stmt.Complete();
            Assert.True(end.Succeeded, end.Detail);
        }
        db.SyncExtent();

        // After draining all other leaves, rightLeaf collapsed into RootPage as soleChild, so RootPage is a 0x04 leaf again,
        // and BOTH leftLeaf AND rightLeaf are removed from OwnedMap while their old 0x04 bytes remain on disk!
        using (PagePin rootAfterCollapse = db.Cache.Pin(ixK.RootPage).Pin!)
        {
            Assert.True(IndexPages.Decode(rootAfterCollapse.Bytes, D, out _)!.IsLeaf, "RootPage must collapse back to a 0x04 leaf.");
        }
        using (PagePin ghostPin = db.Cache.Pin(leftLeaf).Pin!)
        {
            Assert.True(IndexPages.Decode(ghostPin.Bytes, D, out _)!.IsLeaf, "Unlinked ghost leaf retains old 0x04 bytes until Close.");
        }
        using (PagePin solePin = db.Cache.Pin(rightLeaf).Pin!)
        {
            Assert.True(IndexPages.Decode(solePin.Bytes, D, out _)!.IsLeaf, "Collapsed soleChild retains old 0x04 bytes until Close.");
        }

        // 3a. Direct leaf operations on unlinked ghost leaf (leftLeaf) MUST fail "not in index owned map"!
        Assert.Null(readerNav.Next(leftLastPos!.Value));
        Assert.NotNull(readerNav.LastFailure);
        Assert.Contains("owned map", readerNav.LastFailure!.Predicate, StringComparison.OrdinalIgnoreCase);
        Assert.Null(readerNav.AtOrAfter(leftLastPos.Value));
        Assert.NotNull(readerNav.LastFailure);
        Assert.Null(readerNav.KeyBytes(leftLastPos.Value));
        Assert.NotNull(readerNav.LastFailure);

        // 3b. Revalidate on deleted ghost leaf returns null (no failure), and NextAfterMovedOrDeleted / IndexRowSource
        //     fall back cleanly from RootPage to the first surviving row on the collapsed RootPage!
        Assert.Null(readerNav.Revalidate(leftLastPos.Value));
        Assert.Null(readerNav.LastFailure);
        IndexPosition? nextAfterGhost = readerNav.NextAfterMovedOrDeleted(leftLastPos.Value, leftLastKey);
        Assert.Null(readerNav.LastFailure);
        Assert.NotNull(nextAfterGhost);
        Assert.Equal(ixK.RootPage, nextAfterGhost!.Value.Leaf);

        RowId? ghostNextRow = ghostSource.Next(leftLastPos.Value.Row);
        Assert.Null(ghostSource.LastFailure);
        Assert.Equal(nextAfterGhost.Value.Row, ghostNextRow);

        // 3c. Direct leaf operations on collapsed soleChild (rightLeaf) MUST fail "not in index owned map"!
        Assert.Null(readerNav.Next(lastPos));
        Assert.NotNull(readerNav.LastFailure);
        Assert.Contains("owned map", readerNav.LastFailure!.Predicate, StringComparison.OrdinalIgnoreCase);
        Assert.Null(readerNav.KeyBytes(lastPos));
        Assert.NotNull(readerNav.LastFailure);

        // 3d. Revalidate on collapsed soleChild MUST relocate the surviving row onto RootPage (NEVER keeping soleChild)!
        IndexPosition? relocated = readerNav.Revalidate(lastPos);
        Assert.Null(readerNav.LastFailure);
        Assert.NotNull(relocated);
        Assert.Equal(ixK.RootPage, relocated!.Value.Leaf);
        Assert.Equal(lastPos.Row, relocated.Value.Row);
        Assert.True(readerNav.KeyEquals(relocated.Value, rightKey));
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 2: RowWriter CompileDelete footprint + soleChild BytePatch strip + non-root single-child refusal (BUG-CRB-089)
    // -------------------------------------------------------------------------

    [Fact]
    public void RowWriter_CompileDelete_includes_releasedAtClose_in_footprint_and_strips_soleChild_peer_BytePatch()
    {
        using var db = new TempTestDb();
        db.CreateTable(
            "T",
            [new NewField("id", NewFieldType.Long), new NewField("k", NewFieldType.Text, 200)],
            [new NewIndex("PK_T", ["id"], PrimaryKey: true)]);
        db.CreateIndex("T", new NewIndex("IX_K", ["k"], PrimaryKey: false));

        string KeyFor(int bucket, int seq) => $"{bucket:D2}-{seq:D4}-" + new string('z', 170);

        // Insert enough rows so IX_K splits into a 2-leaf tree (Root -> [leftLeaf, rightLeaf]).
        (EditFrame insFrame, TableCursor insCursor, TableDefinition insTable) = db.OpenTable("T");
        using (insFrame)
        using (insCursor)
        {
            for (int i = 0; i < 22; i++)
            {
                InsertRow(insFrame, insTable, id: i, k: KeyFor(i < 11 ? 10 : 20, i));
            }
        }
        db.SyncExtent();

        TableDefinition table = db.LoadTable("T");
        PhysicalIndex ixK = table.PhysicalOf(table.FindIndex("IX_K")!)!;
        var nav = new IndexNavigator(db.Cache, D, ixK, table.FirstPage);
        Assert.True(nav.TryGetLeafCount(out int leafCount));
        Assert.Equal(2, leafCount);

        IndexPosition firstPos = nav.First()!.Value;
        IndexPosition lastPos = nav.Last()!.Value;
        uint leftLeaf = firstPos.Leaf;
        uint rightLeaf = lastPos.Leaf;
        Assert.NotEqual(leftLeaf, rightLeaf);

        // Collect all rows on leftLeaf and delete all EXCEPT the last row on leftLeaf.
        var leftRows = new List<RowId>();
        for (IndexPosition? p = firstPos; p is { } cur && cur.Leaf == leftLeaf; p = nav.Next(cur))
        {
            leftRows.Add(cur.Row);
        }
        Assert.True(leftRows.Count >= 2);

        (EditFrame delFrame, TableCursor delCursor, TableDefinition _) = db.OpenTable("T");
        using (delFrame)
        using (delCursor)
        using (StatementScope stmt = db.Workspace.BeginStatement())
        {
            for (int i = 0; i < leftRows.Count - 1; i++)
            {
                Assert.Null(delCursor.SetBookmark(TableBookmark.Encode(leftRows[i])));
                UpdateOutcome delRes = delFrame.Delete();
                Assert.True(delRes.Succeeded, delRes.ToString());
            }
            ResolutionOutcome end = stmt.Complete();
            Assert.True(end.Succeeded, end.Detail);
        }
        db.SyncExtent();

        // Now compile the delete of the LAST remaining row on leftLeaf directly via SameWidthWriter.CompileDelete!
        RowId lastLeftRow = leftRows[^1];
        TableDefinition reloaded = db.LoadTable("T");
        var footprints = new TableFootprints(db.Cache, D, reloaded, db.Pages);
        var writer = new SameWidthWriter(footprints);
        MutationSemantics sem = MutationSemantics.Compile("T", reloaded, null, NoRules.Instance, D.IndexDescriptor);
        CompiledChange compiled = writer.CompileDelete(sem, lastLeftRow);
        Assert.NotNull(compiled.Change);
        Assert.Null(compiled.NotWritten);
        PhysicalChange change = compiled.Change!;

        // 1. ReleasedAtClose must include BOTH leftLeaf (emptied) AND rightLeaf (collapsed soleChild)!
        Assert.Contains(leftLeaf, change.ReleasedAtClose);
        Assert.Contains(rightLeaf, change.ReleasedAtClose);

        // 2. Footprint must include LockResource(_, LockPurpose.IndexLeaf) for EVERY released index page (including soleChild rightLeaf)!
        Assert.Contains(new LockResource(leftLeaf, LockPurpose.IndexLeaf), change.Footprint);
        Assert.Contains(new LockResource(rightLeaf, LockPurpose.IndexLeaf), change.Footprint);

        // 3. Edits must NOT contain any redundant peer BytePatch (or any PageRole.Index edit) targeting collapsed soleChild rightLeaf!
        Assert.DoesNotContain(change.Edits, e => e.Page == rightLeaf && e.Role == PageRole.Index);
        Assert.Contains(change.Edits, e => e.Page == ixK.RootPage && e.Role == PageRole.Index);
    }

    [Fact]
    public void RowWriter_UnlinkEmptyIndexLeaf_retains_nonRoot_interior_singleChild_as_zero_fence_page()
    {
        // Construct a minimal valid 3-level B-tree:
        //   Root (page 10, 0x03 L2) -> [interiorA (page 11, 0x03 L1), interiorB (page 12, 0x03 L1)]
        //   interiorA (page 11, 0x03 L1) -> [leaf1 (page 13, 0x04, 1 entry: key 10), leaf2 (page 14, 0x04, 1 entry: key 20)]
        //   interiorB (page 12, 0x03 L1) -> [leaf3 (page 15, 0x04, 1 entry: key 30), leaf4 (page 16, 0x04, 1 entry: key 40)]
        // Deleting key 10 empties leaf1 and leaves non-root interiorA with childCount == 1:
        // per evidence/r-q114-engine-edges/index-interior-underflow-accdb (f9c896d211.a1.json),
        // CompileDelete retains non-root interiorA as a valid 0-fence L1 page pointing to sole child leaf2.
        const uint tdefPage = 4;
        const uint mapPage = 5;
        const uint dataPage = 6;
        const uint rootPage = 10;
        const uint interiorA = 11;
        const uint interiorB = 12;
        const uint leaf1 = 13;
        const uint leaf2 = 14;
        const uint leaf3 = 15;
        const uint leaf4 = 16;
        const int pageCount = 17;

        byte[] image = BuildBaseDatabaseImage(pageCount);
        var cols = new[] { new ColumnSpec("id", NativeTypes.Long, 0, 0, 0, 0, 1, 0, 0, 4) };
        var physSpec = new PhysicalIndexSpec(
            [new IndexColumn(0, Ascending: true, Flags: 0x01)],
            new RowLocator(mapPage, 2),
            rootPage,
            Flags: 0x01,
            EntryCount: 4,
            UniqueEntryCount: 4);
        var logSpec = new LogicalIndexSpec("PK_T", 0, 0, IndexType: 1);
        var tdefSpec = new TableDefSpec(
            0x4E,
            RowCount: 4,
            AutoNumber: 0,
            MaxColumns: 1,
            VariableColumns: 0,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns: cols,
            PhysicalIndexes: [physSpec],
            LogicalIndexes: [logSpec],
            LvalColumnMaps: []);
        TableDefEncoder.Encode(image.AsSpan((int)tdefPage * PageSize, PageSize), tdefSpec, D);

        // Map page: row 0 = table owned [6], row 1 = table free [6], row 2 = index owned [10..16].
        MapPages.Initialize(image.AsSpan((int)mapPage * PageSize, PageSize), [[dataPage], [dataPage], [rootPage, interiorA, interiorB, leaf1, leaf2, leaf3, leaf4]], D);

        // Data page 6: 4 single-Long rows (10, 20, 30, 40) at slots 0..3.
        WriteMinimalDataPage(
            image.AsSpan((int)dataPage * PageSize, PageSize),
            tdefPage,
            EncodeLongRow(10),
            EncodeLongRow(20),
            EncodeLongRow(30),
            EncodeLongRow(40));

        byte[] e10 = EncodeInt32LeafEntry(10, dataPage, 0);
        byte[] e20 = EncodeInt32LeafEntry(20, dataPage, 1);
        byte[] e30 = EncodeInt32LeafEntry(30, dataPage, 2);
        byte[] e40 = EncodeInt32LeafEntry(40, dataPage, 3);

        WriteLeaf(image.AsSpan((int)leaf1 * PageSize, PageSize), tdefPage, [e10], prev: 0, next: leaf2);
        WriteLeaf(image.AsSpan((int)leaf2 * PageSize, PageSize), tdefPage, [e20], prev: leaf1, next: leaf3);
        WriteLeaf(image.AsSpan((int)leaf3 * PageSize, PageSize), tdefPage, [e30], prev: leaf2, next: leaf4);
        WriteLeaf(image.AsSpan((int)leaf4 * PageSize, PageSize), tdefPage, [e40], prev: leaf3, next: 0);

        WriteInterior(image.AsSpan((int)interiorA * PageSize, PageSize), tdefPage, level: 1, [WithChild(e10, leaf1)], tail: leaf2, prev: 0, next: interiorB);
        WriteInterior(image.AsSpan((int)interiorB * PageSize, PageSize), tdefPage, level: 1, [WithChild(e30, leaf3)], tail: leaf4, prev: interiorA, next: 0);
        WriteInterior(image.AsSpan((int)rootPage * PageSize, PageSize), tdefPage, level: 2, [WithChild(e20, interiorA)], tail: interiorB, prev: 0, next: 0);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, pageCount, (ulong)image.Length), file.Incarnation, PageSize, 32);
        TableDefSegmentView view = TableDefSegmentView.Open(tdefPage, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 4, out _)!;
        TableDefinition table = TableDefDecoder.Decode(view, tdefPage, D, out _)!;

        var footprints = new TableFootprints(cache, D, table, pageCount);
        var writer = new SameWidthWriter(footprints);
        MutationSemantics sem = MutationSemantics.Compile("T", table, null, NoRules.Instance, D.IndexDescriptor);

        // Deleting key 10 empties leaf1 and leaves non-root interiorA with childCount == 1:
        // per evidence/r-q114-engine-edges/index-interior-underflow-accdb (f9c896d211.a1.json),
        // CompileDelete succeeds, writes interiorA as a valid 0-fence Level=1 interior (TailChild=leaf2),
        // unowns/releases leaf1, and preserves ordered scan [20, 30, 40].
        CompiledChange compiled = writer.CompileDelete(sem, new RowId(dataPage, 0));
        Assert.NotNull(compiled.Change);
        Assert.Null(compiled.NotWritten);
        PhysicalChange change = compiled.Change!;
        Assert.Contains(leaf1, change.ReleasedAtClose);
        Assert.Contains(new LockResource(leaf1, LockPurpose.IndexLeaf), change.Footprint);

        using (PrivateOverlay ov = cache.CreateOverlay(LockerA))
        {
            foreach (PageEdit pe in change.Edits)
            {
                Assert.True(ov.Edit(pe.Page, pe.Delta).Succeeded);
            }
            PublicationOutcome pub = cache.Publish(ov, file);
            Assert.True(pub.Succeeded, pub.Failure);
        }

        byte[] afterBytes = file.Snapshot();
        IndexPage afterInteriorA = IndexPages.Decode(afterBytes.AsSpan((int)interiorA * PageSize, PageSize), D, out string? decErr)!;
        Assert.Null(decErr);
        Assert.False(afterInteriorA.IsLeaf);
        Assert.Equal(1, afterInteriorA.Level);
        Assert.Equal(0, afterInteriorA.Count);
        Assert.Equal(leaf2, afterInteriorA.TailChild);
        Assert.Equal(0u, afterInteriorA.PreviousPeer);
        Assert.Equal(interiorB, afterInteriorA.NextPeer);

        var nav = new IndexNavigator(cache, D, table.PhysicalIndexes[0], tdefPage);
        var scannedRows = new List<RowId>();
        for (IndexPosition? p = nav.First(); p is { } cur; p = nav.Next(cur))
        {
            scannedRows.Add(cur.Row);
        }
        Assert.Equal([new RowId(dataPage, 1), new RowId(dataPage, 2), new RowId(dataPage, 3)], scannedRows);
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 3: TableCursor.Read(string) & BrowserTableCursor / BrowserPopulationCursor case-insensitive lookup (BUG-CRB-089)
    // -------------------------------------------------------------------------

    [Fact]
    public void TableCursor_and_BrowserTableCursor_Read_by_name_is_case_insensitive()
    {
        using var db = new TempTestDb();
        db.CreateTable(
            "Items",
            [new NewField("ID", NewFieldType.Long), new NewField("Title", NewFieldType.Text, 60)],
            [new NewIndex("PK_Items", ["ID"], PrimaryKey: true)]);

        (EditFrame insFrame, TableCursor insCursor, TableDefinition insTable) = db.OpenTable("Items");
        using (insFrame)
        using (insCursor)
        {
            InsertRow(insFrame, insTable, id: 42, k: "Widget");
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();

        TableDefinition table = db.LoadTable("Items");

        // 1. TableCursor.Read(string)
        using (TableCursor tc = TableCursor.Open(db.Cache, D, table, db.Pages, 1, out _)!)
        {
            Assert.Equal(42, tc.Read("ID").Value.Integer);
            Assert.Equal(42, tc.Read("id").Value.Integer);
            Assert.Equal(42, tc.Read("Id").Value.Integer);
            Assert.Equal("Widget", tc.Read("TITLE").Value.Text);
            Assert.Equal("Widget", tc.Read("title").Value.Text);
            Assert.Equal(CursorFailure.UnknownField, tc.Read("NoSuchColumn").Failure);
        }

        // 2. BrowserTableCursor & BrowserPopulationCursor (Read + ReadOwnedValue)
        byte[] snapshotBytes = db.File.Snapshot();
        using var raw = new InMemoryBrowserBackend("w123-handle", snapshotBytes, modeRequested: "read-only");
        var binding = new EntryBinding(
            "opfs-main:1/work/items.accdb",
            "work/items.accdb",
            1,
            BrowserRouteKind.DirectPreparedHandle,
            BrowserAccessRights.ReadOnly,
            BrowserAdmissionProfile.ExclusiveDirect,
            handleModeRequested: "read-only",
            handleModeEffective: "read-only");
        var fileSession = new BrowserFileSession(1, binding, BrowserFaultProfile.ConservativeConstructedModel(), (ulong)snapshotBytes.Length);
        using BrowserPositionedFile bFile = BrowserPositionedFile.CreateDirect(fileSession, raw);
        using var cacheSession = new BrowserReadCacheSession(bFile, PageSize, frameCount: 32);
        BrowserCursorSessionCreateResult sessRes = BrowserCursorSession.TryCreate(cacheSession, D, db.Pages);
        Assert.True(sessRes.Succeeded, sessRes.Failure?.ToString());
        using BrowserCursorSession sess = sessRes.Session!;

        BrowserTableCursorOpenResult bTableRes = sess.TryOpenTableCursor(table);
        Assert.True(bTableRes.Succeeded, bTableRes.Failure?.ToString());
        using (BrowserTableCursor btc = bTableRes.Cursor!)
        {
            BrowserFieldReadResult rId = btc.Read("id");
            Assert.True(rId.Succeeded, rId.Failure?.ToString());
            Assert.Equal(42, rId.Value.Integer);

            BrowserFieldReadResult rTitle = btc.Read("TITLE");
            Assert.True(rTitle.Succeeded, rTitle.Failure?.ToString());
            Assert.Equal("Widget", rTitle.Value.Text);

            BrowserOwnedValueReadResult oTitle = btc.ReadOwnedValue("title");
            Assert.True(oTitle.Succeeded, oTitle.Failure?.ToString());
            using (BrowserOwnedValueLease lease = oTitle.Lease!)
            {
                Assert.Equal("Widget", lease.Value.Text);
            }

            BrowserFieldReadResult unknown = btc.Read("missing_col");
            Assert.False(unknown.Succeeded);
            Assert.Equal(CursorFailure.UnknownField, unknown.Failure?.CursorFailure);
        }

        BrowserPopulationCursorOpenResult bPopRes = sess.TryOpenPopulationCursor(table, BrowserPopulationCursorMode.Snapshot);
        Assert.True(bPopRes.Succeeded, bPopRes.Failure?.ToString());
        using (BrowserPopulationCursor bpc = bPopRes.Cursor!)
        {
            BrowserFieldReadResult rId = bpc.Read("id");
            Assert.True(rId.Succeeded, rId.Failure?.ToString());
            Assert.Equal(42, rId.Value.Integer);

            BrowserOwnedValueReadResult oTitle = bpc.ReadOwnedValue("TITLE");
            Assert.True(oTitle.Succeeded, oTitle.Failure?.ToString());
            using (BrowserOwnedValueLease lease = oTitle.Lease!)
            {
                Assert.Equal("Widget", lease.Value.Text);
            }

            BrowserFieldReadResult unknown = bpc.Read("missing_col");
            Assert.False(unknown.Succeeded);
            Assert.Equal(CursorFailure.UnknownField, unknown.Failure?.CursorFailure);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 4: Wave 122 follow-up AssignmentConversion TryReadDecimal & TryGetShape
    // -------------------------------------------------------------------------

    [Fact]
    public void AssignmentConversion_fails_cleanly_on_malformed_decimal_and_zero_dim_safearray()
    {
        ColumnDescriptor decCol = new()
        {
            Name = "D",
            TypeCode = NativeTypes.Numeric,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = (10u << 8) | 2u,
            NumericPrecision = 10,
            NumericScale = 2,
            Flags = 0x01,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 17,
            IsFixed = true,
        };
        ColumnDescriptor binCol = new()
        {
            Name = "B",
            TypeCode = NativeTypes.Binary,
            PhysicalNumber = 1,
            VariableIndex = 0,
            ColumnId = 1,
            TypeInfo = 0,
            Flags = 0x01,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 16,
            IsFixed = true,
        };
        ColumnDescriptor oleCol = new()
        {
            Name = "O",
            TypeCode = NativeTypes.Ole,
            PhysicalNumber = 2,
            VariableIndex = 0,
            ColumnId = 2,
            TypeInfo = 0,
            Flags = 0x00,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 0,
            IsFixed = false,
        };

        // 1. Malformed VT_DECIMAL (Scale = 29 > 28, and non-canonical Sign = 0x01) in Numeric and ConvertCalculated.
        foreach ((byte scale, byte sign) in new (byte, byte)[] { (29, 0x00), (2, 0x01) })
        {
            NativeVariant corruptDec = default;
            byte* p = (byte*)&corruptDec;
            *(ushort*)p = (ushort)VarType.Decimal;
            p[TargetDeclarations.WindowsX64.Decimal.ScaleOffset] = scale;
            p[TargetDeclarations.WindowsX64.Decimal.SignOffset] = sign;
            *(ulong*)(p + TargetDeclarations.WindowsX64.Decimal.Low64Offset) = 1234UL;

            ConversionResult numRes = AssignmentConversion.Convert(corruptDec, decCol, lcid: 1033, allowDaoConversions: true);
            Assert.False(numRes.Succeeded);
            Assert.Equal(MutationOpen.ConversionNotRecorded, numRes.Open);

            ConversionResult calcRes = AssignmentConversion.ConvertCalculated(corruptDec, NativeTypes.Numeric, lcid: 1033, out int? calcErr);
            Assert.False(calcRes.Succeeded);
            Assert.Equal(MutationOpen.ConversionNotRecorded, calcRes.Open);
            Assert.Null(calcErr);
        }

        // 2. 0-dimension SAFEARRAY descriptor in ByteArray (OLE) and Binary (BINARY).
        nint psa = SafeArrays.Create(VarType.UI1, (0, 1));
        ushort* pDims = (ushort*)psa; // cDims is at offset 0 of SAFEARRAY on Windows x64
        ushort origDims = *pDims;
        Assert.Equal((ushort)1, origDims);
        try
        {
            *pDims = 0;
            var zeroDimVar = new NativeVariant
            {
                Vt = (ushort)(VarType.Array | VarType.UI1),
                Pointer = psa,
            };

            ConversionResult oleRes = AssignmentConversion.Convert(zeroDimVar, oleCol, lcid: 1033, allowDaoConversions: true);
            Assert.False(oleRes.Succeeded);
            Assert.Equal(MutationOpen.ConversionNotRecorded, oleRes.Open);

            ConversionResult binRes = AssignmentConversion.Convert(zeroDimVar, binCol, lcid: 1033, allowDaoConversions: true);
            Assert.False(binRes.Succeeded);
            Assert.Equal(MutationOpen.ConversionNotRecorded, binRes.Open);
        }
        finally
        {
            *pDims = origDims;
            using var owned = OwnedVariant.TakeArray(psa, VarType.UI1);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool IsBitmapBitSet(ReadOnlySpan<byte> bmpPage, int bit) =>
        (bmpPage[D.Map.BitmapPageBodyOffset + (bit / 8)] & (1 << (bit % 8))) != 0;

    private static void ApplyEdits(PrivateOverlay overlay, IEnumerable<PageEdit> edits)
    {
        foreach (PageEdit e in edits)
        {
            Assert.True(overlay.Edit(e.Page, e.Delta).Succeeded);
        }
    }

    private static ReadOnlyMemory<byte> CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static byte[] BuildBaseDatabaseImage(int pageCount)
    {
        byte[] image = new byte[pageCount * PageSize];
        image[0] = 0x00;
        image[1] = 0x01;
        "Standard ACE DB\0"u8.CopyTo(image.AsSpan(4));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(20), 2); // ACE version
        return image;
    }

    private static void WriteMinimalDataPage(Span<byte> page, uint owner, params byte[][] rows)
    {
        page.Clear();
        page[0] = 0x01;
        page[1] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(page[4..], owner);
        BinaryPrimitives.WriteUInt16LittleEndian(page[12..], (ushort)rows.Length);
        int cursor = PageSize;
        for (int i = 0; i < rows.Length; i++)
        {
            cursor -= rows[i].Length;
            rows[i].CopyTo(page[cursor..]);
            BinaryPrimitives.WriteUInt16LittleEndian(page[(14 + (i * 2))..], (ushort)cursor);
        }
        int dirEnd = 14 + (rows.Length * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(page[2..], (ushort)(cursor - dirEnd));
    }

    private static byte[] EncodeLongRow(int value)
    {
        byte[] row = new byte[9]; // 2-byte col count (1) + 4-byte fixed Long + 2-byte var count (0) + 1-byte null mask (0x01)
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(2, 4), value);
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(6, 2), 0);
        row[8] = 0x01;
        return row;
    }

    private static byte[] EncodeInt32LeafEntry(int value, uint dataPage, byte rowSlot)
    {
        byte[] entry = new byte[9];
        entry[0] = 0x7F;
        uint ordered = unchecked((uint)value) ^ 0x8000_0000u;
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(1, 4), ordered);
        entry[5] = (byte)(dataPage >> 16);
        entry[6] = (byte)(dataPage >> 8);
        entry[7] = (byte)dataPage;
        entry[8] = rowSlot;
        return entry;
    }

    private static byte[] WithChild(byte[] leafEntry, uint childPage)
    {
        byte[] interior = new byte[leafEntry.Length + 4];
        leafEntry.CopyTo(interior, 0);
        BinaryPrimitives.WriteUInt32BigEndian(interior.AsSpan(leafEntry.Length, 4), childPage);
        return interior;
    }

    private static void WriteLeaf(Span<byte> page, uint owner, byte[][] entries, uint prev, uint next)
    {
        IndexPages.InitializeLeaf(page, owner, D);
        Assert.True(IndexPages.TryWriteEntries(page, entries, prefixLength: 0, D, out string? err), err);
        IndexPages.SetPeers(page, prev, next, D);
    }

    private static void WriteInterior(Span<byte> page, uint owner, byte level, byte[][] entries, uint tail, uint prev, uint next)
    {
        IndexPages.InitializeLeaf(page, owner, D);
        Assert.True(IndexPages.TryMakeInterior(page, entries, tail, level, D, out string? err), err);
        IndexPages.SetPeers(page, prev, next, D);
    }

    private static void InsertRow(EditFrame frame, TableDefinition table, int id, string k)
    {
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(table.FindColumn("id")!, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)id }).Succeeded);
        nint bstr = Bstrs.FromUnits(k.Length, k, static (span, s) => s.AsSpan().CopyTo(span));
        try
        {
            Assert.True(frame.Assign(table.Columns[1], new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr }).Succeeded);
        }
        finally
        {
            Bstrs.Free(bstr);
        }
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.ToString());
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();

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

    private sealed class TempTestDb : IPublicationTarget, IDisposable
    {
        public TempTestDb()
        {
            byte[] seed = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
            File = new MemoryDatabaseFile([.. seed], PageSize);
            Cache = new PageCache(File, File.Incarnation, PageSize, 512);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public ulong Pages { get; private set; }
        public TransactionCoordinator Workspace { get; }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = ReferenceEquals(cache, Cache) ? null : "wrong cache";
            return failure is null ? File : null;
        }

        public void SyncExtent() => Pages = Math.Max(Pages, Cache.KnownExtentPages);

        private SchemaWriter NewSchemaWriter()
        {
            SyncExtent();
            CatalogSnapshot catalog = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? catFail)!;
            Assert.Null(catFail);
            using PagePin page0 = Cache.Pin(0).Pin!;
            return new SchemaWriter(Cache, D, catalog, Pages, DatabaseHeader.Decode(page0.Bytes, D).SortOrder);
        }

        public void CreateTable(string name, NewField[] fields, NewIndex[]? indexes = null)
        {
            SchemaOutcome outcome = NewSchemaWriter().CreateTable(Workspace, new CreateTableRequest(name, fields, SchemaRoute.Sql, indexes), 1, 1);
            Assert.True(outcome.Succeeded, $"{outcome.Refused} {outcome.Accepted}");
            Pages = outcome.ExtentPages;
            Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            SyncExtent();
        }

        public void CreateIndex(string table, NewIndex index)
        {
            SchemaOutcome outcome = NewSchemaWriter().CreateIndex(Workspace, new CreateIndexRequest(table, index, SchemaRoute.Sql), 2);
            Assert.True(outcome.Succeeded, $"{outcome.Refused} {outcome.Accepted}");
            Pages = outcome.ExtentPages;
            Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            SyncExtent();
        }

        public TableDefinition LoadTable(string name)
        {
            SyncExtent();
            CatalogSnapshot catalog = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? catFail)!;
            Assert.Null(catFail);
            CatalogEntry entry = catalog.LocalTables(D).Single(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, p => Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 64, out string? fail)!;
            Assert.Null(fail);
            return TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;
        }

        public (EditFrame Frame, TableCursor Cursor, TableDefinition Table) OpenTable(string name)
        {
            TableDefinition table = LoadTable(name);
            MutationSemantics sem = MutationSemantics.Compile(name, table, null, NoRules.Instance, D.IndexDescriptor);
            var ctx = new TableEditContext(
                sem,
                new StoredUniqueProbe(Cache, D, table, Pages),
                1033,
                hasRelationships: false,
                footprints: new TableFootprints(Cache, D, table, Pages));
            TableCursor cursor = TableCursor.Open(Cache, D, table, Pages, 1, out _)!;
            return (new EditFrame(ctx, cursor, Workspace), cursor, table);
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }
}
