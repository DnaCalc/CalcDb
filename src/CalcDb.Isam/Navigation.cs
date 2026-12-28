using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Storage;
using System.Numerics;

namespace CalcDb.Isam;

/// <summary>
/// A retained row identity (II-07 §2): the opened file and table incarnations and the root locator. The root, not the
/// final body, is the identity: relocation of the body does not change it.
/// </summary>
public readonly record struct RowToken(ulong FileIncarnation, ulong TableIncarnation, RowId Root);

/// <summary>
/// The table-type bookmark (R-CURSOR-1 CUR-ID): four bytes, the slot then the page as a 24-bit little-endian number,
/// that is the root's ordinary row locator. Observed on ACE for a 2048-row table (q/id-bookmark-bytes-by-row:
/// 003e0000 at the first row, 024c0000 at ordinal 254, 0db50000 at the last) and identical under different indexes.
/// </summary>
public static class TableBookmark
{
    public static byte[] Encode(RowId root)
    {
        if (root.Page > LargeFileMode.LargeFileMaxPageNumber)
        {
            throw new InvalidOperationException($"TableBookmark page {root.Page} exceeds 24-bit ceiling {LargeFileMode.LargeFileMaxPageNumber} (0x00FF_FFFF; A-04 §4.1).");
        }
        return [root.Row, (byte)root.Page, (byte)(root.Page >> 8), (byte)(root.Page >> 16)];
    }

    public static RowId? Decode(ReadOnlySpan<byte> bookmark) => bookmark.Length == 4 ? RowId.From(RowLocator.Decode(bookmark)) : null;
}

/// <summary>
/// The dynaset and snapshot bookmark (R-CURSOR-1 CUR-ID): four bytes, a 32-bit little-endian number. The keyset is numbered
/// in blocks of 453 occurrences, each block taking 512 numbers: number = base + (ordinal div 453) * 512 + ordinal mod 453.
/// Observed on ACE: dynaset row 1 = 00020000, row 2 = 01020000 (c1/id-bookmark-shape); ordinals 254 to 256 = fe020000,
/// ff020000, 00030000 (q/id-bookmark-bytes-by-row); 100 to 400 = 64020000 to 90030000, 500 = 2f040000, 2047 = eb0a0000
/// (q2/id-bookmark-number-map); ordinal 452 = c4030000 and 453 = 00040000, 906 = 00060000, 1359 = 00080000, 1812 =
/// 000a0000 (r-q6-bookmarks/dynaset-number-steps). A row keeps its number across a key change, growth and an external
/// delete (c1/id-key-change, id-relocation, id-delete-reinsert), and Requery numbers the new keyset again
/// (c1/life-requery). A number that names no occurrence is 3159 (c1b/clone-bookmark-sharing,
/// q/id-bookmark-assign-deleted-and-beyond, q2/id-bookmark-requery-populated).
/// <para>The base: <see cref="FirstBase"/> (0x0200) for every table-opened dynaset regardless of open neighbours
/// (r-cursor-1/id-bookmark-shape, r-fix-cursor-dao/id-bookmark-assign-fresh, r-cursor-1b/clone-bookmark-sharing,
/// r-q6-bookmarks/snapshot-base-neighbours, r-q24-bookmarks/q4-dyn-beside-snap-0300,
/// r-q24-bookmarks/q4-dyn-beside-forwardonly, r-q24-bookmarks/q4-dyn-beside-select-dynaset,
/// r-q24-bookmarks/q4-dyn-beside-select-snapshot, r-q24-bookmarks/r2-q4-dyn-beside-big-snapshot) and for every
/// 1- or 2-column all-LONG (including COUNTER, indexed or unindexed) table snapshot beside any neighbour
/// (r-q6-bookmarks/first-snapshot-columns-longs-1, r-q6-bookmarks/first-snapshot-columns-longs-2,
/// r-q6-bookmarks/snapshot-base-neighbours, r-q24-bookmarks/q2-snap-long1-beside-moved-dynaset,
/// r-q24-bookmarks/q2-snap-long2-beside-dynaset, r-q24-bookmarks/r2-q2-snap-long1-beside-fo-query-snapw,
/// r-q24-bookmarks/r2-q2-snap-long2-beside-fo-query-snapw, r-q24-bookmarks/q3-schema-idx-long1-nonunique,
/// r-q24-bookmarks/q3-schema-idx-long1-pk, r-q24-bookmarks/q3-schema-idx-long2-pk,
/// r-q24-bookmarks/r2-q3-1col-counter, r-q24-bookmarks/r2-q3-2col-counter-long). Every other table snapshot over a
/// recorded schema numbers from <see cref="SnapshotBaseForSlot"/> (<c>0x0300 + 0x0300 * slot</c>) where <c>slot</c>
/// is the lowest free slot in ACE's per-engine temp-page allocator occupied by open table-opened dynaset and snapshot
/// families (r-q24-bookmarks/q1-snap-w-alone, r-q24-bookmarks/q1a-snap-w-beside-dynaset-unmoved,
/// r-q24-bookmarks/q1b-snap-w-beside-2-dynasets, r-q24-bookmarks/q1c-snap-w-beside-snapshot,
/// r-q24-bookmarks/r2-q1-gap-reuse, r-cursor-1/life-requery 0x0600 -> 0x0300,
/// r-cursor-1b/clone-bookmark-sharing 0x0900) or from <see cref="SnapshotBaseForFirstDataPage"/> when a fully
/// populated multi-page neighbour shifts the allocator's first data page
/// (r-q24-bookmarks/r2-q1-snap-t-beside-big-dynaset 0x0a00, r-q24-bookmarks/r2-q1-snap-t-beside-big-snapshot 0x4200).
/// Unrecorded schemas (DECIMAL, VARBINARY) and snapshots opened beside a partially populated or unrecorded multi-page
/// neighbour pass no base, whose bookmarks are then NotObserved.</para>
/// </summary>
public static class KeysetBookmark
{
    /// <summary>The base of a table-opened dynaset and of a 1- or 2-column all-LONG table snapshot.</summary>
    public const uint FirstBase = 0x0200;

