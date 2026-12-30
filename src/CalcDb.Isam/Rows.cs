using CalcDb.Format;
using CalcDb.Storage;
using System.Buffers.Binary;
using System.Numerics;

namespace CalcDb.Isam;

/// <summary>A row location on a data page: page number and slot.</summary>
public readonly record struct RowId(uint Page, byte Row)
{
    public static RowId From(RowLocator l) => new(l.Page, l.Row);

    public override string ToString() => $"({Page},{Row})";
}

/// <summary>A typed traversal failure: the predicate, the location and its kind (format contradiction or resource limit).</summary>
public sealed record TraversalFailure(string Predicate, RowId? At, bool ResourceLimit = false);

/// <summary>
/// One logical row: its stable root identity and its final data, held by a pin on the data page (II-03 §3.3, II-04
/// §8). The body span is valid only while the view is held; values that outlive it are copied out. A value type owned
/// by one holder, which disposes it once (task 6p9q: binding a row allocates nothing beyond its pin).
/// </summary>
public readonly struct RowView : IDisposable
{
    private readonly PagePin? _pin;
    private readonly ReadOnlyMemory<byte> _borrowedBytes;
    private readonly bool _borrowed;

    internal RowView(RowId root, RowId data, PagePin pin, SlotView slot, bool borrowed, ReadView? view)
    {
        Root = root;
        Data = data;
        _pin = pin;
        _borrowedBytes = default;
        Slot = slot;
        _borrowed = borrowed;
        View = view;
    }

    internal RowView(RowId root, RowId data, ReadOnlyMemory<byte> borrowedBytes, SlotView slot, ReadView? view)
    {
        Root = root;
        Data = data;
        _pin = null;
        _borrowedBytes = borrowedBytes;
        Slot = slot;
        _borrowed = true;
        View = view;
    }

    /// <summary>
    /// The registered read view whose images this row was resolved from, or null for the current images. The row's long
    /// values are read under the same view (<see cref="FieldDecoder"/>), so a row and its LV chains come from one serial.
    /// </summary>
    public ReadView? View { get; }

    /// <summary>The stable root locator: the row's identity, even when its data has moved to an overflow target.</summary>
    public RowId Root { get; }

    /// <summary>Where the row's current data is.</summary>
    public RowId Data { get; }

    public SlotView Slot { get; }

    public ReadOnlySpan<byte> Body => (_borrowed && _pin is null ? _borrowedBytes.Span : _pin!.Bytes).Slice(Slot.Start, Slot.Length);

    /// <summary>Release the view's pin; a view borrowed from a page hold leaves the pin to its hold.</summary>
    public void Dispose()
    {
        if (!_borrowed)
        {
            _pin?.Dispose();
        }
    }
}

/// <summary>Overflow resolution and table scans over the page cache (II-04 §8).</summary>
public static class RowResolver
{
    public const int MaxOverflowHops = 8;

    /// <summary>
    /// Resolve a root to its final data. A root reached by a scan that is deleted yields null with no failure (it is not
    /// a row). An overflow root's first four bytes are the target locator; the target may carry the deleted bit and
    /// still be live data. Hops are bounded and (page, row) cycles detected.
    /// </summary>
    public static RowView? Resolve(PageSource source, FormatDescriptor d, RowId root, out TraversalFailure? failure) => Resolve(source, null, null, null, d, root, out _, out failure);

    /// <summary>
    /// Resolve through a page hold (task 6p9q): the pages come from the hold, and the view borrows the hold's pin, valid
    /// until the hold moves to another page.
    /// </summary>
    internal static RowView? Resolve(SourceHold hold, FormatDescriptor d, RowId root, out TraversalFailure? failure) => Resolve(null, hold, null, null, d, root, out _, out failure);

    /// <summary>
    /// Resolve through <paramref name="hold"/>, reusing an already-held pin from <paramref name="sharedHold"/> when the
    /// resolved page matches its current image (eliminating a duplicate <see cref="PagePin"/> allocation per page during
    /// sequential scans). <paramref name="sharedGeneration"/> is non-zero when the returned <see cref="RowView"/> borrows
    /// <paramref name="sharedHold"/>'s pin.
    /// </summary>
    internal static RowView? Resolve(SourceHold hold, SourceHold? sharedHold, FormatDescriptor d, RowId root, out long sharedGeneration, out TraversalFailure? failure) =>
        Resolve(null, hold, sharedHold, null, d, root, out sharedGeneration, out failure);

    /// <summary>
    /// Resolve under a registered read view (II-03 §3.1): every page of the chain is the image the view's serial selects,
    /// and the view owns its pin. A snapshot reads a row it fixed at an earlier publication serial this way (R-CURSOR-1
    /// CUR-POP, <see cref="SnapshotValues"/>).
    /// </summary>
    public static RowView? Resolve(ReadView view, FormatDescriptor d, RowId root, out TraversalFailure? failure) => Resolve(null, null, null, view, d, root, out _, out failure);

