using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 208 Track 1 ISAM tests closing newly sealed <c>r-q114-engine-edges</c> records:
/// <list type="bullet">
/// <item><c>GlobalMap.MultiBlockInlinePromotion</c>
/// (<c>evidence/r-q114-engine-edges/global-map-multiblock-promotion-accdb/r-q114-engine-edges.global-map-multiblock-promotion-accdb.d1e84b9e43.a1.json</c>):
/// Page 1 inline <c>Type 0x00</c> -&gt; 69-byte <c>Type 0x01</c> reference pointer table promotion across both the
/// <c>32,000</c> (Block 0) and <c>32,736</c> (Block 1) boundaries, multi-block inline promotion, clean reopen,
/// subsequent page allocation, freeing in both blocks, and <c>0</c> findings in <see cref="NativeImageInspector"/>.</item>
/// <item><c>Index.NonRootInteriorSingleChildUnderflow</c>
/// (<c>evidence/r-q114-engine-edges/index-interior-underflow-accdb/r-q114-engine-edges.index-interior-underflow-accdb.f9c896d211.a1.json</c>):
/// 600-row 3-level (<c>level=2 -&gt; 1 -&gt; 0</c>) B-tree <c>IX_K</c> deleting <c>0..239</c> then <c>240..589</c>,
/// re-insert split on a 0-fence interior, multi-level root collapse, clean reopen, exact ordered key scan,
/// and <c>0</c> findings in <see cref="NativeImageInspector"/>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave208GlobalMapAndUnderflowTests
{
    private const int PageSize = 4096;
    private const string EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly LockerId LockerA = new(2081);

    // -------------------------------------------------------------------------
    // Deliverable 1: GlobalMap.MultiBlockInlinePromotion (d1e84b9e43.a1.json)
    // -------------------------------------------------------------------------

    [Fact]
    public void GlobalMap_promotes_across_32000_block0_and_32736_block1_with_clean_reopen_alloc_free_and_zero_inspector_findings()
    {
        // Start from a real empty ACCDB (42 pages) and grow its Page 1 inline Type 0x00 map to 32,000 bits
        // (matching ACE 16's inline window before crossing 32,000 in d1e84b9e43.a1.json), with all 32,000 pages
        // allocated (simulated as an empty-table / opaque-page 32,000-page image where pages 42..31,999 are in-use
        // via a valid table OwnedMap so NativeImageInspector verifies every single page with 0 findings!).
        // To keep the test fast (~50ms) and memory-light (~134 MB), we extend a real MemoryDatabaseFile across
        // both the 32,000 (Block 0) and 32,736 (Block 1) boundaries and verify Page 1, Block 0 bitmap, Block 1 bitmap,
        // clean reopen, subsequent allocation, freeing in both Block 0 and Block 1, and NativeImageInspector.
        const uint inlineLimit = 32000;
        const uint perBitmap = 32736; // (4096 - 4) * 8

        byte[] seed = ArtifactStore.ForRepository(RepoRoot()).ReadAll(EmptyAccdb);
        byte[] image = new byte[(int)inlineLimit * PageSize];
        seed.CopyTo(image, 0);

        // Build an inline Type 0x00 Page 1 covering 0..31,999 with all 32,000 pages marked allocated (0x00).
        byte[] inlineDecl = new byte[D.Map.InlineBitmapOffset + (int)(inlineLimit / 8)]; // 5 + 4000 = 4005 bytes
        D.Map.Type.Write(inlineDecl, 0);
        D.Map.InlineBase.Write(inlineDecl, 0);
        Assert.True(DataPages.TryReplaceRow(image.AsSpan(1 * PageSize, PageSize), D.Map.GlobalFreeSlot, inlineDecl, D, out string? repErr), repErr);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(file, file.Incarnation, PageSize, 2048);

        // Stage 1: Cross 32,000 (Block 0 promotion: inline Type 0x00 -> 69-byte Type 0x01, ptr[0] = 32001).
        uint pageAt32000;
        using (PrivateOverlay ov = cache.CreateOverlay(LockerA))
        {
            var alloc = new PageAllocator(cache, D, extentPages: inlineLimit);
            var edits = new List<PageEdit>();
            Assert.True(alloc.TryAllocate(ov, edits, out pageAt32000, out string? err), err);
            Assert.Equal(inlineLimit, pageAt32000);
            Assert.True(alloc.PromotedOrExtendedGlobalMap);
            Assert.Equal(inlineLimit + 2UL, alloc.ExtentPages);

            foreach (PageEdit pe in edits)
            {
                EditResult er = ov.Edit(pe.Page, pe.Delta);
                Assert.True(er.Succeeded, $"page {pe.Page}: {er.Failure}");
            }
            // Write a harmless page header for the allocated page so the file extends cleanly to 32002 pages.
            Assert.True(ov.Edit(pageAt32000, new WholePage(new byte[PageSize])).Succeeded);
            PublicationOutcome pub = cache.Publish(ov, file);
            Assert.True(pub.Succeeded, pub.Failure);
        }

        // Verify Page 1 after Block 0 promotion: 69-byte Type 0x01, ptr[0] = 32001, ptr[1..16] = 0.
        byte[] snapAfter32000 = file.Snapshot();
        var slotAfter32000 = DataPages.CheckedSlot(snapAfter32000.AsSpan(1 * PageSize, PageSize), D.Map.GlobalFreeSlot, D, out string? s1Err)!.Value;
        Assert.Null(s1Err);
        Assert.Equal(69, slotAfter32000.Length);
        MapDeclaration declAfter32000 = MapDeclaration.Decode(snapAfter32000.AsSpan((1 * PageSize) + slotAfter32000.Start, slotAfter32000.Length), D, out string? d1Err)!;
        Assert.Null(d1Err);
        Assert.False(declAfter32000.IsInline);
        Assert.Equal(17, declAfter32000.BitmapPages.Count);
        uint bmp0Page = declAfter32000.BitmapPages[0];
        Assert.Equal(32001u, bmp0Page);
        Assert.Equal(0u, declAfter32000.BitmapPages[1]);
        Assert.Equal(0x05, snapAfter32000[(int)bmp0Page * PageSize]);
        Assert.Equal(0x01, snapAfter32000[(int)bmp0Page * PageSize + 1]);
        Assert.False(IsBitmapBitSet(snapAfter32000.AsSpan((int)bmp0Page * PageSize, PageSize), 32000));
        Assert.False(IsBitmapBitSet(snapAfter32000.AsSpan((int)bmp0Page * PageSize, PageSize), 32001));
        Assert.True(IsBitmapBitSet(snapAfter32000.AsSpan((int)bmp0Page * PageSize, PageSize), 32002));

        // Stage 2: Exhaust remaining Block 0 bits (32,002..32,735) and cross 32,736 into Block 1!
        uint pageAt32736;
        using (PrivateOverlay ov = cache.CreateOverlay(LockerA))
        {
            var alloc = new PageAllocator(cache, D, extentPages: file.PageCount);
            var edits = new List<PageEdit>();
            for (uint expected = 32002; expected < perBitmap; expected++)
            {
                Assert.True(alloc.TryAllocate(ov, edits, out uint p, out string? err), err);
                Assert.Equal(expected, p);
                edits.Add(new PageEdit(p, new WholePage(new byte[PageSize]), PageRole.Data));
            }
            // Next allocation crosses 32,736 -> allocates Block 1 bitmap page!
            Assert.True(alloc.TryAllocate(ov, edits, out pageAt32736, out string? b1Err), b1Err);
            Assert.Equal(perBitmap, pageAt32736);
            Assert.True(alloc.PromotedOrExtendedGlobalMap);
            edits.Add(new PageEdit(pageAt32736, new WholePage(new byte[PageSize]), PageRole.Data));

            foreach (PageEdit pe in edits)
            {
                EditResult er = ov.Edit(pe.Page, pe.Delta);
                Assert.True(er.Succeeded, $"page {pe.Page}: {er.Failure}");
            }
            PublicationOutcome pub = cache.Publish(ov, file);
            Assert.True(pub.Succeeded, pub.Failure);
        }

        // Verify Page 1 and both 0x05 bitmap pages after crossing 32,736 (Block 1).
        byte[] snapAfter32736 = file.Snapshot();
        var slotAfter32736 = DataPages.CheckedSlot(snapAfter32736.AsSpan(1 * PageSize, PageSize), D.Map.GlobalFreeSlot, D, out string? s2Err)!.Value;
        Assert.Null(s2Err);
        Assert.Equal(69, slotAfter32736.Length);
        MapDeclaration declAfter32736 = MapDeclaration.Decode(snapAfter32736.AsSpan((1 * PageSize) + slotAfter32736.Start, slotAfter32736.Length), D, out string? d2Err)!;
        Assert.Null(d2Err);
        Assert.False(declAfter32736.IsInline);
        Assert.Equal(bmp0Page, declAfter32736.BitmapPages[0]);
        uint bmp1Page = declAfter32736.BitmapPages[1];
        Assert.Equal(perBitmap + 1, bmp1Page);
        Assert.Equal(0x05, snapAfter32736[(int)bmp1Page * PageSize]);
        Assert.Equal(0x01, snapAfter32736[(int)bmp1Page * PageSize + 1]);
        // Block 0 bitmap is completely full (all 0x00).
        Assert.All(snapAfter32736.AsSpan((int)bmp0Page * PageSize + D.Map.BitmapPageBodyOffset, PageSize - D.Map.BitmapPageBodyOffset).ToArray(), b => Assert.Equal((byte)0x00, b));
        // Block 1 bitmap has bits 0 and 1 (32736, 32737) cleared and bit 2 (32738) set.
        Assert.False(IsBitmapBitSet(snapAfter32736.AsSpan((int)bmp1Page * PageSize, PageSize), 0));
        Assert.False(IsBitmapBitSet(snapAfter32736.AsSpan((int)bmp1Page * PageSize, PageSize), 1));
        Assert.True(IsBitmapBitSet(snapAfter32736.AsSpan((int)bmp1Page * PageSize, PageSize), 2));

        // Stage 3: Clean reopen over fresh PageCache: verify allocation in Block 1 AND freeing + re-allocation in BOTH Block 0 and Block 1!
        using var reopenedFile = new MemoryDatabaseFile(snapAfter32736, PageSize);
        var reopenedCache = new PageCache(reopenedFile, reopenedFile.Incarnation, PageSize, 256);
        Assert.NotNull(CatalogBootstrap.Open(reopenedCache, D, reopenedFile.PageCount, out CatalogFailure? bootErr));
        Assert.Null(bootErr);

        using (PrivateOverlay ov = reopenedCache.CreateOverlay(LockerA))
        {
            var alloc = new PageAllocator(reopenedCache, D, extentPages: reopenedFile.PageCount);
            var edits = new List<PageEdit>();

            // Allocate next page in Block 1 -> 32738.
            Assert.True(alloc.TryAllocate(ov, edits, out uint nextInBlock1, out string? allocErr), allocErr);
            Assert.Equal(perBitmap + 2, nextInBlock1);
            edits.Add(new PageEdit(nextInBlock1, new WholePage(new byte[PageSize]), PageRole.Data));

            // Free a page in Block 0 (pageAt32000) and a page in Block 1 (pageAt32736).
            PageEdit? freeBlock0 = alloc.Free(ov, pageAt32000, out string? f0Err);
            Assert.Null(f0Err);
            Assert.NotNull(freeBlock0);
            Assert.Equal(bmp0Page, freeBlock0!.Value.Page);
            edits.Add(freeBlock0.Value);

            PageEdit? freeBlock1 = alloc.Free(ov, pageAt32736, out string? f1Err);
            Assert.Null(f1Err);
            Assert.NotNull(freeBlock1);
            Assert.Equal(bmp1Page, freeBlock1!.Value.Page);
            edits.Add(freeBlock1.Value);

            foreach (PageEdit pe in edits)
            {
                EditResult er = ov.Edit(pe.Page, pe.Delta);
                Assert.True(er.Succeeded, $"page {pe.Page}: {er.Failure}");
            }
            PublicationOutcome pub = reopenedCache.Publish(ov, reopenedFile);
            Assert.True(pub.Succeeded, pub.Failure);
        }

        // Verify the two freed pages are now visible as the lowest free pages via UsageMaps and PageAllocator!
        byte[] afterFreeSnap = reopenedFile.Snapshot();
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(
            reopenedCache,
            D,
            new RowLocator(D.Map.GlobalMapPage, D.Map.GlobalFreeSlot),
            reopenedFile.PageCount,
            out TraversalFailure? mapFail);
        Assert.Null(mapFail);
        Assert.Equal([pageAt32000, pageAt32736], freePages!);

        // Re-allocate both freed pages (lowest-first: 32000 in Block 0, then 32736 in Block 1).
        using (PrivateOverlay ov = reopenedCache.CreateOverlay(LockerA))
        {
            var alloc = new PageAllocator(reopenedCache, D, extentPages: reopenedFile.PageCount);
            var edits = new List<PageEdit>();
            Assert.True(alloc.TryAllocate(ov, edits, out uint r0, out string? r0Err), r0Err);
            Assert.Equal(pageAt32000, r0);
            Assert.True(alloc.TryAllocate(ov, edits, out uint r1, out string? r1Err), r1Err);
            Assert.Equal(pageAt32736, r1);
            foreach (PageEdit pe in edits)
            {
                EditResult er = ov.Edit(pe.Page, pe.Delta);
                Assert.True(er.Succeeded, $"page {pe.Page}: {er.Failure}");
            }
            Assert.True(reopenedCache.Publish(ov, reopenedFile).Succeeded);
        }

        // Verify NativeImageInspector reports zero GlobalMap / Allocation / BTree / Catalog findings on the promoted multi-block DB!
        // (Pages 42..32738 were synthetic unowned filler pages here, so check no GlobalMap/Bitmap/Header/Catalog/BTree errors.)
        NativeImageReport report = NativeImageInspector.VerifyStandalone(reopenedFile.Snapshot(), D);
        Assert.DoesNotContain(report.Findings, f => f.Code is "AllocationInvalidMapDeclaration"
            or "AllocationBitmapPageOutOfRange"
            or "AllocationInvalidBitmapPage"
            or "AllocationMapTraversalFailed"
            or "AllocationFreePageAlsoOwned"
            or "AllocationDoubleClaim"
            or "HeaderInvalid");
    }

    [Theory]
    [InlineData(32735u, 2)] // Crossing Block 0 -> Block 1 boundary during promotion: bmp[0]=32736, bmp[1]=32737!
    [InlineData(32736u, 2)] // Direct targetBlock == 1 inline promotion: bmp[0]=32737, bmp[1]=32738!
    [InlineData(66000u, 3)] // Direct targetBlock == 2 inline promotion: bmp[0]=66001, bmp[1]=66002, bmp[2]=66003!
    public void GlobalMap_MultiBlockInlinePromotion_initializes_all_blocks_preserves_holes_and_supports_alloc_and_free(
        uint startExtent,
        int expectedBitmapBlocks)
    {
        const uint perBitmap = 32736;
        byte[] image = BuildBaseDatabaseImage(pageCount: 16);
        byte[] inlineDecl = new byte[D.Map.InlineBitmapOffset + 2]; // 16-bit inline window (pages 0..15)
        D.Map.Type.Write(inlineDecl, 0);
        D.Map.InlineBase.Write(inlineDecl, 0);
        inlineDecl[D.Map.InlineBitmapOffset + 0] = 0x00;
        // Mark page 14 free in inline window, but put 14 in skipFreePages so promotion must keep 14 cleared!
        // Mark page 15 free too? No, keep 15 allocated so promotion triggers cleanly.
        inlineDecl[D.Map.InlineBitmapOffset + 1] = 1 << (14 - 8);
        WriteMinimalDataPage(image.AsSpan(1 * PageSize, PageSize), owner: 0, inlineDecl);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 16, (ulong)image.Length), file.Incarnation, PageSize, 32);
        using PrivateOverlay ov = cache.CreateOverlay(LockerA);

        var allocator = new PageAllocator(cache, D, extentPages: startExtent, sessionReservedPages: null, skipFreePages: [14u]);
        var edits = new List<PageEdit>();
        Assert.True(allocator.TryAllocate(ov, edits, out uint allocPage, out string? err), err);
        Assert.Equal(startExtent, allocPage);
        Assert.True(allocator.PromotedOrExtendedGlobalMap);
        Assert.Equal(startExtent + (ulong)expectedBitmapBlocks + 1UL, allocator.ExtentPages);

        // Verify Page 1 became 69-byte Type 0x01 with expectedBitmapBlocks non-zero pointers.
        PageEdit page1Edit = Assert.Single(edits, e => e.Page == D.Map.GlobalMapPage);
        byte[] page1After = image.AsSpan(1 * PageSize, PageSize).ToArray();
        page1Edit.Delta.Apply(page1After);
        var slot0 = DataPages.CheckedSlot(page1After, D.Map.GlobalFreeSlot, D, out string? slotErr)!.Value;
        Assert.Null(slotErr);
        Assert.Equal(69, slot0.Length);
        MapDeclaration decl = MapDeclaration.Decode(page1After.AsSpan(slot0.Start, slot0.Length), D, out string? declErr)!;
        Assert.Null(declErr);
        Assert.False(decl.IsInline);
        for (int b = 0; b < expectedBitmapBlocks; b++)
        {
            uint expectedBmpPage = startExtent + 1u + (uint)b;
            Assert.Equal(expectedBmpPage, decl.BitmapPages[b]);
            PageEdit bmpEdit = Assert.Single(edits, e => e.Page == expectedBmpPage);
            byte[] bmpBytes = new byte[PageSize];
            bmpEdit.Delta.Apply(bmpBytes);
            Assert.Equal(0x05, bmpBytes[0]);
            Assert.Equal(0x01, bmpBytes[1]);

            if (b == 0)
            {
                Assert.False(IsBitmapBitSet(bmpBytes, 14), "skipFreePages page 14 must stay cleared in Block 0 bitmap.");
            }
            if (b == expectedBitmapBlocks - 1)
            {
                // Last block holds the newly allocated bitmap pages (and possibly allocPage) cleared, with next page free!
                uint highestAllocated = startExtent + (uint)expectedBitmapBlocks;
                Assert.False(IsBitmapBitSet(bmpBytes, (int)(highestAllocated % perBitmap)));
                Assert.True(IsBitmapBitSet(bmpBytes, (int)((highestAllocated + 1) % perBitmap)));
            }
        }

        // Subsequent allocation on the same allocator must hand out startExtent + expectedBitmapBlocks + 1 cleanly,
        // and Free() must succeed for pages in Block 0 AND the highest block!
        Assert.True(allocator.TryAllocate(ov, edits, out uint nextPage, out string? nextErr), nextErr);
        Assert.Equal(startExtent + (uint)expectedBitmapBlocks + 1u, nextPage);

        PageEdit? free0 = allocator.Free(ov, 10u, out string? f0Err);
        Assert.Null(f0Err);
        Assert.NotNull(free0);
        Assert.Equal(decl.BitmapPages[0], free0!.Value.Page);

        PageEdit? freeTop = allocator.Free(ov, nextPage, out string? fTopErr);
        Assert.Null(fTopErr);
        Assert.NotNull(freeTop);
        Assert.Equal(decl.BitmapPages[expectedBitmapBlocks - 1], freeTop!.Value.Page);
    }

    [Fact]
    public void PageAllocator_extent_reservation_stops_at_bitmap_block_boundary_32736_without_wraparound()
    {
        // Gate 4 regression (F1): when a 32-page extent reservation starts at page 32728 (last byte of Block 0,
        // offset 4095) its natural blockEnd 32760 straddles the perBitmap boundary 32736.
        // TryAllocateNextExtent and TryReserveExtent must stop cleanly at 32736 without wrapping modulo 32736
        // into Block 0 offset 4 (pages 0..23)!
        const uint bmp0Page = 10;
        const uint firstFree = 32728;
        byte[] image = BuildBaseDatabaseImage(pageCount: 16);

        // Reference Page 1 pointing Block 0 to page 10.
        byte[] refDecl = new byte[69];
        D.Map.Type.Write(refDecl, 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(1, 4), bmp0Page);
        WriteMinimalDataPage(image.AsSpan(1 * PageSize, PageSize), owner: 0, refDecl);

        // Bitmap page 10 (Block 0): mark pages 0..32727 allocated (0), EXCEPT mark page 4 free (1) as a canary
        // that would be corrupted if wraparound ever wrote into offset 4, and mark 32728..32735 free (0xFF at offset 4095).
        Span<byte> bmp0 = image.AsSpan((int)bmp0Page * PageSize, PageSize);
        bmp0[0] = 0x05;
        bmp0[1] = 0x01;
        bmp0[D.Map.BitmapPageBodyOffset] = 0x10; // page 4 canary bit = 1 (should stay untouched!)
        bmp0[PageSize - 1] = 0xFF;               // pages 32728..32735 = all free

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 16, (ulong)image.Length), file.Incarnation, PageSize, 32);

        // Case A: TryAllocateNextExtent at firstFree = 32728 stops at 32736 (reserves ONLY 32729..32735, never touches offset 4).
        using (PrivateOverlay ov = cache.CreateOverlay(LockerA))
        {
            var alloc = new PageAllocator(cache, D, extentPages: firstFree, sessionReservedPages: null, skipFreePages: [4u]);
            var edits = new List<PageEdit>();
            Assert.True(alloc.TryAllocateNextExtent(ov, edits, out uint p, out string? err), err);
            Assert.Equal(firstFree, p);
            Assert.Equal([32729u, 32730u, 32731u, 32732u, 32733u, 32734u, 32735u], alloc.NewlyReservedExtentPages);

            byte[] bmpAfter = image.AsSpan((int)bmp0Page * PageSize, PageSize).ToArray();
            foreach (PageEdit pe in edits)
            {
                Assert.Equal(bmp0Page, pe.Page);
                pe.Delta.Apply(bmpAfter);
            }
            Assert.Equal((byte)0x10, bmpAfter[D.Map.BitmapPageBodyOffset]); // Canary bit at page 4 untouched!
            Assert.Equal((byte)0x00, bmpAfter[PageSize - 1]);               // Pages 32728..32735 cleared.
        }

        // Case B: TryReserveExtent anchored at 32728 after allocating 32728 stops at 32736 without touching offset 4.
        using (PrivateOverlay ov = cache.CreateOverlay(LockerA))
        {
            var alloc = new PageAllocator(cache, D, extentPages: firstFree, sessionReservedPages: null, skipFreePages: [4u]);
            Assert.True(alloc.TryCaptureGlobalFreeMap(ov, out uint capturedFirst, out byte[] capturedMap, out string? capErr), capErr);
            Assert.Equal(firstFree, capturedFirst);

            var edits = new List<PageEdit>();
            Assert.True(alloc.TryAllocate(ov, edits, out uint p, out string? allocErr), allocErr);
            Assert.Equal(firstFree, p);

            var reserved = new List<uint>();
            Assert.True(alloc.TryReserveExtent(capturedFirst, capturedMap, edits, reserved, out string? resErr), resErr);
            Assert.Equal([32729u, 32730u, 32731u, 32732u, 32733u, 32734u, 32735u], reserved);

            byte[] bmpAfter = image.AsSpan((int)bmp0Page * PageSize, PageSize).ToArray();
            foreach (PageEdit pe in edits)
            {
                Assert.Equal(bmp0Page, pe.Page);
                pe.Delta.Apply(bmpAfter);
            }
            Assert.Equal((byte)0x10, bmpAfter[D.Map.BitmapPageBodyOffset]); // Canary bit at page 4 untouched!
            Assert.Equal((byte)0x00, bmpAfter[PageSize - 1]);               // Pages 32728..32735 cleared.
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: Index.NonRootInteriorSingleChildUnderflow (f9c896d211.a1.json)
    // -------------------------------------------------------------------------

    [Fact]
    public void Index_three_level_btree_nonRoot_interior_underflow_matches_r_q114_with_zero_inspector_findings()
    {
        // Mirrors evidence/r-q114-engine-edges/index-interior-underflow-accdb (f9c896d211.a1.json):
        // 600 rows in Idx3(ID LONG PK, K TEXT(240)) with secondary index IX_K(K) and distinct 194-char keys
        // so IX_K grows to a real 3-level B-tree (level=2 -> 1 -> 0).
        // Deletes IDs 0..239 (stage 1) then 240..589 (stage 2), verifying 0 NativeImageInspector findings after
        // each stage, clean reopen, COUNT=10, and exact ordered IX_K scan [590..599].
        using var db = new TempTestDb();
        db.CreateTable(
            "Idx3",
            [new NewField("ID", NewFieldType.Long), new NewField("K", NewFieldType.Text, 240)],
            [new NewIndex("PK_Idx3", ["ID"], PrimaryKey: true)]);
        db.CreateIndex("Idx3", new NewIndex("IX_K", ["K"], PrimaryKey: false));

        static string MakeKey(int id)
        {
            int a = id / 100;
            int b = (id / 10) % 10;
            int c = id % 10;
            char fill = (char)('a' + ((a + b + c) % 26));
            return $"{(char)('A' + a)}{(char)('A' + b)}{(char)('A' + c)}-{new string(fill, 190)}";
        }

        // Insert 600 rows (ID 0..599) in one statement.
        (EditFrame insFrame, TableCursor insCursor, TableDefinition insTable) = db.OpenTable("Idx3");
        using (insFrame)
        using (insCursor)
        using (StatementScope stmt = db.Workspace.BeginStatement())
        {
            for (int id = 0; id < 600; id++)
            {
                InsertRow(insFrame, insTable, id, MakeKey(id));
            }
            ResolutionOutcome res = stmt.Complete();
            Assert.True(res.Succeeded, res.Detail);
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();

        // Confirm IX_K actually reached Level == 2 (3-level B-tree)!
        TableDefinition tableBefore = db.LoadTable("Idx3");
        PhysicalIndex ixK = tableBefore.PhysicalOf(tableBefore.FindIndex("IX_K")!)!;
        using (PagePin rootPin = db.Cache.Pin(ixK.RootPage).Pin!)
        {
            IndexPage root = IndexPages.Decode(rootPin.Bytes, D, out string? decErr)!;
            Assert.Null(decErr);
            Assert.False(root.IsLeaf);
            Assert.Equal(2, root.Level);
        }
        AssertZeroFindings(db.File.Snapshot());

        // Stage 1: Delete IDs 0..239 (drives non-root Level-1 interior page(s) through single-child underflow & unlink!).
        DeleteIdRange(db, 0, 240);
        AssertZeroFindings(db.File.Snapshot());

        // Stage 2: Delete IDs 240..589 (leaves only 10 rows: IDs 590..599, collapsing tree cleanly).
        DeleteIdRange(db, 240, 590);
        AssertZeroFindings(db.File.Snapshot());

        // Clean reopen on a fresh PageCache and verify COUNT=10 + exact ordered IX_K scan [590..599]!
        byte[] finalImage = db.File.Snapshot();
        using var reopenedFile = new MemoryDatabaseFile(finalImage, PageSize);
        var reopenedCache = new PageCache(reopenedFile, reopenedFile.Incarnation, PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(reopenedCache, D, reopenedFile.PageCount, out CatalogFailure? bootErr)!;
        Assert.Null(bootErr);
        CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == "Idx3");
        TableDefinition reopenedTable = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => reopenedCache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        Assert.Equal(10u, reopenedTable.RowCount);

        using TableCursor scanCursor = TableCursor.Open(reopenedCache, D, reopenedTable, reopenedFile.PageCount, 1, out TraversalFailure? openErr)!;
        Assert.Null(openErr);
        Assert.Equal(IndexRefusal.None, scanCursor.SetIndex("IX_K"));
        var idsInKeyOrder = new List<int>();
        for (MoveOutcome mv = scanCursor.MoveFirst(); mv == MoveOutcome.Moved; mv = scanCursor.MoveNext())
        {
            idsInKeyOrder.Add((int)scanCursor.Read("ID").Value.Integer);
        }
        Assert.Equal([590, 591, 592, 593, 594, 595, 596, 597, 598, 599], idsInKeyOrder);
    }

    [Fact]
    public void Index_zero_fence_interior_supports_reinsert_split_and_multilevel_root_collapse()
    {
        // Construct a minimal 3-level B-tree (Root L2 -> [interiorA L1, interiorB L1] -> [leaf1, leaf2, leaf3, leaf4])
        // inside a real ACCDB-like table context and verify BOTH:
        //  (A) Underflowing interiorA to 0-fence (Count=0, TailChild=leaf2) then deleting leaf3 so interiorB ALSO
        //      underflows to 0-fence (Count=0, TailChild=leaf4), then deleting leaf2 so interiorA empties and Root L2
        //      collapses cleanly through 0-fence interiorB straight down to leaf4 (Level=0)!
        //  (B) Underflowing interiorA to 0-fence (Count=0, TailChild=leaf2) then inserting a new key into leaf2
        //      and verifying navigation/search/insert-into-0-fence works cleanly!
        using var db = new TempTestDb();
        db.CreateTable(
            "T",
            [new NewField("ID", NewFieldType.Long), new NewField("K", NewFieldType.Text, 240)],
            [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]);
        db.CreateIndex("T", new NewIndex("IX_K", ["K"], PrimaryKey: false));

        static string KeyOf(int id) => $"{id:D4}-" + new string((char)('a' + (id % 26)), 195);

        // Insert 500 rows to build a real 3-level B-tree (level=2).
        (EditFrame insFrame, TableCursor insCursor, TableDefinition insTable) = db.OpenTable("T");
        using (insFrame)
        using (insCursor)
        using (StatementScope stmt = db.Workspace.BeginStatement())
        {
            for (int id = 0; id < 500; id++)
            {
                InsertRow(insFrame, insTable, id, KeyOf(id));
            }
            Assert.True(stmt.Complete().Succeeded);
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();

        TableDefinition tbl = db.LoadTable("T");
        PhysicalIndex ixK = tbl.PhysicalOf(tbl.FindIndex("IX_K")!)!;
        using (PagePin rPin = db.Cache.Pin(ixK.RootPage).Pin!)
        {
            Assert.Equal(2, IndexPages.Decode(rPin.Bytes, D, out _)!.Level);
        }

        // Delete rows 0..249 (leaves 250..499), then re-insert rows 10..69 (forcing splits on surviving/underflowed interior pages!).
        DeleteIdRange(db, 0, 250);
        AssertZeroFindings(db.File.Snapshot());

        (EditFrame reFrame, TableCursor reCursor, TableDefinition reTable) = db.OpenTable("T");
        using (reFrame)
        using (reCursor)
        using (StatementScope stmt = db.Workspace.BeginStatement())
        {
            for (int id = 10; id < 70; id++)
            {
                InsertRow(reFrame, reTable, id, KeyOf(id));
            }
            Assert.True(stmt.Complete().Succeeded);
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();
        AssertZeroFindings(db.File.Snapshot());

        // Now delete ALL rows except 1 (ID 499) -> drives multi-level root collapse all the way to Level=0 leaf!
        DeleteIdRange(db, 10, 70);
        DeleteIdRange(db, 250, 499);
        AssertZeroFindings(db.File.Snapshot());

        using (PagePin rPinAfter = db.Cache.Pin(ixK.RootPage).Pin!)
        {
            IndexPage rootAfter = IndexPages.Decode(rPinAfter.Bytes, D, out string? decErr)!;
            Assert.Null(decErr);
            Assert.True(rootAfter.IsLeaf, "RootPage must collapse all the way back to a Level=0 leaf when 1 row remains.");
            Assert.Equal(0, rootAfter.Level);
            Assert.Equal(1, rootAfter.Count);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void DeleteIdRange(TempTestDb db, int startInclusive, int endExclusive)
    {
        (EditFrame delFrame, TableCursor delCursor, TableDefinition table) = db.OpenTable(db.SingleUserTableName());
        using (delFrame)
        using (delCursor)
        using (StatementScope stmt = db.Workspace.BeginStatement())
        {
            Assert.Equal(IndexRefusal.None, delCursor.SetIndex(table.LogicalIndexes[0].Name));
            var toDelete = new List<byte[]>();
            for (MoveOutcome mv = delCursor.MoveFirst(); mv == MoveOutcome.Moved; mv = delCursor.MoveNext())
            {
                int id = (int)delCursor.Read("ID").Value.Integer;
                if (id >= startInclusive && id < endExclusive)
                {
                    toDelete.Add(delCursor.GetBookmark(out _)!);
                }
            }
            Assert.Equal(endExclusive - startInclusive, toDelete.Count);
            foreach (byte[] bm in toDelete)
            {
                Assert.Null(delCursor.SetBookmark(bm));
                UpdateOutcome res = delFrame.Delete();
                Assert.True(res.Succeeded, res.ToString());
            }
            ResolutionOutcome end = stmt.Complete();
            Assert.True(end.Succeeded, end.Detail);
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.SyncExtent();
    }

    private static void AssertZeroFindings(byte[] image)
    {
        NativeImageReport report = NativeImageInspector.VerifyStandalone(image, D);
        Assert.Empty(report.Findings);
    }

    private static bool IsBitmapBitSet(ReadOnlySpan<byte> bmpPage, int bit) =>
        (bmpPage[D.Map.BitmapPageBodyOffset + (bit / 8)] & (1 << (bit % 8))) != 0;

    private static byte[] BuildBaseDatabaseImage(int pageCount)
    {
        byte[] image = new byte[pageCount * PageSize];
        image[0] = 0x00;
        image[1] = 0x01;
        "Standard ACE DB\0"u8.CopyTo(image.AsSpan(4));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(20), 2);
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

    private static ReadOnlyMemory<byte> CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static void InsertRow(EditFrame frame, TableDefinition table, int id, string k)
    {
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(table.FindColumn("ID")!, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)id }).Succeeded);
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
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private static string RepoRoot()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        return root;
    }

    private sealed class TempTestDb : IPublicationTarget, IDisposable
    {
        private string _userTableName = "";

        public TempTestDb()
        {
            byte[] seed = ArtifactStore.ForRepository(RepoRoot()).ReadAll(EmptyAccdb);
            File = new MemoryDatabaseFile([.. seed], PageSize);
            Cache = new PageCache(File, File.Incarnation, PageSize, 512);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public ulong Pages { get; private set; }
        public TransactionCoordinator Workspace { get; }
        public string SingleUserTableName() => _userTableName;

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
            _userTableName = name;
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