    /// <summary>The base of a slot-0 snapshot over any other recorded table schema.</summary>
    public const uint SnapshotBase = 0x0300;

    /// <summary>Per-slot stride of ACE's per-engine temp-page allocator for 0x0300-class snapshots (r-q24-bookmarks/q1a-snap-w-beside-dynaset-unmoved, r-q24-bookmarks/q1b-snap-w-beside-2-dynasets, r-q24-bookmarks/r2-q1-gap-reuse).</summary>
    public const uint SnapshotSlotStep = 0x0300;

    /// <summary>Occurrences per numbering block, and the numbers each block takes.</summary>
    public const int BlockEntries = 453, BlockNumbers = 512;

    /// <summary>Snapshot bookmark base for temp-page allocator slot <paramref name="slot"/> (0 -> 0x0300, 1 -> 0x0600, 2 -> 0x0900).</summary>
    public static uint SnapshotBaseForSlot(int slot) => SnapshotBase + (uint)slot * SnapshotSlotStep;

    /// <summary>
    /// Snapshot bookmark base for temp-DB first data page <paramref name="firstDataPage"/>
    /// (page 3 -> 0x0300, page 6 -> 0x0600, page 10 -> 0x0a00, page 66 -> 0x4200;
    /// r-q24-bookmarks/r2-q1-snap-t-beside-big-dynaset, r-q24-bookmarks/r2-q1-snap-t-beside-big-snapshot).
    /// </summary>
    public static uint SnapshotBaseForFirstDataPage(uint firstDataPage)
    {
        if (firstDataPage > LargeFileMode.LargeFileMaxPageNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(firstDataPage), firstDataPage, $"Snapshot first data page {firstDataPage} exceeds 24-bit ceiling {LargeFileMode.LargeFileMaxPageNumber} (A-04 §6.3).");
        }
        return firstDataPage << 8;
    }

    public static byte[] Encode(uint @base, int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        long number64 = (long)@base + ((long)(ordinal / BlockEntries) * BlockNumbers) + (ordinal % BlockEntries);
        if (number64 > uint.MaxValue)
        {
            throw new OverflowException($"KeysetBookmark ordinal {ordinal} from base 0x{@base:X8} overflows 32-bit bookmark space (A-04 §6.3 N17).");
        }
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)number64);
        return bytes;
    }

    /// <summary>
    /// The keyset ordinal a bookmark names, or null when it is not four bytes, is below the base, or falls in a block's
    /// unused numbers.
    /// </summary>
    public static int? Decode(ReadOnlySpan<byte> bookmark, uint @base)
    {
        if (bookmark.Length != 4)
        {
            return null;
        }
        uint number = BinaryPrimitives.ReadUInt32LittleEndian(bookmark);
        if (number < @base)
        {
            return null;
        }
        uint offset = number - @base, block = offset / BlockNumbers, within = offset % BlockNumbers;
        long ordinal = (long)block * BlockEntries + within;
        return within < BlockEntries && ordinal <= int.MaxValue ? (int)ordinal : null;
    }
}