    /// <summary>Exactly one of <paramref name="source"/>, <paramref name="hold"/> and <paramref name="view"/> supplies the pages.</summary>
    private static RowView? Resolve(PageSource? source, SourceHold? hold, SourceHold? sharedHold, ReadView? view, FormatDescriptor d, RowId root, out long sharedGeneration, out TraversalFailure? failure)
    {
        sharedGeneration = 0;
        failure = null;
        // The visited set of a bounded chain: at most MaxOverflowHops + 1 locators, kept on the stack.
        Span<RowId> seen = stackalloc RowId[MaxOverflowHops + 1];
        RowId at = root;
        bool atRoot = true;
        for (int hop = 0; hop <= MaxOverflowHops; hop++)
        {
            if (seen[..hop].Contains(at))
            {
                failure = new TraversalFailure("overflow cycle", at);
                return null;
            }
            seen[hop] = at;
            PagePin? ownedPin = null;
            ReadOnlyMemory<byte> borrowedBytes = default;
            long hopSharedGen = 0;
            if (hold is not null)
            {
                if (sharedHold is not null && sharedHold.TryGetHeld(at.Page, out ReadOnlyMemory<byte> sharedMem, out long gen))
                {
                    borrowedBytes = sharedMem;
                    hopSharedGen = gen;
                }
                else
                {
                    if (!hold.TryGetBytes(at.Page, out ReadOnlyMemory<byte> heldMem, out PinFailureKind? pinFailure, out string? pinDetail))
                    {
                        failure = new TraversalFailure($"page {at.Page}: {pinFailure} {pinDetail}", at);
                        return null;
                    }
                    borrowedBytes = heldMem;
                }
            }
            else
            {
                PinResult pinned = view is not null ? view.Pin(at.Page) : source!.Value.Pin(at.Page);
                if (pinned.Pin is not { } p)
                {
                    failure = new TraversalFailure($"page {at.Page}: {pinned.Failure} {pinned.Detail}", at);
                    return null;
                }
                ownedPin = p;
            }
            ReadOnlySpan<byte> page = ownedPin is not null ? ownedPin.Bytes : borrowedBytes.Span;
            if (atRoot && page[d.DataPage.Kind.Offset] == d.DataPage.ReleasedDataKind)
            {
                // Emptied data page released by row delete when FreeMap held a lower page Q < P
                // (evidence/r-q20-delete-pages/where-empty-all, dynaset-empty-all-asc; evidence/r-q19-growth-open/split-empty-right-leaf, split-empty-left-leaf): all rows on it are deleted.
                ownedPin?.Dispose();
                return null;
            }
            if (page[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(page, d))
            {
                ownedPin?.Dispose();
                failure = new TraversalFailure($"page {at.Page} is not an ordinary data page", at);
                return null;
            }
            SlotView? slot = DataPages.CheckedSlot(page, at.Row, d, out string? slotFailure);
            if (slot is not { } s)
            {
                ownedPin?.Dispose();
                failure = new TraversalFailure(slotFailure!, at);
                return null;
            }
            if (atRoot && s.Deleted)
            {
                ownedPin?.Dispose();
                return null;
            }
            if (!s.Overflow)
            {
                sharedGeneration = hopSharedGen;
                return ownedPin is not null
                    ? new RowView(root, at, ownedPin, s, borrowed: false, view)
                    : new RowView(root, at, borrowedBytes, s, view);
            }
            if (s.Length < 4)
            {
                ownedPin?.Dispose();
                failure = new TraversalFailure($"overflow row of {s.Length} bytes cannot hold a locator", at);
                return null;
            }
            RowLocator next = RowLocator.Decode(page.Slice(s.Start, 4));
            ownedPin?.Dispose();
            at = RowId.From(next);
            atRoot = false;
        }
        failure = new TraversalFailure($"more than {MaxOverflowHops} overflow hops", root, ResourceLimit: true);
        return null;
    }

    /// <summary>
    /// Scan a table's owned data pages in page order and yield each logical row once from its root. Deleted roots are
    /// skipped; overflow targets carry the deleted bit and are reached only through their roots. A page the map lists
    /// that is not this table's data page is reported, not read as rows.
    /// </summary>
    public static IEnumerable<RowView> Scan(PageSource cache, FormatDescriptor d, TableDefinition table, ulong pageCount, List<TraversalFailure> failures)
    {
        IReadOnlyList<uint>? pages = UsageMaps.Pages(cache, d, table.OwnedMap, pageCount, out TraversalFailure? mapFailure);
        if (pages is null)
        {
            failures.Add(mapFailure!);
            yield break;
        }
        foreach (uint pageNumber in pages)
        {
            int slots;
            using (PinLeaseResult pin = cache.PinLease(pageNumber))
            {
                if (!pin.Succeeded)
                {
                    failures.Add(new TraversalFailure($"page {pageNumber} could not be pinned", new RowId(pageNumber, 0)));
                    continue;
                }
                ReadOnlySpan<byte> page = pin.Bytes;
                if (page[0] != 0x01 || DataPages.IsLvalPage(page, d) || d.DataPage.Owner.Read(page) != table.FirstPage)
                {
                    continue; // the owned map can list the table's other pages (LVAL, index); only its data pages hold rows
                }
                slots = Math.Min((int)d.DataPage.RowCount.Read(page), d.DataPage.ReaderSlotCapacity);
            }
            for (int s = 0; s < slots; s++)
            {
                RowView? row = Resolve(cache, d, new RowId(pageNumber, (byte)s), out TraversalFailure? failure);
                if (failure is not null)
                {
                    failures.Add(failure);
                }
                if (row is { } live)
                {
                    yield return live;
                }
            }
        }
    }
}

/// <summary>Usage-map traversal: the pages a map declaration names, bounded by the file's page count (II-03 §1.4).</summary>
public static class UsageMaps
{
    public static IReadOnlyList<uint>? Pages(PageSource cache, FormatDescriptor d, RowLocator map, ulong pageCount, out TraversalFailure? failure)
    {
        failure = null;
        var at = RowId.From(map);
        MapDeclaration? decl;
        using (PinLeaseResult pin = cache.PinLease(map.Page))
        {
            if (!pin.Succeeded)
            {
                failure = new TraversalFailure($"map page {map.Page} could not be pinned", at);
                return null;
            }
            SlotView? slot = DataPages.CheckedSlot(pin.Bytes, map.Row, d, out string? slotFailure);
            if (slot is not { } s)
            {
                failure = new TraversalFailure("map declaration: " + slotFailure, at);
                return null;
            }
            decl = MapDeclaration.Decode(pin.Bytes.Slice(s.Start, s.Length), d, out string? declFailure);
            if (decl is null)
            {
                failure = new TraversalFailure("map declaration: " + declFailure, at);
                return null;
            }
        }
        var pages = new List<uint>();
        if (decl.IsInline)
        {
            AppendBitmapPages(decl.InlineBitmap, decl.InlineBase, pageCount, pages);
            return pages;
        }
        long perBitmap = (long)(d.PageSize - d.Map.BitmapPageBodyOffset) * 8;
        HashSet<uint>? seenBitmaps = decl.BitmapPages.Count > 1 ? [] : null;
        for (int block = 0; block < decl.BitmapPages.Count; block++)
        {
            uint bitmapPage = decl.BitmapPages[block];
            if (bitmapPage == 0)
            {
                continue; // a missing block: no pages in this group
            }
            if (bitmapPage == map.Page)
            {
                failure = new TraversalFailure($"usage map references its own map page {bitmapPage} as a bitmap page", at);
                return null;
            }
            if (seenBitmaps is not null && !seenBitmaps.Add(bitmapPage))
            {
                failure = new TraversalFailure($"usage map references duplicate bitmap page {bitmapPage}", at);
                return null;
            }
            if (bitmapPage >= pageCount)
            {
                failure = new TraversalFailure($"bitmap page {bitmapPage} is beyond the file", at);
                return null;
            }
            using PinLeaseResult pin = cache.PinLease(bitmapPage);
            if (!pin.Succeeded)
            {
                failure = new TraversalFailure($"bitmap page {bitmapPage} could not be pinned", at);
                return null;
            }
            if (!HasValidBitmapHeader(pin.Bytes, d))
            {
                failure = new TraversalFailure($"bitmap page {bitmapPage} does not carry a valid 0x05/0x01 usage-map bitmap header", at);
                return null;
            }
            AppendBitmapPages(pin.Bytes[d.Map.BitmapPageBodyOffset..], block * perBitmap, pageCount, pages);
        }
        return pages;
    }

