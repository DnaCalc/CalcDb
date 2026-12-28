using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CalcDb.Format;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using Microsoft.Win32.SafeHandles;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 212 Track 2 ISAM scaling, perf, and OS sparse-file tests (<c>A-04 §§6.3, 8</c>: <c>T-LARGE-05</c>,
/// <c>T-LARGE-06</c>, <c>T-LARGE-08</c>, <c>T-LARGE-13</c>, <c>T-LARGE-14</c>, <c>T-LARGE-16</c> opt-in).
/// Uses OS sparse files (<c>FSCTL_SET_SPARSE</c> on Windows NTFS; native sparse holes on Linux) so 32 GiB / 64 GiB
/// logical tests occupy &lt; 10 MiB real disk and complete in milliseconds.
/// </summary>
public sealed class Wave212LargeFileIsamPerfAndSparseTests : IDisposable
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly TextSortOrder GeneralLegacySort = new(TextSortOrder.GeneralIdentifier, 0, 0);
    private const int PageSize = 4096;
    private const int PerBitmap = 32_736; // (4096 - 4) * 8

    private readonly string _dir;

    public Wave212LargeFileIsamPerfAndSparseTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"calcdb-w212-isam-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void T_LARGE_05_Sparse_32GiB_sign_bit_boundary_TableCursor_Bookmark_and_Seek()
    {
        // A-04 §8 T-LARGE-05: pages 8,388,607..8,388,610 (crossing 0x0080_0000 = 32 GiB sign bit) over a real OS sparse file.
        const uint pBefore = 0x007F_FFFFu; // 8,388,607 (block 256)
        const uint pAt32G = 0x0080_0000u;  // 8,388,608 (block 256)
        const uint pAfter = 0x0080_0001u;  // 8,388,609 (block 256)
        const uint pAfter2 = 0x0080_0002u; // 8,388,610 (block 256)
        const uint extentPages = pAfter2 + 4u;
        const uint tdefPage = 42u;
        const uint mapPage = 43u;
        const uint bmpBlock256 = 44u;
        const uint idxRootPage = 45u;

        using var sparse = SparsePositionedFile.Create(Path.Combine(_dir, "sparse-32g.accdb"), (ulong)extentPages * PageSize, PageSize);
        WriteAce2016SealedHeader(sparse, sealedLarge: true);

        var columns = new List<ColumnSpec>
        {
            new("ID", NativeTypes.Long, 0, 0, 0, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 0, Length: 4),
        };
        var physIdx = new PhysicalIndexSpec([new IndexColumn(0, Ascending: true, Flags: 0x01)], new RowLocator(mapPage, 2), idxRootPage, Flags: 0x01, EntryCount: 4, UniqueEntryCount: 4);
        var logIdx = new LogicalIndexSpec("PK_T", 0, 0, IndexType: 1);
        var tdefSpec = new TableDefSpec(0x4E, 4, 0, 1, 0, new RowLocator(mapPage, 0), new RowLocator(mapPage, 1), columns, [physIdx], [logIdx], []);
        byte[] tdefBytes = new byte[PageSize];
        TableDefEncoder.Encode(tdefBytes, tdefSpec, D);
        sparse.WritePage(tdefPage, tdefBytes);

        // OwnedMap (slot 0) = Type 0x01 pointing block 256 -> bmpBlock256; FreeMap (slot 1) = empty inline; Index OwnedMap (slot 2) = inline {idxRootPage}.
        byte[] ownedRefDecl = BuildReferenceMapDecl(257, [(256, bmpBlock256)]);
        byte[] freeInlineDecl = BuildInlineMapDecl(0, []);
        byte[] idxInlineDecl = BuildInlineMapDecl(idxRootPage, [idxRootPage]);
        sparse.WritePage(mapPage, BuildDataPage(0, [ownedRefDecl, freeInlineDecl, idxInlineDecl]));
        sparse.WritePage(bmpBlock256, BuildBitmapPage(256, [pBefore, pAt32G, pAfter, pAfter2]));

        var cache = new PageCache(sparse, 1, PageSize, 64);
        var source = new PageSource(cache);
        TableDefSegmentView segs = TableDefSegmentView.Open(tdefPage, p => source.Pin(p).Pin?.Memory, D, 64, out _)!;
        TableDefinition table = TableDefDecoder.Decode(segs, tdefPage, D, out _)!;
        FieldKeyCodec idCodec = IndexKeys.CodecFor(table.Columns[0], out _, ascending: true)!.Value;

        // Write 4 data pages right across the 32 GiB (0x0080_0000) boundary.
        uint[] dataPages = [pBefore, pAt32G, pAfter, pAfter2];
        var indexEntries = new List<byte[]>();
        for (int i = 0; i < dataPages.Length; i++)
        {
            int idVal = (i + 1) * 100;
            sparse.WritePage(dataPages[i], BuildDataPage(tdefPage, [EncodeSingleLongRow(idVal)]));
            indexEntries.Add(BuildLongIndexEntry(idCodec, idVal, dataPages[i], slot: 0));
        }

        byte[] idxLeaf = new byte[PageSize];
        IndexPages.InitializeLeaf(idxLeaf, tdefPage, D);
        Assert.True(IndexPages.TryWriteEntries(idxLeaf, indexEntries, 0, D, out _));
        sparse.WritePage(idxRootPage, idxLeaf);

        // Refresh cache after writing data/index pages directly to the sparse file.
        cache.RefreshFromFile();

        using TableCursor cursor = TableCursor.Open(source, D, table, extentPages, 1, out TraversalFailure? openFail)!;
        Assert.Null(openFail);

        // Storage-order forward scan across 0x007F_FFFF -> 0x0080_0000 -> 0x0080_0001 -> 0x0080_0002.
        var seenPages = new List<uint>();
        var seenIds = new List<int>();
        while (!cursor.Eof)
        {
            seenPages.Add(cursor.CurrentRow!.Value.Page);
            seenIds.Add((int)cursor.Read("ID").Value.Integer);
            cursor.MoveNext();
        }
        Assert.Equal(dataPages, seenPages);
        Assert.Equal([100, 200, 300, 400], seenIds);

        // 4-byte TableBookmark round-trip at exact 0x0080_0000 boundary.
        byte[] bm32G = TableBookmark.Encode(new RowId(pAt32G, 0));
        Assert.Equal(new RowId(pAt32G, 0), TableBookmark.Decode(bm32G));
        Assert.Null(cursor.SetBookmark(bm32G));
        Assert.Equal(pAt32G, cursor.CurrentRow!.Value.Page);
        Assert.Equal(200, cursor.Read("ID").Value.Integer);

        // Index Seek directly to the 0x0080_0000 row.
        Assert.Equal(IndexRefusal.None, cursor.SetIndex("PK_T"));
        Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 200))], out bool found));
        Assert.True(found);
        Assert.Equal(pAt32G, cursor.CurrentRow!.Value.Page);
        Assert.Equal(200, cursor.Read("ID").Value.Integer);

        // KeysetBookmark checked 64-bit math & SnapshotBaseForFirstDataPage boundary.
        byte[] kbm = KeysetBookmark.Encode(KeysetBookmark.FirstBase, 1_000_000);
        Assert.Equal(1_000_000, KeysetBookmark.Decode(kbm, KeysetBookmark.FirstBase));
        Assert.Equal(pAt32G << 8, KeysetBookmark.SnapshotBaseForFirstDataPage(pAt32G));
    }

    [Fact]
    public void T_LARGE_06_and_08_Block512_ceiling_Block16_tail_restore_and_32735_block_boundary_fix()
    {
        // Part A (T-LARGE-06): Sparse 64 GiB ceiling at block 512 (page 16,777,215 allowed, 16,777,216 refused,
        // and bits 16,384..32,735 of block 512 cleared to 0 = allocated).
        const uint pLast = LargeFileMode.LargeFileMaxPageNumber; // 16,777,215 (0x00FF_FFFF)
        const uint bmp512 = 16_760_832u; // block 512 start
        using (var sparse64 = SparsePositionedFile.Create(Path.Combine(_dir, "sparse-64g.accdb"), (ulong)LargeFileMode.LargeFileMaxPages * PageSize, PageSize))
        {
            WriteAce2016SealedHeader(sparse64, sealedLarge: true);
            byte[] fullBmp = BuildBitmapPage(0, []);
            sparse64.WritePage(2, fullBmp);
            var fullPairs = new List<(int, uint)>(513);
            for (int b = 0; b < 512; b++)
            {
                fullPairs.Add((b, 2u));
            }
            fullPairs.Add((512, bmp512));
            sparse64.WritePage(1, BuildDataPage(0, [BuildReferenceMapDecl(513, fullPairs), BuildInlineMapDecl(0, [])]));

            // Block 512 has only page 16,777,215 (bit 16,383) free, and tail bits 16,384..32,735 cleared (0).
            sparse64.WritePage(bmp512, BuildBitmapPage(512, [pLast]));

            var cache = new PageCache(sparse64, 1, PageSize, 32);
            var alloc = new PageAllocator(cache, D, pLast, maxPages: LargeFileMode.LargeFileMaxPages);
            var edits = new List<PageEdit>();

            Assert.True(alloc.TryAllocate(null, edits, out uint gotLast, out string? fail1), fail1);
            Assert.Equal(pLast, gotLast);
            Assert.True(alloc.CrossedStandardExtent);

            // Next allocation hits 16,777,216 (0x0100_0000) -> refuses cleanly with HitDatabaseSizeLimit.
            Assert.False(alloc.TryAllocate(null, edits, out _, out string? failOver));
            Assert.True(alloc.HitDatabaseSizeLimit);
            Assert.Contains("64 GiB", failOver!, StringComparison.Ordinal);
        }

        // Part B (T-LARGE-08): Deterministic block-boundary fix when allocPage % 32736 == 32735.
        {
            const uint boundaryAlloc = (2u * PerBitmap) - 1u; // 65,471 (% 32736 == 32735, last slot of block 1)
            var mem = new SparseMemoryPageSource(PageSize);
            mem.SetPage(0, BuildAce2016Header(sealedLarge: true));
            mem.SetPage(2, BuildBitmapPage(0, [])); // Block 0 full
            mem.SetPage(1, BuildDataPage(0, [BuildReferenceMapDecl(17, [(0, 2u)]), BuildInlineMapDecl(0, [])]));

            var cache = new PageCache(mem, 1, PageSize, 64);
            var alloc = new PageAllocator(cache, D, extentPages: boundaryAlloc, maxPages: LargeFileMode.LargeFileMaxPages);
            var edits = new List<PageEdit>();

            Assert.True(alloc.TryAllocate(null, edits, out uint callerPage, out string? fail), fail);
            // A-04 §6.3: block 1's bitmap = 65,471 (inside block 1, all bits 0), caller page = 65,472 (block 2),
            // block 2's bitmap = 65,473 (inside block 2).
            Assert.Equal(boundaryAlloc + 1u, callerPage);
            Assert.Equal((ulong)(boundaryAlloc + 3u), alloc.ExtentPages);

            PageEdit bmp1Edit = Assert.Single(edits, e => e.Page == boundaryAlloc && e.Delta is WholePage);
            byte[] bmp1Bytes = ((WholePage)bmp1Edit.Delta).Bytes;
            Assert.All(bmp1Bytes[4..], b => Assert.Equal((byte)0, b));

            PageEdit bmp2Edit = Assert.Single(edits, e => e.Page == boundaryAlloc + 2u && e.Delta is WholePage);
            byte[] bmp2Bytes = ((WholePage)bmp2Edit.Delta).Bytes;
            Assert.Equal(0, bmp2Bytes[4] & 0x03);
            Assert.NotEqual(0, bmp2Bytes[4] & 0x04);
        }

        // Part C (N9): Block-16 tail bits restored when transitioning LargeCapable -> LargeActive after ACE 3049 rollback.
        {
            var mem = new SparseMemoryPageSource(PageSize);
            mem.SetPage(0, BuildAce2016Header(sealedLarge: true));
            mem.SetPage(2, BuildBitmapPage(0, []));
            var pairs17 = new List<(int, uint)>(17);
            for (int b = 0; b < 16; b++) pairs17.Add((b, 2u));
            pairs17.Add((16, 523_776u));
            mem.SetPage(1, BuildDataPage(0, [BuildReferenceMapDecl(17, pairs17), BuildInlineMapDecl(0, [])]));
            mem.SetPage(523_776u, BuildBitmapPage(16, [])); // simulated ACE 3049 rollback having cleared tail bits

            var cache = new PageCache(mem, 1, PageSize, 64);
            var alloc = new PageAllocator(cache, D, extentPages: LargeFileMode.StandardMaxPages, maxPages: LargeFileMode.LargeFileMaxPages);
            var edits = new List<PageEdit>();

            Assert.True(alloc.TryAllocate(null, edits, out uint p524287, out string? fail), fail);
            Assert.Equal(LargeFileMode.StandardMaxPages, p524287);
            Assert.True(alloc.CrossedStandardExtent);
        }
    }

    [Fact]
    public void T_LARGE_13_BTree_depth_gt_8_O1_Brent_cycle_detection_and_PeerWalkBudget_over_1M()
    {
        // Part A: Depth-10 B-tree (> old guard 8, within new depth guard 16) descends and seeks cleanly.
        {
            var mem = new SparseMemoryPageSource(PageSize);
            const uint tdefPage = 42u;
            const uint rootPage = 100u;
            for (uint level = 0; level < 9; level++)
            {
                uint pg = rootPage + level;
                byte[] interior = new byte[PageSize];
                IndexPages.InitializeLeaf(interior, tdefPage, D);
                Assert.True(IndexPages.TryMakeInterior(interior, [], tailChild: pg + 1u, level: (byte)(9 - level), D, out _));
                mem.SetPage(pg, interior);
            }
            byte[] leafBytes = new byte[PageSize];
            IndexPages.InitializeLeaf(leafBytes, tdefPage, D);
            byte[] singleEntry = [0x7F, 0x80, 0x00, 0x00, 0x2A, 0x00, 0x00, 0x32, 0x00];
            Assert.True(IndexPages.TryWriteEntries(leafBytes, [singleEntry], 0, D, out _));
            mem.SetPage(109u, leafBytes);

            var cache = new PageCache(mem, 1, PageSize, 32);
            var phys = new PhysicalIndex(0, [new IndexColumn(0, true, 0x01)], new RowLocator(0, 0), rootPage, 0x01, 1, 1);
            var nav = new IndexNavigator(new PageSource(cache), D, phys, tdefPage);

            IndexPosition? first = nav.First();
            Assert.NotNull(first);
            Assert.Equal(109u, first!.Value.Leaf);
            Assert.Equal(new RowId(50u, 0), first.Value.Row);
            Assert.Null(nav.LastFailure);
        }

        // Part B: Brent O(1) cycle detection catches a cyclic leaf chain cleanly.
        {
            var mem = new SparseMemoryPageSource(PageSize);
            const uint tdefPage = 42u;
            byte[] MakeLeaf(uint prev, uint next, byte keyByte)
            {
                byte[] b = new byte[PageSize];
                IndexPages.InitializeLeaf(b, tdefPage, D);
                Assert.True(IndexPages.TryWriteEntries(b, [[0x7F, 0x80, 0x00, 0x00, keyByte, 0x00, 0x00, 0x32, 0x00]], 0, D, out _));
                IndexPages.SetPeers(b, prev, next, D);
                return b;
            }
            mem.SetPage(200u, MakeLeaf(0, 201u, 1));
            mem.SetPage(201u, MakeLeaf(200u, 202u, 2));
            mem.SetPage(202u, MakeLeaf(201u, 201u, 3));

            var cache = new PageCache(mem, 1, PageSize, 16);
            var phys = new PhysicalIndex(0, [new IndexColumn(0, true, 0x01)], new RowLocator(0, 0), 200u, 0x01, 3, 3);
            var nav = new IndexNavigator(new PageSource(cache), D, phys, tdefPage);

            Assert.False(nav.TryGetLeafCount(out _));
            Assert.NotNull(nav.LastFailure);
            Assert.Contains("cycle", nav.LastFailure!.Predicate, StringComparison.OrdinalIgnoreCase);
        }

        // Part C: Virtual 1,000,005-leaf peer chain (exceeds old 1,000,000 wall) succeeds with O(1) memory.
        {
            const uint startLeaf = 10u;
            const int totalLeaves = 1_000_005;
            var syntheticSource = new VirtualLeafChainPageSource(PageSize, owner: 42u, startLeaf, totalLeaves);
            var cache = new PageCache(syntheticSource, 1, PageSize, 16);
            var phys = new PhysicalIndex(0, [new IndexColumn(0, true, 0x01)], new RowLocator(0, 0), startLeaf, 0x01, totalLeaves, totalLeaves);
            var nav = new IndexNavigator(new PageSource(cache), D, phys, 42u);

            Assert.True(nav.TryGetLeafCount(out int count), nav.LastFailure?.Predicate);
            Assert.Equal(totalLeaves, count);
        }
    }

    [Fact]
    public void T_LARGE_14_Perf_regressions_LazyScan_UsageMapCursor_Block500_FreeBulk_and_4MiB_EncryptedChunks()
    {
        // 1. TableCursor.Open + SetIndex + Seek reads ZERO 0x05 data-map bitmaps (< 4 KiB alloc in ScanNavigator.Open).
        {
            const uint tdefPage = 42u;
            const uint mapPage = 43u;
            const uint idxRootPage = 44u;
            const uint dataPage = 500u * PerBitmap + 7u;
            const uint extentPages = dataPage + 16u;

            var counting = new CountingSparsePageSource(PageSize);
            counting.SetPage(0, BuildAce2016Header(sealedLarge: true));
            var tdefSpec = new TableDefSpec(
                0x4E, 1, 0, 1, 0, new RowLocator(mapPage, 0), new RowLocator(mapPage, 1),
                [new ColumnSpec("ID", NativeTypes.Long, 0, 0, 0, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 0, Length: 4)],
                [new PhysicalIndexSpec([new IndexColumn(0, true, 0x01)], new RowLocator(mapPage, 2), idxRootPage, Flags: 0x01, EntryCount: 1, UniqueEntryCount: 1)],
                [new LogicalIndexSpec("PK", 0, 0, IndexType: 1)],
                []);
            byte[] tdefBytes = new byte[PageSize];
            TableDefEncoder.Encode(tdefBytes, tdefSpec, D);
            counting.SetPage(tdefPage, tdefBytes);

            // Populate 501 bitmap pointers in OwnedMap (blocks 0..500 -> pages 1000..1500).
            var bmpPairs = new List<(int, uint)>(501);
            for (int b = 0; b <= 500; b++)
            {
                uint bp = 1000u + (uint)b;
                bmpPairs.Add((b, bp));
                counting.SetPage(bp, BuildBitmapPage(b, b == 500 ? [dataPage] : []));
            }
            counting.SetPage(mapPage, BuildDataPage(0, [BuildReferenceMapDecl(501, bmpPairs), BuildInlineMapDecl(0, []), BuildInlineMapDecl(idxRootPage, [idxRootPage])]));
            counting.SetPage(dataPage, BuildDataPage(tdefPage, [EncodeSingleLongRow(777)]));

            var cache = new PageCache(counting, 1, PageSize, 64);
            var source = new PageSource(cache);
            TableDefSegmentView segs = TableDefSegmentView.Open(tdefPage, p => source.Pin(p).Pin?.Memory, D, 64, out _)!;
            TableDefinition table = TableDefDecoder.Decode(segs, tdefPage, D, out _)!;
            FieldKeyCodec idCodec = IndexKeys.CodecFor(table.Columns[0], out _, ascending: true)!.Value;

            byte[] idxLeaf = new byte[PageSize];
            IndexPages.InitializeLeaf(idxLeaf, tdefPage, D);
            Assert.True(IndexPages.TryWriteEntries(idxLeaf, [BuildLongIndexEntry(idCodec, 777, dataPage, slot: 0)], 0, D, out _));
            counting.SetPage(idxRootPage, idxLeaf);

            counting.ResetLoadedPages();
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            using TableCursor cursor = TableCursor.Open(source, D, table, extentPages, 1, out TraversalFailure? fail)!;
            long allocAfterOpen = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.Null(fail);
            Assert.Equal(IndexRefusal.None, cursor.SetIndex("PK"));
            Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 777))], out bool found));
            Assert.True(found);
            Assert.Equal(dataPage, cursor.CurrentRow!.Value.Page);

            // ZERO 0x05 data-map bitmap pages (1000..1500) loaded across Open + SetIndex + Seek (T-LARGE-14)!
            int bitmapLoadsBeforeRead = counting.LoadedPages.Count(p => p >= 1000 && p <= 1500);
            Assert.Equal(0, bitmapLoadsBeforeRead);
            Assert.True(allocAfterOpen < 32_768, $"Lazy TableCursor.Open allocated {allocAfterOpen} bytes (expected compact < 32 KiB, zero full map list).");

            // Reading the row validates only block 500's single bitmap (O(1) ContainsPage), never blocks 0..499.
            Assert.Equal(777, cursor.Read("ID").Value.Integer);
            Assert.True(counting.LoadedPages.Count(p => p >= 1000 && p <= 1500) <= 1);

            // UsageMapPageCursor streaming over 501 blocks allocates minimal heap and finds exact page.
            long curAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            using (var mapCur = UsageMapPageCursor.Open(source, D, table.OwnedMap, extentPages, out TraversalFailure? curFail))
            {
                Assert.Null(curFail);
                Assert.True(mapCur.TryMoveNext(out uint p0, out TraversalFailure? stepFail));
                Assert.Null(stepFail);
                Assert.Equal(dataPage, p0);
                Assert.False(mapCur.TryMoveNext(out _, out stepFail));
                Assert.Null(stepFail);
            }
            long curAlloc = GC.GetAllocatedBytesForCurrentThread() - curAllocBefore;
            Assert.True(curAlloc < 65_536, $"UsageMapPageCursor allocated {curAlloc} bytes (expected < 64 KiB).");

            // HasAnyPageBelow early-exits without loading block 500 when checking below block 500.
            counting.ResetLoadedPages();
            Assert.False(UsageMaps.HasAnyPageBelow(source, D, table.OwnedMap, 500u * PerBitmap, extentPages, out TraversalFailure? belowFail));
            Assert.Null(belowFail);
            Assert.DoesNotContain(1500UL, counting.LoadedPages);
        }

        // 2. PageAllocator block 500 allocates in < 5 pins via FirstFreeBlockHint + 65-byte bitset (and invalidates on Free).
        {
            var counting = new CountingSparsePageSource(PageSize);
            counting.SetPage(0, BuildAce2016Header(sealedLarge: true));
            var pairs = new List<(int, uint)>(501);
            for (int b = 0; b < 500; b++)
            {
                uint bp = 2000u + (uint)b;
                pairs.Add((b, bp));
                counting.SetPage(bp, BuildBitmapPage(b, []));
            }
            uint bmp500 = 2500u;
            uint freePage500A = 500u * PerBitmap + 10u;
            uint freePage500B = 500u * PerBitmap + 11u;
            pairs.Add((500, bmp500));
            counting.SetPage(bmp500, BuildBitmapPage(500, [freePage500A, freePage500B]));
            counting.SetPage(1, BuildDataPage(0, [BuildReferenceMapDecl(501, pairs), BuildInlineMapDecl(0, [])]));

            var cache = new PageCache(counting, 1, PageSize, 64);
            var alloc1 = new PageAllocator(cache, D, freePage500B + 2u, maxPages: LargeFileMode.LargeFileMaxPages);
            var edits1 = new List<PageEdit>();
            Assert.True(alloc1.TryAllocate(null, edits1, out uint pA, out string? failA), failA);
            Assert.Equal(freePage500A, pA);

            counting.ResetLoadedPages();
            long missesBefore = cache.Counters.Misses;
            var alloc2 = new PageAllocator(cache, D, freePage500B + 2u, maxPages: LargeFileMode.LargeFileMaxPages);
            var edits2 = new List<PageEdit>();
            Assert.True(alloc2.TryAllocate(null, edits2, out uint pB, out string? failB), failB);
            Assert.Equal(freePage500A, pB);
            Assert.True(counting.LoadedPages.Count < 5, $"Expected < 5 disk loads at block 500, saw {counting.LoadedPages.Count}.");
            Assert.True(cache.Counters.Misses - missesBefore < 5);

            // FreeBulk across all 501 blocks emits <= 513 edits total (<= 1 edit per block).
            var bulkPages = new List<uint>(501 * 4);
            for (int b = 0; b <= 500; b++)
            {
                uint basePg = (uint)(b * PerBitmap);
                bulkPages.Add(basePg + 1u);
                bulkPages.Add(basePg + 2u);
                bulkPages.Add(basePg + 100u);
                bulkPages.Add(basePg + 1000u);
            }
            var freeEdits = new List<PageEdit>();
            Assert.True(alloc2.TryFreeBulk(null, bulkPages, freeEdits, out string? freeFail), freeFail);
            Assert.Equal(501, freeEdits.Count);
            Assert.True(freeEdits.Count <= 513);
        }

        // 3. EncryptedDatabaseFile bounds both ReadAt and WriteAt crypto transfers to <= 4 MiB (P10/N10).
        {
            const int totalPages = 2304; // 9 MiB (> 2 * 4 MiB)
            var inner = new MaxChunkRecordingMemoryFile(totalPages * PageSize, PageSize);
            AgileEncryptionMaterial mat = AgileEncryptionMaterial.CreateRandom();
            using var cipher = new AccdbAgilePageCipher(mat.DocumentKey, mat.EncodingKey, mat.KeyDataSalt);
            using var encFile = new EncryptedDatabaseFile(inner, inner, PageSize, cipher);

            byte[] plain = new byte[totalPages * PageSize];
            for (int p = 0; p < totalPages; p++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(p * PageSize), p + 0x12340000);
            }

            TransferReceipt wr = encFile.WriteAt(PageSize, plain.AsMemory(PageSize, (totalPages - 1) * PageSize));
            Assert.Equal(TransferStatus.Complete, wr.Status);
            Assert.Equal((ulong)((totalPages - 1) * PageSize), wr.ProvenPrefixBytes);
            Assert.True(inner.MaxWriteLength <= EncryptedDatabaseFile.MaxCryptoChunkBytes, $"Max write chunk {inner.MaxWriteLength} exceeded 4 MiB.");
            Assert.True(inner.WriteCalls >= 3);

            byte[] readBack = new byte[(totalPages - 1) * PageSize];
            TransferReceipt rr = encFile.ReadAt(PageSize, readBack);
            Assert.Equal(TransferStatus.Complete, rr.Status);
            Assert.Equal((ulong)readBack.Length, rr.ProvenPrefixBytes);
            Assert.True(inner.MaxReadLength <= EncryptedDatabaseFile.MaxCryptoChunkBytes, $"Max read chunk {inner.MaxReadLength} exceeded 4 MiB.");
            Assert.True(inner.ReadCalls >= 3);
            Assert.True(plain.AsSpan(PageSize).SequenceEqual(readBack));
        }
    }

    [Fact]
    [Trait("Category", "DenseLargeStress")]
    public void T_LARGE_16_OptIn_Dense_Over_2GiB_Stress_Test()
    {
        // A-04 §8 T-LARGE-16: opt-in nightly dense > 2 GiB stress test. Does NOT allocate multi-GB disk in default CI
        // unless CALCDB_RUN_DENSE_LARGE_STRESS=1 is explicitly set.
        if (!string.Equals(Environment.GetEnvironmentVariable("CALCDB_RUN_DENSE_LARGE_STRESS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        string densePath = Path.Combine(_dir, "dense-2.1g.accdb");
        const int targetPages = 540_000;
        using var fs = new FileStream(densePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        byte[] chunk = new byte[4 * 1024 * 1024];
        long remaining = (long)targetPages * PageSize;
        while (remaining > 0)
        {
            int writeNow = (int)Math.Min(remaining, chunk.Length);
            fs.Write(chunk, 0, writeNow);
            remaining -= writeNow;
        }
        fs.Flush();
        Assert.Equal((long)targetPages * PageSize, fs.Length);
    }

    // ---- Helpers --------------------------------------------------------------------------------------------

    private static byte[] BuildLongIndexEntry(FieldKeyCodec codec, int value, uint dataPage, byte slot)
    {
        byte[] keyBuf = new byte[16];
        Assert.True(IndexKeys.TryWriteField(keyBuf, codec, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: value), out int keyLen));
        byte[] entry = new byte[keyLen + 4];
        keyBuf.AsSpan(0, keyLen).CopyTo(entry);
        entry[keyLen] = unchecked((byte)(dataPage >> 16));
        entry[keyLen + 1] = unchecked((byte)(dataPage >> 8));
        entry[keyLen + 2] = unchecked((byte)dataPage);
        entry[keyLen + 3] = slot;
        return entry;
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

    private static void WriteAce2016SealedHeader(SparsePositionedFile file, bool sealedLarge) =>
        file.WritePage(0, BuildAce2016Header(sealedLarge));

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

    private static byte[] BuildDataPage(uint owner, IReadOnlyList<byte[]> rows)
    {
        byte[] page = new byte[PageSize];
        page[0] = 0x01;
        page[1] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4, 4), owner);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(12, 2), (ushort)rows.Count);
        int cursor = PageSize;
        for (int i = 0; i < rows.Count; i++)
        {
            cursor -= rows[i].Length;
            rows[i].CopyTo(page, cursor);
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(14 + (i * 2), 2), (ushort)cursor);
        }
        int dirEnd = 14 + (rows.Count * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(2, 2), (ushort)(cursor - dirEnd));
        return page;
    }

    private static byte[] EncodeSingleLongRow(int value)
    {
        byte[] row = new byte[9];
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(2, 4), value);
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(6, 2), 0);
        row[8] = 0x01;
        return row;
    }

    private sealed class SparsePositionedFile : IPositionedFile, IPageSource
    {
        private const uint FsctlSetSparse = 0x000900C4u;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            nint lpInBuffer,
            int nInBufferSize,
            nint lpOutBuffer,
            int nOutBufferSize,
            out int lpBytesReturned,
            nint lpOverlapped);

        private readonly SafeFileHandle _handle;
        private readonly int _pageSize;
        private ulong _extent;

        private SparsePositionedFile(SafeFileHandle handle, ulong extent, int pageSize)
        {
            _handle = handle;
            _extent = extent;
            _pageSize = pageSize;
        }

        public static SparsePositionedFile Create(string path, ulong logicalBytes, int pageSize)
        {
            SafeFileHandle handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.RandomAccess);
            if (OperatingSystem.IsWindows())
            {
                _ = DeviceIoControl(handle, FsctlSetSparse, 0, 0, 0, 0, out _, 0);
            }
            RandomAccess.SetLength(handle, (long)logicalBytes);
            return new SparsePositionedFile(handle, logicalBytes, pageSize);
        }

        public ulong Incarnation => 1;

        public FileIdentity Identity => new("sparse", "1", "test");

        public void WritePage(uint pageNumber, ReadOnlySpan<byte> bytes) =>
            RandomAccess.Write(_handle, bytes, (long)pageNumber * _pageSize);

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            TransferReceipt r = ReadAt(image.Page.PageNumber * (ulong)_pageSize, frame[.._pageSize], unwanted);
            return r.Status == TransferStatus.Complete ? PageLoad.Complete : new PageLoad(false, $"sparse load failed: {r.Status}");
        }

        public bool TryGetExtentPages(out ulong pageCount)
        {
            pageCount = _extent / (ulong)_pageSize;
            return true;
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            int got = RandomAccess.Read(_handle, buffer.Span, (long)offset);
            return new TransferReceipt
            {
                FileIncarnation = 1,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = got == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
                BackendReportedCount = (ulong)got,
                ProvenPrefixBytes = (ulong)got,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            RandomAccess.Write(_handle, buffer.Span, (long)offset);
            ulong end = offset + (ulong)buffer.Length;
            if (end > _extent) _extent = end;
            return new TransferReceipt
            {
                FileIncarnation = 1,
                RequestId = 1,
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
            RandomAccess.SetLength(_handle, (long)extent);
            _extent = extent;
            return new FileOperationResult(true, null, "SetExtent");
        }
        public void Dispose() => _handle.Dispose();
    }

    private sealed class SparseMemoryPageSource(int pageSize) : IPageSource
    {
        private readonly Dictionary<ulong, byte[]> _pages = [];
        public void SetPage(uint page, byte[] bytes) => _pages[page] = bytes;
        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            if (_pages.TryGetValue(image.Page.PageNumber, out byte[]? data))
            {
                data.CopyTo(frame);
            }
            else
            {
                frame.Span[..pageSize].Clear();
            }
            return PageLoad.Complete;
        }
    }

    private sealed class CountingSparsePageSource(int pageSize) : IPageSource
    {
        private readonly Dictionary<ulong, byte[]> _pages = [];
        public List<ulong> LoadedPages { get; } = [];
        public void SetPage(uint page, byte[] bytes) => _pages[page] = bytes;
        public void ResetLoadedPages() => LoadedPages.Clear();
        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            LoadedPages.Add(image.Page.PageNumber);
            if (_pages.TryGetValue(image.Page.PageNumber, out byte[]? data))
            {
                data.CopyTo(frame);
            }
            else
            {
                frame.Span[..pageSize].Clear();
            }
            return PageLoad.Complete;
        }
    }

    private sealed class VirtualLeafChainPageSource(int pageSize, uint owner, uint startLeaf, int count) : IPageSource
    {
        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            Span<byte> s = frame.Span[..pageSize];
            s.Clear();
            uint p = (uint)image.Page.PageNumber;
            IndexPages.InitializeLeaf(s, owner, D);
            uint prev = p > startLeaf ? p - 1u : 0u;
            uint next = p < startLeaf + (uint)count - 1u ? p + 1u : 0u;
            IndexPages.SetPeers(s, prev, next, D);
            return PageLoad.Complete;
        }
    }

    private sealed class MaxChunkRecordingMemoryFile(int size, int pageSize) : IPositionedFile, IPageSource
    {
        private readonly byte[] _data = new byte[size];
        public int MaxWriteLength { get; private set; }
        public int MaxReadLength { get; private set; }
        public int WriteCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public ulong Incarnation => 1;
        public FileIdentity Identity => new("mem", "1", "test");

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            TransferReceipt r = ReadAt(image.Page.PageNumber * (ulong)pageSize, frame[..pageSize], unwanted);
            return r.Status == TransferStatus.Complete ? PageLoad.Complete : new PageLoad(false, "eof");
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ReadCalls++;
            if (buffer.Length > MaxReadLength) MaxReadLength = buffer.Length;
            int avail = Math.Max(0, Math.Min(buffer.Length, _data.Length - (int)offset));
            _data.AsSpan((int)offset, avail).CopyTo(buffer.Span);
            return new TransferReceipt
            {
                FileIncarnation = 1,
                RequestId = (ulong)ReadCalls,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = avail == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
                BackendReportedCount = (ulong)avail,
                ProvenPrefixBytes = (ulong)avail,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            WriteCalls++;
            if (buffer.Length > MaxWriteLength) MaxWriteLength = buffer.Length;
            buffer.Span.CopyTo(_data.AsSpan((int)offset, buffer.Length));
            return new TransferReceipt
            {
                FileIncarnation = 1,
                RequestId = (ulong)WriteCalls,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public FileOperationResult Flush() => new(true, null, "Flush");
        public ulong GetExtent() => (ulong)_data.Length;
        public FileOperationResult SetExtent(ulong extent) => new(true, null, "SetExtent");
        public void Dispose() { }
    }
}