/// <summary>
/// Root traversal over a table's owned data pages, forward and reverse (II-07 §3, NextRoot; A-04 §6.3, P2, T-LARGE-14).
/// It skips deleted roots and empty pages, counts every page and slot it inspects, and yields roots, not bodies: an
/// overflow body (deleted-marked) is never a candidate of its own. The validated usage-map declaration is read once at
/// construction without touching any indirect <c>0x05</c> bitmap page (<c>&lt; 4 KiB</c> allocation), and bitmap blocks
/// are streamed lazily on demand via 64-bit bit-scans.
/// </summary>
public sealed class ScanNavigator : IDisposable
{
    private readonly PageSource _source;
    private readonly SourceHold _hold;
    private readonly SourceHold _bitmapHold;
    private readonly FormatDescriptor _d;
    private readonly ValidatedMapDeclaration _map;
    private readonly ulong _pageCount;
    private readonly uint _owner;
    private readonly long _perBitmap;
    private ushort[]? _blockCounts;
    private int _totalOwnedPages = -1;
    private ulong _summarySerial;
    private PrivateOverlay? _summaryOverlay;

    private ScanNavigator(PageSource source, FormatDescriptor d, ValidatedMapDeclaration map, ulong pageCount, uint owner)
    {
        _source = source;
        _hold = new SourceHold(source);
        _bitmapHold = new SourceHold(source);
        _d = d;
        _map = map;
        _pageCount = pageCount;
        _owner = owner;
        _perBitmap = (long)(d.PageSize - d.Map.BitmapPageBodyOffset) * 8;
    }

    /// <summary>The navigator's active page hold, so a paired <see cref="RowBinding"/> can borrow the pinned page without re-pinning.</summary>
    internal SourceHold Hold => _hold;

    /// <summary>True when this table's owned map is a <c>Type 0x01</c> indirect bitmap-reference map.</summary>
    internal bool IsReferenceMap => _map.IsReference;

    /// <summary>
    /// Validates every indirect <c>0x05</c> bitmap page referenced by this table's ownership map without allocating a
    /// page list (preserving full-map corruption detection on empty indexed fast-paths; Wave 8 × W-13 M3).
    /// </summary>
    public bool ValidateAllBitmapBlocks(out TraversalFailure? failure)
    {
        failure = null;
        if (!_map.IsReference)
        {
            return true;
        }
        return UsageMaps.TryContainsValidatedPage(_source, _d, _map.Map, _pageCount, 0, out _, out failure);
    }

    public long PageVisits { get; private set; }

    public long SlotInspections { get; private set; }

    public static ScanNavigator? Open(PageSource source, FormatDescriptor d, TableDefinition table, ulong pageCount, out TraversalFailure? failure)
    {
        RowLocator effectiveOwned = Transactions.UsageMapRelocator.ResolveEffectiveMapLocator(table, table.OwnedMap, source.Cache, d, source.Overlay, edits: null);
        ValidatedMapDeclaration? map = UsageMaps.ReadValidated(source, d, effectiveOwned, pageCount, out failure);
        return map is null ? null : new ScanNavigator(source, d, map, pageCount, table.FirstPage);
    }

    /// <summary>The first root after <paramref name="after"/> (or the first of the table when null), or null at the end.</summary>
    public RowId? Next(RowId? after, out TraversalFailure? failure) => Step(after, forward: true, out failure);

    /// <summary>The last root before <paramref name="before"/> (or the last of the table when null), or null at the start.</summary>
    public RowId? Previous(RowId? before, out TraversalFailure? failure) => Step(before, forward: false, out failure);