    private static void AppendBitmapPages(ReadOnlySpan<byte> bitmap, long basePage, ulong pageCount, List<uint> pages)
    {
        if (basePage < 0 || (ulong)basePage >= pageCount)
        {
            return;
        }
        long maxBits = bitmap.Length * 8L;
        ulong available = pageCount - (ulong)basePage;
        long limitBits = available < (ulong)maxBits ? (long)available : maxBits;
        int fullBytes = (int)((limitBits + 7) / 8);
        int byteIdx = 0;
        while (byteIdx + 8 <= fullBytes)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(byteIdx, 8));
            if (word != 0)
            {
                long wordBase = basePage + (byteIdx * 8L);
                while (word != 0)
                {
                    int tz = BitOperations.TrailingZeroCount(word);
                    long page = wordBase + tz;
                    if ((ulong)page >= pageCount)
                    {
                        return;
                    }
                    pages.Add((uint)page);
                    word &= word - 1;
                }
            }
            byteIdx += 8;
        }
        for (; byteIdx < fullBytes; byteIdx++)
        {
            uint b = bitmap[byteIdx];
            if (b != 0)
            {
                long byteBase = basePage + (byteIdx * 8L);
                while (b != 0)
                {
                    int tz = BitOperations.TrailingZeroCount(b);
                    long page = byteBase + tz;
                    if ((ulong)page >= pageCount)
                    {
                        return;
                    }
                    pages.Add((uint)page);
                    b &= b - 1;
                }
            }
        }
    }

    /// <summary>
    /// Validates <paramref name="map"/> identically to <see cref="Pages"/> (including map locator, every reference
    /// bitmap block, duplicate/self-reference checks, headers, and extent bounds) without allocating a page list, and
    /// reports whether <paramref name="targetPage"/> is a member within <paramref name="pageCount"/> (Wave 7: SQL-13).
    /// </summary>
    public static bool TryContainsValidatedPage(
        PageSource cache,
        FormatDescriptor d,
        RowLocator map,
        ulong pageCount,
        uint targetPage,
        out bool contains,
        out TraversalFailure? failure)
    {
        contains = false;
        failure = null;
        var at = RowId.From(map);
        MapDeclaration? decl;
        using (PinLeaseResult pin = cache.PinLease(map.Page))
        {
            if (!pin.Succeeded)
            {
                failure = new TraversalFailure($"map page {map.Page} could not be pinned", at);
                return false;
            }
            SlotView? slot = DataPages.CheckedSlot(pin.Bytes, map.Row, d, out string? slotFailure);
            if (slot is not { } s)
            {
                failure = new TraversalFailure("map declaration: " + slotFailure, at);
                return false;
            }
            decl = MapDeclaration.Decode(pin.Bytes.Slice(s.Start, s.Length), d, out string? declFailure);
            if (decl is null)
            {
                failure = new TraversalFailure("map declaration: " + declFailure, at);
                return false;
            }
        }
        if (decl.IsInline)
        {
            if ((ulong)targetPage < pageCount && targetPage >= decl.InlineBase)
            {
                long bit = targetPage - decl.InlineBase;
                int byteOffset = (int)(bit / 8);
                contains = byteOffset >= 0 && byteOffset < decl.InlineBitmap.Length
                    && (decl.InlineBitmap[byteOffset] & (1 << (int)(bit % 8))) != 0;
            }
            return true;
        }
        long perBitmap = (long)(d.PageSize - d.Map.BitmapPageBodyOffset) * 8;
        int targetBlock = (ulong)targetPage < pageCount ? (int)(targetPage / perBitmap) : -1;
        HashSet<uint>? seenBitmaps = decl.BitmapPages.Count > 1 ? [] : null;
        for (int block = 0; block < decl.BitmapPages.Count; block++)
        {
            uint bitmapPage = decl.BitmapPages[block];
            if (bitmapPage == 0)
            {
                continue;
            }
            if (bitmapPage == map.Page)
            {
                failure = new TraversalFailure($"usage map references its own map page {bitmapPage} as a bitmap page", at);
                return false;
            }
            if (seenBitmaps is not null && !seenBitmaps.Add(bitmapPage))
            {
                failure = new TraversalFailure($"usage map references duplicate bitmap page {bitmapPage}", at);
                return false;
            }
            if (bitmapPage >= pageCount)
            {
                failure = new TraversalFailure($"bitmap page {bitmapPage} is beyond the file", at);
                return false;
            }
            using PinLeaseResult pin = cache.PinLease(bitmapPage);
            if (!pin.Succeeded)
            {
                failure = new TraversalFailure($"bitmap page {bitmapPage} could not be pinned", at);
                return false;
            }
            if (!HasValidBitmapHeader(pin.Bytes, d))
            {
                failure = new TraversalFailure($"bitmap page {bitmapPage} does not carry a valid 0x05/0x01 usage-map bitmap header", at);
                return false;
            }
            if (block == targetBlock)
            {
                ReadOnlySpan<byte> body = pin.Bytes[d.Map.BitmapPageBodyOffset..];
                long bit = targetPage % perBitmap;
                int byteOffset = (int)(bit / 8);
                contains = byteOffset < body.Length && (body[byteOffset] & (1 << (int)(bit % 8))) != 0;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="page"/>'s membership bit is set in <paramref name="map"/>, without allocating a full page
    /// list (zero-alloc on inline maps; R-CURSOR-1 DeletedRecord after page release). Reports the indirect bitmap page in
    /// <paramref name="bitmapPage"/> when a reference map was checked so overlay bindings can detect bitmap changes.
    /// </summary>
    public static bool ContainsPage(PageSource cache, FormatDescriptor d, RowLocator map, uint page, out uint bitmapPage, out TraversalFailure? failure) =>
        ContainsPage(cache, mapHold: null, bitmapHold: null, d, map, page, out bitmapPage, out failure);

    internal static bool ContainsPage(PageSource cache, SourceHold? mapHold, SourceHold? bitmapHold, FormatDescriptor d, RowLocator map, uint page, out uint bitmapPage, out TraversalFailure? failure)
    {
        bitmapPage = 0;
        failure = null;
        if (map.Page == 0)
        {
            return true;
        }
        var at = RowId.From(map);
        MapRules m = d.Map;
        uint refBitmapPage = 0;
        bool hasWorkingMap = cache.TryGetWorkingPage(map.Page, out byte[]? workingMapBytes);
        using (PinLeaseResult mapLease = !hasWorkingMap && mapHold is null ? cache.PinLease(map.Page) : default)
        {
            ReadOnlyMemory<byte> mapMem;
            if (hasWorkingMap)
            {
                mapMem = workingMapBytes!;
            }
            else if (mapHold is not null)
            {
                if (!mapHold.TryGetBytes(map.Page, out mapMem, out _, out _))
                {
                    failure = new TraversalFailure($"map page {map.Page} could not be pinned", at);
                    return false;
                }
            }
            else
            {
                if (!mapLease.Succeeded)
                {
                    failure = new TraversalFailure($"map page {map.Page} could not be pinned", at);
                    return false;
                }
                mapMem = mapLease.Memory;
            }
            ReadOnlySpan<byte> mapBytes = mapMem.Span;
            SlotView? slot = DataPages.CheckedSlot(mapBytes, map.Row, d, out string? slotFailure);
            if (slot is not { } s)
            {
                failure = new TraversalFailure("map declaration: " + slotFailure, at);
                return false;
            }
            ReadOnlySpan<byte> declaration = mapBytes.Slice(s.Start, s.Length);
            if (declaration.Length < 1)
            {
                failure = new TraversalFailure("map declaration: empty declaration", at);
                return false;
            }
            byte type = (byte)m.Type.Read(declaration);
            if (type == 0)
            {
                if (declaration.Length < m.InlineBitmapOffset)
                {
                    failure = new TraversalFailure("map declaration: inline declaration shorter than its base", at);
                    return false;
                }
                uint inlineBase = (uint)m.InlineBase.Read(declaration);
                ReadOnlySpan<byte> bitmap = declaration[m.InlineBitmapOffset..];
                if (page < inlineBase || page - inlineBase >= (ulong)bitmap.Length * 8)
                {
                    return false;
                }
                uint bit = page - inlineBase;
                return (bitmap[(int)(bit / 8)] & (1 << (int)(bit % 8))) != 0;
            }
            if (type != 1)
            {
                failure = new TraversalFailure($"map declaration: {m.Type.Id}: unknown map type {type:X2}", at);
                return false;
            }
            int payloadBytes = declaration.Length - m.ReferencePointersOffset;
            if (payloadBytes < 0 || (payloadBytes % m.ReferencePointerBytes) != 0)
            {
                failure = new TraversalFailure("map declaration: reference declaration is not a whole number of 4-byte page pointers", at);
                return false;
            }
            int pointerCount = payloadBytes / m.ReferencePointerBytes;
            if (pointerCount > LargeFileMode.MaxReferenceMapPointers)
            {
                failure = new TraversalFailure($"map declaration: reference map pointer count {pointerCount} exceeds maximum {LargeFileMode.MaxReferenceMapPointers} (A-04 D-LARGE-2)", at);
                return false;
            }
            long perBitmap = (long)(d.PageSize - m.BitmapPageBodyOffset) * 8;
            var seenBitmaps = new VisitedSet<uint>(stackalloc uint[16], int.MaxValue);
            for (int off = m.ReferencePointersOffset; off + m.ReferencePointerBytes <= declaration.Length; off += m.ReferencePointerBytes)
            {
                uint ptr = (uint)(declaration[off] | (declaration[off + 1] << 8) | (declaration[off + 2] << 16) | (declaration[off + 3] << 24));
                if (ptr == 0)
                {
                    continue;
                }
                if (ptr == map.Page)
                {
                    failure = new TraversalFailure($"usage map references its own map page {ptr} as a bitmap page", at);
                    return false;
                }
                if (!seenBitmaps.Add(ptr))
                {
                    failure = new TraversalFailure($"usage map references duplicate bitmap page {ptr}", at);
                    return false;
                }
            }
            long block = page / perBitmap;
            long ptrOffset = m.ReferencePointersOffset + block * m.ReferencePointerBytes;
            if (ptrOffset < m.ReferencePointersOffset || ptrOffset + m.ReferencePointerBytes > declaration.Length)
            {
                return false;
            }
            int pOff = (int)ptrOffset;
            refBitmapPage = (uint)(declaration[pOff] | (declaration[pOff + 1] << 8) | (declaration[pOff + 2] << 16) | (declaration[pOff + 3] << 24));
        }
        if (refBitmapPage == 0)
        {
            return false;
        }
        bitmapPage = refBitmapPage;
        ReadOnlyMemory<byte> bmpMem;
        bool hasWorkingBmp = cache.TryGetWorkingPage(refBitmapPage, out byte[]? workingBmpBytes);
        using PinLeaseResult bmpLease = !hasWorkingBmp && bitmapHold is null ? cache.PinLease(refBitmapPage) : default;
        if (hasWorkingBmp)
        {
            bmpMem = workingBmpBytes!;
        }
        else if (bitmapHold is not null)
        {
            if (!bitmapHold.TryGetBytes(refBitmapPage, out bmpMem, out _, out _))
            {
                failure = new TraversalFailure($"bitmap page {refBitmapPage} could not be pinned", at);
                return false;
            }
        }
        else
        {
            if (!bmpLease.Succeeded)
            {
                failure = new TraversalFailure($"bitmap page {refBitmapPage} could not be pinned", at);
                return false;
            }
            bmpMem = bmpLease.Memory;
        }
        if (!HasValidBitmapHeader(bmpMem.Span, d))
        {
            failure = new TraversalFailure($"bitmap page {refBitmapPage} does not carry a valid 0x05/0x01 usage-map bitmap header", at);
            return false;
        }
        ReadOnlySpan<byte> body = bmpMem.Span[m.BitmapPageBodyOffset..];
        long perPageBits = (long)(d.PageSize - m.BitmapPageBodyOffset) * 8;
        long refBit = page % perPageBits;
        int byteOffset = (int)(refBit / 8);
        return byteOffset < body.Length && (body[byteOffset] & (1 << (int)(refBit % 8))) != 0;
    }

    /// <summary>
    /// Read and validate a <see cref="MapDeclaration"/> once (checking zero self-references, zero duplicate bitmap
    /// pointers, and optional <paramref name="pageCount"/> bounds) so callers can execute zero-allocation <c>O(1)</c>
    /// <see cref="ValidatedMapDeclaration.ContainsPage"/> checks and lazy streaming scans without re-scanning up to 513
    /// bitmap pointers on every lookup (A-04 §6.3, O3, N3, P2, P16).
    /// </summary>
    public static ValidatedMapDeclaration? ReadValidated(
        PageSource cache,
        FormatDescriptor d,
        RowLocator map,
        ulong? pageCount,
        out TraversalFailure? failure) =>
        ReadValidated(cache, d, map, pageCount, out failure, mapHold: null);

    internal static ValidatedMapDeclaration? ReadValidated(
        PageSource cache,
        FormatDescriptor d,
        RowLocator map,
        ulong? pageCount,
        out TraversalFailure? failure,
        SourceHold? mapHold)
    {
        failure = null;
        if (map.Page == 0)
        {
            return ValidatedMapDeclaration.Unrestricted;
        }
        var at = RowId.From(map);
        MapDeclaration? decl;
        bool hasWorking = cache.TryGetWorkingPage(map.Page, out byte[]? workingBytes);
        using (PinLeaseResult lease = !hasWorking && mapHold is null ? cache.PinLease(map.Page) : default)
        {
            ReadOnlyMemory<byte> mapMem;
            if (hasWorking)
            {
                mapMem = workingBytes!;
            }
            else if (mapHold is not null)
            {
                if (!mapHold.TryGetBytes(map.Page, out mapMem, out _, out _))
                {
                    failure = new TraversalFailure($"map page {map.Page} could not be pinned", at);
                    return null;
                }
            }
            else
            {
                if (!lease.Succeeded)
                {
                    failure = new TraversalFailure($"map page {map.Page} could not be pinned", at);
                    return null;
                }
                mapMem = lease.Memory;
            }
            ReadOnlySpan<byte> mapBytes = mapMem.Span;
            SlotView? slot = DataPages.CheckedSlot(mapBytes, map.Row, d, out string? slotFailure);
            if (slot is not { } s)
            {
                failure = new TraversalFailure("map declaration: " + slotFailure, at);
                return null;
            }
            decl = MapDeclaration.Decode(mapBytes.Slice(s.Start, s.Length), d, out string? declFailure);
            if (decl is null)
            {
                failure = new TraversalFailure("map declaration: " + declFailure, at);
                return null;
            }
        }
        if (decl.IsInline)
        {
            return new ValidatedMapDeclaration(map, decl.InlineBase, decl.InlineBitmap.ToArray(), bitmapPages: null);
        }
        int count = decl.BitmapPages.Count;
        uint[] ptrs = new uint[count];
        Span<uint> seenStack = count <= 513 ? stackalloc uint[count] : new uint[count];
        int seenCount = 0;
        for (int i = 0; i < count; i++)
        {
            uint ptr = decl.BitmapPages[i];
            ptrs[i] = ptr;
            if (ptr == 0)
            {
                continue;
            }
            if (ptr == map.Page)
            {
                failure = new TraversalFailure($"usage map references its own map page {ptr} as a bitmap page", at);
                return null;
            }
            if (pageCount is ulong maxPages && ptr >= maxPages)
            {
                failure = new TraversalFailure($"bitmap page {ptr} is beyond the file", at);
                return null;
            }
            for (int j = 0; j < seenCount; j++)
            {
                if (seenStack[j] == ptr)
                {
                    failure = new TraversalFailure($"usage map references duplicate bitmap page {ptr}", at);
                    return null;
                }
            }
            seenStack[seenCount++] = ptr;
        }
        return new ValidatedMapDeclaration(map, inlineBase: 0, inlineBitmap: null, bitmapPages: ptrs);
    }

    /// <summary>
    /// Early-exit check for whether <paramref name="map"/> contains any page strictly below
    /// <paramref name="upperExclusive"/> without materializing a page list or scanning higher bitmap blocks
    /// (A-04 §6.3, O3, N3, P2).
    /// </summary>
    public static bool HasAnyPageBelow(
        PageSource cache,
        FormatDescriptor d,
        RowLocator map,
        uint upperExclusive,
        ulong pageCount,
        out TraversalFailure? failure)
    {
        failure = null;
        if (upperExclusive == 0 || pageCount == 0)
        {
            return false;
        }
        ulong bound = Math.Min((ulong)upperExclusive, pageCount);
        using var cursor = UsageMapPageCursor.Open(cache, d, map, bound, out failure);
        if (failure is not null)
        {
            return false;
        }
        return cursor.TryMoveNext(out _, out failure);
    }

    /// <summary>
    /// Early-exit lookup returning the lowest page number set in <paramref name="map"/> below <paramref name="pageCount"/>
    /// without materializing a full page list (A-04 §6.3, N3, P2).
    /// </summary>
    public static bool TryFirstPage(
        PageSource cache,
        FormatDescriptor d,
        RowLocator map,
        ulong pageCount,
        out uint firstPage,
        out TraversalFailure? failure)
    {
        firstPage = 0;
        failure = null;
        using var cursor = UsageMapPageCursor.Open(cache, d, map, pageCount, out failure);
        if (failure is not null)
        {
            return false;
        }
        return cursor.TryMoveNext(out firstPage, out failure);
    }

    internal static bool IsValidBitmapPageHeader(ReadOnlySpan<byte> page, FormatDescriptor d) => HasValidBitmapHeader(page, d);

    private static bool HasValidBitmapHeader(ReadOnlySpan<byte> page, FormatDescriptor d) =>
        page.Length >= d.Map.BitmapPageBodyOffset && page[0] == 0x05 && page[1] == 0x01;
}

/// <summary>
/// Pre-validated usage-map declaration supporting zero-allocation <c>O(1)</c> <see cref="ContainsPage"/> lookups via
/// <c>block = page / 32736</c> and lazy block-level streaming without repeating pointer-uniqueness scans
/// (A-04 §6.3, O3, N3, P16).
/// </summary>
public sealed class ValidatedMapDeclaration
{
    public static ValidatedMapDeclaration Unrestricted { get; } = new(default, 0, null, null, unrestricted: true);

    private readonly byte[]? _inlineBitmap;
    private readonly uint[]? _bitmapPages;

    internal ValidatedMapDeclaration(RowLocator map, uint inlineBase, byte[]? inlineBitmap, uint[]? bitmapPages, bool unrestricted = false)
    {
        Map = map;
        InlineBase = inlineBase;
        _inlineBitmap = inlineBitmap;
        _bitmapPages = bitmapPages;
        IsUnrestricted = unrestricted;
    }

    public RowLocator Map { get; }

    public bool IsUnrestricted { get; }

    public bool IsInline => !IsUnrestricted && _inlineBitmap is not null;

    public bool IsReference => !IsUnrestricted && _bitmapPages is not null;

    public uint InlineBase { get; }

    public ReadOnlySpan<byte> InlineBitmap => _inlineBitmap;

    public ReadOnlySpan<uint> BitmapPages => _bitmapPages;

    /// <summary>Zero-allocation <c>O(1)</c> page membership check against this validated map declaration.</summary>
    public bool ContainsPage(
        PageSource cache,
        FormatDescriptor d,
        uint page,
        out uint bitmapPage,
        out TraversalFailure? failure) =>
        ContainsPage(cache, d, page, out bitmapPage, out failure, bitmapHold: null);

    internal bool ContainsPage(
        PageSource cache,
        FormatDescriptor d,
        uint page,
        out uint bitmapPage,
        out TraversalFailure? failure,
        SourceHold? bitmapHold)
    {
        bitmapPage = 0;
        failure = null;
        if (IsUnrestricted)
        {
            return true;
        }
        if (_inlineBitmap is { } inline)
        {
            if (page < InlineBase || page - InlineBase >= (ulong)inline.Length * 8)
            {
                return false;
            }
            uint bit = page - InlineBase;
            return (inline[(int)(bit / 8)] & (1 << (int)(bit % 8))) != 0;
        }
        uint[] ptrs = _bitmapPages!;
        MapRules m = d.Map;
        long perBitmap = (long)(d.PageSize - m.BitmapPageBodyOffset) * 8;
        long block = page / perBitmap;
        if (block < 0 || block >= ptrs.Length)
        {
            return false;
        }
        uint refBitmapPage = ptrs[(int)block];
        if (refBitmapPage == 0)
        {
            return false;
        }
        bitmapPage = refBitmapPage;
        ReadOnlyMemory<byte> bmpMem;
        bool hasWorkingBmp = cache.TryGetWorkingPage(refBitmapPage, out byte[]? workingBmpBytes);
        using PinLeaseResult bmpLease = !hasWorkingBmp && bitmapHold is null ? cache.PinLease(refBitmapPage) : default;
        if (hasWorkingBmp)
        {
            bmpMem = workingBmpBytes!;
        }
        else if (bitmapHold is not null)
        {
            if (!bitmapHold.TryGetBytes(refBitmapPage, out bmpMem, out _, out _))
            {
                failure = new TraversalFailure($"bitmap page {refBitmapPage} could not be pinned", RowId.From(Map));
                return false;
            }
        }
        else
        {
            if (!bmpLease.Succeeded)
            {
                failure = new TraversalFailure($"bitmap page {refBitmapPage} could not be pinned", RowId.From(Map));
                return false;
            }
            bmpMem = bmpLease.Memory;
        }
        if (!UsageMaps.IsValidBitmapPageHeader(bmpMem.Span, d))
        {
            failure = new TraversalFailure($"bitmap page {refBitmapPage} does not carry a valid 0x05/0x01 usage-map bitmap header", RowId.From(Map));
            return false;
        }
        long within = page % perBitmap;
        int offset = m.BitmapPageBodyOffset + (int)(within / 8);
        return offset < bmpMem.Span.Length && (bmpMem.Span[offset] & (1 << (int)(within % 8))) != 0;
    }
}

/// <summary>
/// Zero-allocation streaming cursor over a usage map's set page bits in ascending page order (A-04 §6.3, O3, P2,
/// T-LARGE-14). Pins at most one <c>0x05</c> bitmap page at a time via a value-type <see cref="PagePinLease"/> and
/// scans 64-bit bitmap words with <see cref="BitOperations.TrailingZeroCount(ulong)"/>.
/// </summary>
public struct UsageMapPageCursor : IDisposable
{
    private readonly PageSource _source;
    private readonly FormatDescriptor _d;
    private readonly ValidatedMapDeclaration? _decl;
    private readonly ulong _pageCount;
    private readonly long _perBitmap;
    private PagePinLease _activeBitmapLease;
    private ReadOnlyMemory<byte> _activeBitmapMem;
    private int _blockIndex;
    private int _byteOffset;
    private int _endByteOffset;
    private long _basePage;
    private ulong _pendingWord;
    private long _pendingWordBase;
    private bool _started;
    private bool _exhausted;

    private UsageMapPageCursor(PageSource source, FormatDescriptor d, ValidatedMapDeclaration decl, ulong pageCount)
    {
        _source = source;
        _d = d;
        _decl = decl;
        _pageCount = pageCount;
        _perBitmap = (long)(d.PageSize - d.Map.BitmapPageBodyOffset) * 8;
        _activeBitmapLease = default;
        _activeBitmapMem = default;
        _blockIndex = -1;
        _byteOffset = 0;
        _endByteOffset = 0;
        _basePage = 0;
        _pendingWord = 0;
        _pendingWordBase = 0;
        _started = false;
        _exhausted = decl.IsUnrestricted || pageCount == 0;
    }

    public static UsageMapPageCursor Open(
        PageSource source,
        FormatDescriptor d,
        RowLocator map,
        ulong pageCount,
        out TraversalFailure? failure)
    {
        ValidatedMapDeclaration? decl = UsageMaps.ReadValidated(source, d, map, pageCount, out failure);
        return decl is null ? default : new UsageMapPageCursor(source, d, decl, pageCount);
    }

    public static UsageMapPageCursor FromValidated(
        PageSource source,
        FormatDescriptor d,
        ValidatedMapDeclaration decl,
        ulong pageCount) => new(source, d, decl, pageCount);

    public bool TryMoveNext(out uint page, out TraversalFailure? failure)
    {
        page = 0;
        failure = null;
        if (_exhausted || _decl is null)
        {
            return false;
        }
        while (true)
        {
            if (_pendingWord != 0)
            {
                int tz = BitOperations.TrailingZeroCount(_pendingWord);
                _pendingWord &= _pendingWord - 1;
                long candidate = _pendingWordBase + tz;
                if ((ulong)candidate < _pageCount)
                {
                    page = (uint)candidate;
                    return true;
                }
                _pendingWord = 0;
                _exhausted = true;
                ReleaseActiveLease();
                return false;
            }

            if (_decl.IsInline)
            {
                if (!_started)
                {
                    _started = true;
                    _basePage = _decl.InlineBase;
                    if (_basePage < 0 || (ulong)_basePage >= _pageCount)
                    {
                        _exhausted = true;
                        return false;
                    }
                    long maxBits = _decl.InlineBitmap.Length * 8L;
                    ulong available = _pageCount - (ulong)_basePage;
                    long limitBits = available < (ulong)maxBits ? (long)available : maxBits;
                    _byteOffset = 0;
                    _endByteOffset = (int)((limitBits + 7) / 8);
                }
                if (LoadNextWord(_decl.InlineBitmap))
                {
                    continue;
                }
                _exhausted = true;
                return false;
            }

            if (_started && LoadNextWord(_activeBitmapMem.Span[_d.Map.BitmapPageBodyOffset..]))
            {
                continue;
            }

            if (!AdvanceToNextBitmapBlock(out failure))
            {
                _exhausted = true;
                ReleaseActiveLease();
                return false;
            }
        }
    }

    private bool LoadNextWord(ReadOnlySpan<byte> bitmap)
    {
        while (_byteOffset + 8 <= _endByteOffset)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(_byteOffset, 8));
            int off = _byteOffset;
            _byteOffset += 8;
            if (word != 0)
            {
                _pendingWord = word;
                _pendingWordBase = _basePage + (off * 8L);
                return true;
            }
        }
        while (_byteOffset < _endByteOffset)
        {
            uint b = bitmap[_byteOffset];
            int off = _byteOffset;
            _byteOffset++;
            if (b != 0)
            {
                _pendingWord = b;
                _pendingWordBase = _basePage + (off * 8L);
                return true;
            }
        }
        return false;
    }

    private bool AdvanceToNextBitmapBlock(out TraversalFailure? failure)
    {
        failure = null;
        ReleaseActiveLease();
        _started = false;
        ReadOnlySpan<uint> ptrs = _decl!.BitmapPages;
        while (++_blockIndex < ptrs.Length)
        {
            long basePage = _blockIndex * _perBitmap;
            if ((ulong)basePage >= _pageCount)
            {
                return false;
            }
            uint bmpPage = ptrs[_blockIndex];
            if (bmpPage == 0)
            {
                continue;
            }
            if (_source.TryGetWorkingPage(bmpPage, out byte[]? working))
            {
                _activeBitmapMem = working!;
            }
            else
            {
                PinLeaseResult lease = _source.PinLease(bmpPage);
                if (!lease.Succeeded)
                {
                    failure = new TraversalFailure($"bitmap page {bmpPage} could not be pinned", RowId.From(_decl.Map));
                    return false;
                }
                _activeBitmapLease = lease.TakeLease();
                _activeBitmapMem = _activeBitmapLease.Memory;
            }
            if (!UsageMaps.IsValidBitmapPageHeader(_activeBitmapMem.Span, _d))
            {
                ReleaseActiveLease();
                failure = new TraversalFailure($"bitmap page {bmpPage} does not carry a valid 0x05/0x01 usage-map bitmap header", RowId.From(_decl.Map));
                return false;
            }
            _basePage = basePage;
            ulong available = _pageCount - (ulong)basePage;
            long limitBits = available < (ulong)_perBitmap ? (long)available : _perBitmap;
            _byteOffset = 0;
            _endByteOffset = (int)((limitBits + 7) / 8);
            _started = true;
            return true;
        }
        return false;
    }

    private void ReleaseActiveLease()
    {
        _activeBitmapLease.Dispose();
        _activeBitmapMem = default;
    }

    public void Dispose()
    {
        ReleaseActiveLease();
        _exhausted = true;
    }
}