    private RowId? Step(RowId? anchor, bool forward, out TraversalFailure? failure)
    {
        failure = null;
        uint page;
        int slot;
        if (anchor is { } a)
        {
            if (a.Page >= _pageCount || !_map.ContainsPage(_source, _d, a.Page, out _, out failure, _bitmapHold))
            {
                failure ??= new TraversalFailure($"anchor page {a.Page} is not an owned page of this table", a);
                return null;
            }
            page = a.Page;
            slot = forward ? a.Row + 1 : a.Row - 1;
        }
        else
        {
            if (!TryBoundaryOwnedPage(first: forward, out page, out failure))
            {
                return null;
            }
            slot = forward ? 0 : int.MaxValue;
        }

        while (true)
        {
            // The scan stays on a page for many steps: the hold re-pins via a value-type lease only when the page changes (task 6p9q, perf-pagepin-struct).
            if (!_hold.TryGetBytes(page, out ReadOnlyMemory<byte> mem, out _, out _))
            {
                failure = new TraversalFailure($"page {page} could not be pinned", new RowId(page, 0));
                return null;
            }
            ReadOnlySpan<byte> bytes = mem.Span;
            if (Ours(bytes))
            {
                PageVisits++;
                int count = Math.Min((int)_d.DataPage.RowCount.Read(bytes), _d.DataPage.ReaderSlotCapacity);
                if (!forward && slot == int.MaxValue)
                {
                    slot = count - 1;
                }
                // Re-test exhaustion before taking any slot: an empty page has none (II-07 §3).
                while (slot >= 0 && slot < count)
                {
                    SlotInspections++;
                    SlotView? view = DataPages.CheckedSlot(bytes, slot, _d, out string? slotFailure);
                    if (view is not { } v)
                    {
                        failure = new TraversalFailure(slotFailure!, new RowId(page, (byte)slot));
                        return null;
                    }
                    if (!v.Deleted)
                    {
                        return new RowId(page, (byte)slot);
                    }
                    slot += forward ? 1 : -1;
                }
            }
            bool moved = forward
                ? TryNextOwnedPage(page, out page, out failure)
                : TryPreviousOwnedPage(page, out page, out failure);
            if (!moved)
            {
                return null;
            }
            slot = forward ? 0 : int.MaxValue;
        }
    }

    /// <summary>Release the held pages.</summary>
    public void Dispose()
    {
        _hold.Dispose();
        _bitmapHold.Dispose();
    }

    /// <summary>The number of data pages in the table's usage map, empty ones included (the PercentPosition scale, CUR-POP).</summary>
    public int PageCount
    {
        get
        {
            EnsureBlockSummary(out _);
            return Math.Max(_totalOwnedPages, 0);
        }
    }

    /// <summary>
    /// A row's storage position (R-CURSOR-1 CUR-POP, r-cursor-1-pct/getter-walk-*): the ordinal of its page among the
    /// usage map's pages, its rank among that page's live rows, and the page's live row count. Null with a failure when
    /// the row is not on an owned page or the page cannot be read.
    /// </summary>
    public (int Ordinal, int Rank, int Live)? PagePosition(RowId row, out TraversalFailure? failure)
    {
        int ordinal = OrdinalOfPage(row.Page, out failure);
        if (ordinal < 0)
        {
            failure ??= new TraversalFailure($"page {row.Page} is not an owned page of this table", row);
            return null;
        }
        return LiveRowsForPage(row.Page, row.Row, out int rank, out failure) is int live ? (ordinal, rank, live) : null;
    }

    /// <summary>
    /// The live row of rank <paramref name="rank"/> on the page of this ordinal. When the page has no row of that rank,
    /// the first live row after the page, or null at the end of the table.
    /// </summary>
    public RowId? RowAtRank(int ordinal, int rank, out TraversalFailure? failure)
    {
        failure = null;
        if (!TryPageAtOrdinal(ordinal, out uint page, out failure))
        {
            return null;
        }
        if (!_hold.TryGetBytes(page, out ReadOnlyMemory<byte> mem, out _, out _))
        {
            failure = new TraversalFailure($"page {page} could not be pinned", new RowId(page, 0));
            return null;
        }
        ReadOnlySpan<byte> bytes = mem.Span;
        int count = Ours(bytes) ? Math.Min((int)_d.DataPage.RowCount.Read(bytes), _d.DataPage.ReaderSlotCapacity) : 0;
        int seen = 0;
        for (int slot = 0; slot < count; slot++)
        {
            SlotView? view = DataPages.CheckedSlot(bytes, slot, _d, out string? slotFailure);
            if (view is not { } v)
            {
                failure = new TraversalFailure(slotFailure!, new RowId(page, (byte)slot));
                return null;
            }
            if (!v.Deleted && seen++ == rank)
            {
                return new RowId(page, (byte)slot);
            }
        }
        // The first live row after this page: a forward step from its last slot (an empty page has none to anchor on).
        return ordinal + 1 < PageCount ? Next(new RowId(page, byte.MaxValue), out failure) : null;
    }

    /// <summary>The live rows of the page of this ordinal.</summary>
    public int? LiveCount(int ordinal, out TraversalFailure? failure)
    {
        if (!TryPageAtOrdinal(ordinal, out uint page, out failure))
        {
            return null;
        }
        return LiveRowsForPage(page, 0, out _, out failure);
    }

    /// <summary>The live rows of <paramref name="page"/>, and how many of them lie before <paramref name="slot"/>.</summary>
    private int? LiveRowsForPage(uint page, int slot, out int before, out TraversalFailure? failure)
    {
        failure = null;
        before = 0;
        if (!_hold.TryGetBytes(page, out ReadOnlyMemory<byte> mem, out _, out _))
        {
            failure = new TraversalFailure($"page {page} could not be pinned", new RowId(page, 0));
            return null;
        }
        ReadOnlySpan<byte> bytes = mem.Span;
        if (!Ours(bytes))
        {
            return 0;
        }
        int count = Math.Min((int)_d.DataPage.RowCount.Read(bytes), _d.DataPage.ReaderSlotCapacity);
        int live = 0;
        for (int s = 0; s < count; s++)
        {
            SlotView? view = DataPages.CheckedSlot(bytes, s, _d, out string? slotFailure);
            if (view is not { } v)
            {
                failure = new TraversalFailure(slotFailure!, new RowId(page, (byte)s));
                return null;
            }
            if (!v.Deleted)
            {
                live++;
                before += s < slot ? 1 : 0;
            }
        }
        return live;
    }

    private bool Ours(ReadOnlySpan<byte> bytes) => bytes[0] == 0x01 && !DataPages.IsLvalPage(bytes, _d) && _d.DataPage.Owner.Read(bytes) == _owner;

    private bool TryGetBitmapBody(uint bmpPage, out ReadOnlySpan<byte> body, out TraversalFailure? failure)
    {
        failure = null;
        ReadOnlyMemory<byte> mem;
        if (_source.TryGetWorkingPage(bmpPage, out byte[]? working))
        {
            mem = working!;
        }
        else if (!_bitmapHold.TryGetBytes(bmpPage, out mem, out _, out _))
        {
            body = default;
            failure = new TraversalFailure($"bitmap page {bmpPage} could not be pinned", RowId.From(_map.Map));
            return false;
        }
        if (!UsageMaps.IsValidBitmapPageHeader(mem.Span, _d))
        {
            body = default;
            failure = new TraversalFailure($"bitmap page {bmpPage} does not carry a valid 0x05/0x01 usage-map bitmap header", RowId.From(_map.Map));
            return false;
        }
        body = mem.Span[_d.Map.BitmapPageBodyOffset..];
        return true;
    }

    private bool TryBoundaryOwnedPage(bool first, out uint page, out TraversalFailure? failure)
    {
        page = 0;
        failure = null;
        if (_pageCount == 0 || _map.IsUnrestricted)
        {
            return false;
        }
        if (_map.IsInline)
        {
            long limitBits = ValidBitsForBase(_map.InlineBase, _map.InlineBitmap.Length * 8L);
            if (limitBits <= 0)
            {
                return false;
            }
            int bit = first
                ? FindFirstSetBit(_map.InlineBitmap, 0, (int)limitBits)
                : FindLastSetBit(_map.InlineBitmap, (int)limitBits - 1);
            if (bit < 0)
            {
                return false;
            }
            page = _map.InlineBase + (uint)bit;
            return true;
        }

        ReadOnlySpan<uint> ptrs = _map.BitmapPages;
        if (first)
        {
            for (int b = 0; b < ptrs.Length; b++)
            {
                long basePage = b * _perBitmap;
                if ((ulong)basePage >= _pageCount)
                {
                    break;
                }
                uint bmpPage = ptrs[b];
                if (bmpPage == 0)
                {
                    continue;
                }
                if (!TryGetBitmapBody(bmpPage, out ReadOnlySpan<byte> body, out failure))
                {
                    return false;
                }
                int limitBits = (int)ValidBitsForBase(basePage, _perBitmap);
                int bit = FindFirstSetBit(body, 0, limitBits);
                if (bit >= 0)
                {
                    page = (uint)(basePage + bit);
                    return true;
                }
            }
            return false;
        }
        else
        {
            int maxBlock = (int)Math.Min(ptrs.Length - 1L, (long)((_pageCount - 1UL) / (ulong)_perBitmap));
            for (int b = maxBlock; b >= 0; b--)
            {
                uint bmpPage = ptrs[b];
                if (bmpPage == 0)
                {
                    continue;
                }
                if (!TryGetBitmapBody(bmpPage, out ReadOnlySpan<byte> body, out failure))
                {
                    return false;
                }
                long basePage = b * _perBitmap;
                int limitBits = (int)ValidBitsForBase(basePage, _perBitmap);
                int bit = FindLastSetBit(body, limitBits - 1);
                if (bit >= 0)
                {
                    page = (uint)(basePage + bit);
                    return true;
                }
            }
            return false;
        }
    }

    private bool TryNextOwnedPage(uint afterPage, out uint nextPage, out TraversalFailure? failure)
    {
        nextPage = 0;
        failure = null;
        if ((ulong)afterPage + 1UL >= _pageCount || _map.IsUnrestricted)
        {
            return false;
        }
        if (_map.IsInline)
        {
            long limitBits = ValidBitsForBase(_map.InlineBase, _map.InlineBitmap.Length * 8L);
            long startBit = (long)afterPage + 1L - _map.InlineBase;
            if (startBit < 0) startBit = 0;
            if (startBit >= limitBits)
            {
                return false;
            }
            int bit = FindFirstSetBit(_map.InlineBitmap, (int)startBit, (int)limitBits);
            if (bit < 0)
            {
                return false;
            }
            nextPage = _map.InlineBase + (uint)bit;
            return true;
        }

        ReadOnlySpan<uint> ptrs = _map.BitmapPages;
        ulong target = (ulong)afterPage + 1UL;
        int startBlock = (int)(target / (ulong)_perBitmap);
        int startWithin = (int)(target % (ulong)_perBitmap);
        for (int b = startBlock; b < ptrs.Length; b++)
        {
            long basePage = b * _perBitmap;
            if ((ulong)basePage >= _pageCount)
            {
                break;
            }
            uint bmpPage = ptrs[b];
            if (bmpPage == 0)
            {
                startWithin = 0;
                continue;
            }
            if (!TryGetBitmapBody(bmpPage, out ReadOnlySpan<byte> body, out failure))
            {
                return false;
            }
            int limitBits = (int)ValidBitsForBase(basePage, _perBitmap);
            int bit = FindFirstSetBit(body, b == startBlock ? startWithin : 0, limitBits);
            if (bit >= 0)
            {
                nextPage = (uint)(basePage + bit);
                return true;
            }
            startWithin = 0;
        }
        return false;
    }

    private bool TryPreviousOwnedPage(uint beforePage, out uint prevPage, out TraversalFailure? failure)
    {
        prevPage = 0;
        failure = null;
        if (beforePage == 0 || _pageCount == 0 || _map.IsUnrestricted)
        {
            return false;
        }
        ulong target = Math.Min((ulong)beforePage - 1UL, _pageCount - 1UL);
        if (_map.IsInline)
        {
            if (target < _map.InlineBase)
            {
                return false;
            }
            long limitBits = ValidBitsForBase(_map.InlineBase, _map.InlineBitmap.Length * 8L);
            long maxBit = Math.Min((long)(target - _map.InlineBase), limitBits - 1L);
            if (maxBit < 0)
            {
                return false;
            }
            int bit = FindLastSetBit(_map.InlineBitmap, (int)maxBit);
            if (bit < 0)
            {
                return false;
            }
            prevPage = _map.InlineBase + (uint)bit;
            return true;
        }

        ReadOnlySpan<uint> ptrs = _map.BitmapPages;
        int startBlock = (int)Math.Min(ptrs.Length - 1L, (long)(target / (ulong)_perBitmap));
        for (int b = startBlock; b >= 0; b--)
        {
            uint bmpPage = ptrs[b];
            if (bmpPage == 0)
            {
                continue;
            }
            if (!TryGetBitmapBody(bmpPage, out ReadOnlySpan<byte> body, out failure))
            {
                return false;
            }
            long basePage = b * _perBitmap;
            int limitBits = (int)ValidBitsForBase(basePage, _perBitmap);
            int maxBit = b == (int)(target / (ulong)_perBitmap)
                ? Math.Min((int)(target % (ulong)_perBitmap), limitBits - 1)
                : limitBits - 1;
            int bit = FindLastSetBit(body, maxBit);
            if (bit >= 0)
            {
                prevPage = (uint)(basePage + bit);
                return true;
            }
        }
        return false;
    }

    private bool EnsureBlockSummary(out TraversalFailure? failure)
    {
        failure = null;
        ulong curSerial = _source.Cache.PublishedSerial;
        PrivateOverlay? curOverlay = _source.Overlay;
        if (_totalOwnedPages >= 0
            && curSerial == _summarySerial
            && ReferenceEquals(curOverlay, _summaryOverlay)
            && curOverlay is null)
        {
            return true;
        }
        if (_pageCount == 0 || _map.IsUnrestricted)
        {
            _totalOwnedPages = 0;
            _summarySerial = curSerial;
            _summaryOverlay = curOverlay;
            return true;
        }
        if (_map.IsInline)
        {
            int limitBits = (int)ValidBitsForBase(_map.InlineBase, _map.InlineBitmap.Length * 8L);
            _totalOwnedPages = limitBits > 0 ? PopCountPrefix(_map.InlineBitmap, limitBits) : 0;
            _summarySerial = curSerial;
            _summaryOverlay = curOverlay;
            return true;
        }
        ReadOnlySpan<uint> ptrs = _map.BitmapPages;
        ushort[] counts = _blockCounts is { Length: int len } && len == ptrs.Length ? _blockCounts : new ushort[ptrs.Length];
        Array.Clear(counts);
        int total = 0;
        for (int b = 0; b < ptrs.Length; b++)
        {
            long basePage = b * _perBitmap;
            if ((ulong)basePage >= _pageCount)
            {
                break;
            }
            uint bmpPage = ptrs[b];
            if (bmpPage == 0)
            {
                continue;
            }
            if (!TryGetBitmapBody(bmpPage, out ReadOnlySpan<byte> body, out failure))
            {
                return false;
            }
            int limitBits = (int)ValidBitsForBase(basePage, _perBitmap);
            int pop = PopCountPrefix(body, limitBits);
            counts[b] = (ushort)pop;
            total += pop;
        }
        _blockCounts = counts;
        _totalOwnedPages = total;
        _summarySerial = curSerial;
        _summaryOverlay = curOverlay;
        return true;
    }

    private int OrdinalOfPage(uint page, out TraversalFailure? failure)
    {
        failure = null;
        if (page >= _pageCount || _map.IsUnrestricted)
        {
            return -1;
        }
        if (_map.IsInline)
        {
            if (page < _map.InlineBase)
            {
                return -1;
            }
            int bit = (int)(page - _map.InlineBase);
            int limitBits = (int)ValidBitsForBase(_map.InlineBase, _map.InlineBitmap.Length * 8L);
            if (bit >= limitBits || (_map.InlineBitmap[bit >> 3] & (1 << (bit & 7))) == 0)
            {
                return -1;
            }
            return PopCountPrefix(_map.InlineBitmap, bit);
        }
        if (!EnsureBlockSummary(out failure))
        {
            return -1;
        }
        int block = (int)(page / _perBitmap);
        ReadOnlySpan<uint> ptrs = _map.BitmapPages;
        if (block < 0 || block >= ptrs.Length || ptrs[block] == 0)
        {
            return -1;
        }
        if (!TryGetBitmapBody(ptrs[block], out ReadOnlySpan<byte> body, out failure))
        {
            return -1;
        }
        int within = (int)(page % _perBitmap);
        if ((body[within >> 3] & (1 << (within & 7))) == 0)
        {
            return -1;
        }
        int ordinal = 0;
        ushort[] counts = _blockCounts!;
        for (int b = 0; b < block; b++)
        {
            ordinal += counts[b];
        }
        return ordinal + PopCountPrefix(body, within);
    }

    private bool TryPageAtOrdinal(int ordinal, out uint page, out TraversalFailure? failure)
    {
        page = 0;
        failure = null;
        if (ordinal < 0 || !EnsureBlockSummary(out failure) || ordinal >= _totalOwnedPages)
        {
            return false;
        }
        if (_map.IsInline)
        {
            int limitBits = (int)ValidBitsForBase(_map.InlineBase, _map.InlineBitmap.Length * 8L);
            int bit = FindNthSetBit(_map.InlineBitmap, limitBits, ordinal);
            if (bit < 0)
            {
                return false;
            }
            page = _map.InlineBase + (uint)bit;
            return true;
        }
        ushort[] counts = _blockCounts!;
        int remaining = ordinal;
        for (int b = 0; b < counts.Length; b++)
        {
            int c = counts[b];
            if (remaining >= c)
            {
                remaining -= c;
                continue;
            }
            uint bmpPage = _map.BitmapPages[b];
            if (!TryGetBitmapBody(bmpPage, out ReadOnlySpan<byte> body, out failure))
            {
                return false;
            }
            long basePage = b * _perBitmap;
            int limitBits = (int)ValidBitsForBase(basePage, _perBitmap);
            int bit = FindNthSetBit(body, limitBits, remaining);
            if (bit < 0)
            {
                return false;
            }
            page = (uint)(basePage + bit);
            return true;
        }
        return false;
    }

    private long ValidBitsForBase(long basePage, long maxBits)
    {
        if (basePage < 0 || (ulong)basePage >= _pageCount)
        {
            return 0;
        }
        ulong avail = _pageCount - (ulong)basePage;
        return avail < (ulong)maxBits ? (long)avail : maxBits;
    }

    private static int FindFirstSetBit(ReadOnlySpan<byte> bitmap, int startBit, int limitBits)
    {
        if (startBit >= limitBits)
        {
            return -1;
        }
        int byteIdx = startBit >> 3;
        int bitInByte = startBit & 7;
        int endByte = (limitBits + 7) >> 3;
        if (bitInByte != 0)
        {
            uint masked = (uint)(bitmap[byteIdx] >> bitInByte);
            if (masked != 0)
            {
                int found = startBit + BitOperations.TrailingZeroCount(masked);
                return found < limitBits ? found : -1;
            }
            byteIdx++;
        }
        while (byteIdx + 8 <= endByte)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(byteIdx, 8));
            if (word != 0)
            {
                int found = (byteIdx << 3) + BitOperations.TrailingZeroCount(word);
                return found < limitBits ? found : -1;
            }
            byteIdx += 8;
        }
        for (; byteIdx < endByte; byteIdx++)
        {
            uint b = bitmap[byteIdx];
            if (b != 0)
            {
                int found = (byteIdx << 3) + BitOperations.TrailingZeroCount(b);
                return found < limitBits ? found : -1;
            }
        }
        return -1;
    }

    private static int FindLastSetBit(ReadOnlySpan<byte> bitmap, int maxBit)
    {
        if (maxBit < 0)
        {
            return -1;
        }
        int byteIdx = maxBit >> 3;
        int bitInByte = maxBit & 7;
        uint firstMask = (1u << (bitInByte + 1)) - 1u;
        uint head = bitmap[byteIdx] & firstMask;
        if (head != 0)
        {
            return (byteIdx << 3) + (31 - BitOperations.LeadingZeroCount(head));
        }
        byteIdx--;
        while (byteIdx >= 7)
        {
            int start = byteIdx - 7;
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(start, 8));
            if (word != 0)
            {
                return (start << 3) + (63 - BitOperations.LeadingZeroCount(word));
            }
            byteIdx -= 8;
        }
        for (; byteIdx >= 0; byteIdx--)
        {
            uint b = bitmap[byteIdx];
            if (b != 0)
            {
                return (byteIdx << 3) + (31 - BitOperations.LeadingZeroCount(b));
            }
        }
        return -1;
    }

    private static int PopCountPrefix(ReadOnlySpan<byte> bitmap, int bitCount)
    {
        if (bitCount <= 0)
        {
            return 0;
        }
        int fullBytes = bitCount >> 3;
        int remBits = bitCount & 7;
        int total = 0;
        int i = 0;
        while (i + 8 <= fullBytes)
        {
            total += BitOperations.PopCount(BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(i, 8)));
            i += 8;
        }
        for (; i < fullBytes; i++)
        {
            total += BitOperations.PopCount((uint)bitmap[i]);
        }
        if (remBits != 0)
        {
            uint mask = (1u << remBits) - 1u;
            total += BitOperations.PopCount(bitmap[fullBytes] & mask);
        }
        return total;
    }

    private static int FindNthSetBit(ReadOnlySpan<byte> bitmap, int limitBits, int rank)
    {
        int remaining = rank;
        int endByte = (limitBits + 7) >> 3;
        int byteIdx = 0;
        while (byteIdx + 8 <= endByte)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(byteIdx, 8));
            int pop = BitOperations.PopCount(word);
            if (remaining >= pop)
            {
                remaining -= pop;
                byteIdx += 8;
                continue;
            }
            while (word != 0)
            {
                int tz = BitOperations.TrailingZeroCount(word);
                if (remaining == 0)
                {
                    int bit = (byteIdx << 3) + tz;
                    return bit < limitBits ? bit : -1;
                }
                remaining--;
                word &= word - 1;
            }
            return -1;
        }
        for (; byteIdx < endByte; byteIdx++)
        {
            uint b = bitmap[byteIdx];
            int pop = BitOperations.PopCount(b);
            if (remaining >= pop)
            {
                remaining -= pop;
                continue;
            }
            while (b != 0)
            {
                int tz = BitOperations.TrailingZeroCount(b);
                if (remaining == 0)
                {
                    int bit = (byteIdx << 3) + tz;
                    return bit < limitBits ? bit : -1;
                }
                remaining--;
                b &= b - 1;
            }
            return -1;
        }
        return -1;
    }
}