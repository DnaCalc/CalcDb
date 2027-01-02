using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Storage;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace CalcDb.Isam.Transactions;

/// <summary>One page edit of a compiled row change: the page, its effect-free delta, and the page's role in the program order.</summary>
public readonly record struct PageEdit(uint Page, IPageDelta Delta, PageRole Role);

/// <summary>
/// The physical form of one accepted row change (II-07 §16, II-08 §§9–12; W-05/same-width-mutation): its page deltas
/// over the committed base it read, and the lock closure they need (II-09 §24: "The physical compiler returns this
/// closure to the local manager"). The deltas are applied in the change's operation frame and rebuilt over the latest
/// committed base at publication; they replay no callback, default or ticket.
/// </summary>
public sealed class PhysicalChange(PageCache file, IReadOnlyList<PageEdit> edits, IReadOnlyList<LockResource> footprint, RowId? insertedRow = null)
{
    public PageCache File { get; } = file;

    public IReadOnlyList<PageEdit> Edits { get; } = edits;

    public IReadOnlyList<LockResource> Footprint { get; } = footprint;

    /// <summary>The landing root of a compiled insert, or null for a modification or delete.</summary>
    public RowId? InsertedRow { get; } = insertedRow;

    /// <summary>
    /// The data pages, dropped-table pages, or reserved page-1 extent bits the change schedules for the session's
    /// closing commit (<see cref="TransactionCoordinator.PublishCloseCommit"/>; R-FMT-2 "Overflow / deletion and Map
    /// ownership": DELETE without WHERE in evidence/r-q17-growth/retire-delete-au1-read-open, row-by-row delete emptying
    /// data page P while the table's FreeMap holds Q &lt; P in evidence/r-q20-delete-pages/*, DROP TABLE in
    /// evidence/r-q15-ddl-open/counter-drop-pages, and SQL UPDATE freeing a chained LV in
    /// evidence/r-q22-lv-open/lv-free-timing-update-chain-*).
    /// </summary>
    public IReadOnlyList<uint> ReleasedAtClose { get; init; } = [];

    /// <summary>
    /// Whether this change took a 4-byte (32-page) page-1 extent reservation (whose unused tail is in
    /// <see cref="ReleasedAtClose"/>). While such a reservation is pending in a session, further page-1 allocations are
    /// refused by name until Close restores the reserved bits; callers that take reusable session extent pages also
    /// populate <see cref="ReservedExtentPages"/> and later consume them via <see cref="ConsumedReservedPages"/>.
    /// </summary>
    public bool HasReservedExtent { get; init; }

    /// <summary>
    /// Whether this change allocated a subsequent 32-page extent block via <see cref="PageAllocator.TryAllocateNextExtent"/>
    /// (including interior blocks whose remaining bits were already allocated, leaving <see cref="ReservedExtentPages"/> empty).
    /// </summary>
    public bool AllocatedNextExtent { get; init; }

    /// <summary>
    /// Whether this schema change was produced by <c>ALTER TABLE ... ADD COLUMN</c> (used to narrow transactional
    /// depth-1 Rollback admission in <see cref="TransactionCoordinator"/> per <c>evidence/r-q99-ready-gate</c>).
    /// </summary>
    public bool IsAlterAddColumn { get; init; }

    /// <summary>
    /// Unused pages of a newly taken 32-page page-1 extent that later catalog LVAL spills in the same session may
    /// consume without re-editing page 1 (evidence/r-q37-valrule-put/long-rule-spill-lval-accdb,
    /// long-rule-spill-lval-mdb). These pages must also appear in <see cref="ReleasedAtClose"/> so Close returns any
    /// unconsumed tail.
    /// </summary>
    public IReadOnlyList<uint> ReservedExtentPages { get; init; } = [];

    /// <summary>
    /// Pages consumed from the session's previously reserved 32-page page-1 extent without editing page 1
    /// (evidence/r-q37-valrule-put/long-rule-spill-lval-accdb, long-rule-spill-lval-mdb). Removed from the session's
    /// reserved pool and from its pending Close release list when published.
    /// </summary>
    public IReadOnlyList<uint> ConsumedReservedPages { get; init; } = [];

    /// <summary>
    /// Previously retired chained <c>MSysObjects.LvProp</c> pages that this edit freed mid-session on page 1 after
    /// allocating/reserving its own replacement pages, removing them from the pending Close release list
    /// (<c>evidence/r-q56-dao-ddl-props/prop-db-chained-lvprop-accdb</c>).
    /// </summary>
    public IReadOnlyList<uint> ReleasedFromPendingClose { get; init; } = [];

    /// <summary>
    /// When true, replaces this session's deferred retired-chain page list with <see cref="NextPendingRetiredChainPages"/>
    /// (freed on the next chained <c>MSysObjects.LvProp</c> edit or at <c>Database.Close</c>).
    /// </summary>
    public bool ReplacesPendingRetiredChain { get; init; }

    /// <summary>Old chain pages retired by the current chained <c>MSysObjects.LvProp</c> mutation.</summary>
    public IReadOnlyList<uint> NextPendingRetiredChainPages { get; init; } = [];

    /// <summary>
    /// Global-map page numbers allocated by this change (from <see cref="PageAllocator"/>), so a rolled-back statement
    /// can reserve the 4-byte extent in Group 1, free its allocated bit(s) in Group 2, and return the unused extent at
    /// Close (<c>evidence/r-q29-stmt-rollback-counters/noan-dup-row2-newpage-live</c>, <c>noan-dup-twopages</c>).
    /// </summary>
    public IReadOnlyList<uint> AllocatedGlobalMapPages { get; init; } = [];

    /// <summary>The file's committed extent in pages when this change compiled its global-map allocations.</summary>
    public ulong BaseExtentPages { get; init; }

    /// <summary>
    /// For a recordset's Delete, the physical indexes whose bulk-built entry counter the TableDef lowers, written with the
    /// row count at the recordset's Close (<see cref="EditFrame.Dispose"/>; evidence/r-q17-growth/retire-rs-delete-au1);
    /// null when the change writes the TableDef itself.
    /// </summary>
    public IReadOnlyList<int>? DeferredEntryDecrements { get; init; }

    /// <summary>Return a copy carrying any additional lock resources not already in <see cref="Footprint"/>.</summary>
    public PhysicalChange WithExtraFootprint(IReadOnlyList<LockResource> extra)
    {
        if (extra.Count == 0)
        {
            return this;
        }
        List<LockResource>? merged = null;
        for (int i = 0; i < extra.Count; i++)
        {
            if (!Footprint.Contains(extra[i]) && (merged is null || !merged.Contains(extra[i])))
            {
                merged ??= [.. Footprint];
                merged.Add(extra[i]);
            }
        }
        if (merged is null)
        {
            return this;
        }
        return new PhysicalChange(File, Edits, merged, InsertedRow)
        {
            ReleasedAtClose = ReleasedAtClose,
            HasReservedExtent = HasReservedExtent,
            ReservedExtentPages = ReservedExtentPages,
            ConsumedReservedPages = ConsumedReservedPages,
            ReleasedFromPendingClose = ReleasedFromPendingClose,
            ReplacesPendingRetiredChain = ReplacesPendingRetiredChain,
            NextPendingRetiredChainPages = NextPendingRetiredChainPages,
            AllocatedGlobalMapPages = AllocatedGlobalMapPages,
            BaseExtentPages = BaseExtentPages,
            DeferredEntryDecrements = DeferredEntryDecrements,
            DeferredEntryIncrements = DeferredEntryIncrements,
        };
    }

    /// <summary>
    /// Physical index ordinals whose bulk-built counters wait until Database.Close
    /// (<see cref="Edit.EditFrame.DeferInsertTableDefCounts"/>; r-q50/dao-edit-buf-commit-rb).
    /// </summary>
    public IReadOnlyList<int>? DeferredEntryIncrements { get; init; }
}

/// <summary>A compiled change, or why this slice does not write it (the change is then accepted without a physical form).</summary>
public readonly record struct CompiledChange(PhysicalChange? Change, string? NotWritten, MutationError? Error = null);

/// <summary>
/// Append one encoded row to an existing FreeMap data page at <paramref name="expectedSlot"/> (II-03 §1.3, II-04 §2); an
/// <paramref name="overflowTarget"/> slot carries the deleted flag (II-04 §8, evidence/r-q16-overflow room-last: slot 4
/// <c>8400</c>).
/// </summary>
public sealed class DataPageAppendDelta(byte[] rowBytes, byte expectedSlot, FormatDescriptor d, bool overflowTarget = false) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    public ReadOnlySpan<byte> RowBytes => rowBytes;

    public byte ExpectedSlot => expectedSlot;

    public void Apply(Span<byte> decodedPage)
    {
        DataPageRules r = d.DataPage;
        if (decodedPage.Length != d.PageSize || decodedPage[r.Kind.Offset] != 0x01 || DataPages.IsLvalPage(decodedPage, d))
        {
            if (!DataPages.TryAppendRow(decodedPage, rowBytes, d, out byte fallbackSlot, out string? fallbackFailure))
            {
                throw new FormatViolationException($"Data page append: {fallbackFailure}");
            }
            if (fallbackSlot != expectedSlot)
            {
                throw new FormatViolationException($"Data page append: expected slot {expectedSlot}, landed at slot {fallbackSlot}");
            }
            if (overflowTarget)
            {
                DataPages.MarkOverflowTarget(decodedPage, fallbackSlot, d);
            }
            return;
        }
        int count = (int)r.RowCount.Read(decodedPage);
        if (count != expectedSlot && count < r.WriterSlotLimit)
        {
            throw new FormatViolationException($"Data page append: expected slot {expectedSlot}, landed at slot {count}");
        }
        if (rowBytes.Length == 0 || count >= r.WriterSlotLimit)
        {
            if (!DataPages.TryAppendRow(decodedPage, rowBytes, d, out _, out string? err))
            {
                throw new FormatViolationException($"Data page append: {err}");
            }
        }
        int directoryEnd = r.SlotBase + (count * r.SlotEntryBytes);
        if (directoryEnd > d.PageSize)
        {
            throw new FormatViolationException($"Data page append: slot directory ends at {directoryEnd}, beyond the page");
        }
        int free = (int)r.FreeCount.Read(decodedPage);
        int needed = rowBytes.Length + r.SlotEntryBytes;
        int minStart = d.PageSize;
        int slotBase = r.SlotBase;
        int slotEntryBytes = r.SlotEntryBytes;
        int mask = r.RowOffsetMask;
        for (int i = 0; i < count; i++)
        {
            int off = slotBase + (i * slotEntryBytes);
            int slotStart = (decodedPage[off] | (decodedPage[off + 1] << 8)) & mask;
            if (slotStart < directoryEnd || slotStart > minStart)
            {
                throw new FormatViolationException($"Data page append: slot {i} extent [{slotStart}, {minStart}) is outside [{directoryEnd}, {d.PageSize}] or reversed");
            }
            minStart = slotStart;
        }
        if (free != minStart - directoryEnd)
        {
            throw new FormatViolationException($"Data page append: data page FreeCount {free} does not match free gap {minStart - directoryEnd}");
        }
        if (free < needed)
        {
            throw new FormatViolationException($"Data page append: data page has {free} free bytes, fewer than the {needed} bytes needed");
        }
        int start = minStart - rowBytes.Length;
        rowBytes.AsSpan().CopyTo(decodedPage.Slice(start, rowBytes.Length));
        ushort slotWord = overflowTarget ? (ushort)(start | r.DeletedFlag) : (ushort)start;
        BinaryPrimitives.WriteUInt16LittleEndian(decodedPage.Slice(slotBase + (count * slotEntryBytes), 2), slotWord);
        r.RowCount.Write(decodedPage, (ulong)(count + 1));
        r.FreeCount.Write(decodedPage, (ulong)(free - needed));
    }

    /// <summary>
    /// Zero-copy read-only check mirroring <see cref="DataPages.TryAppendRow"/> so <see cref="SameWidthWriter.PlaceRow"/>
    /// avoids renting and copying 4 KB per inserted row.
    /// </summary>
    internal static bool CanAppendRow(ReadOnlySpan<byte> page, ReadOnlySpan<byte> rowBytes, FormatDescriptor d, out byte slot, bool lval = false)
    {
        DataPageRules r = d.DataPage;
        slot = 0;
        if (page.Length != d.PageSize || page[r.Kind.Offset] != 0x01 || DataPages.IsLvalPage(page, d) != lval || rowBytes.IsEmpty)
        {
            return false;
        }
        int count = (int)r.RowCount.Read(page);
        if (count >= r.WriterSlotLimit)
        {
            return false;
        }
        int needed = rowBytes.Length + r.SlotEntryBytes;
        int free = (int)r.FreeCount.Read(page);
        if (free < needed)
        {
            return false;
        }
        int directoryEnd = r.SlotBase + (count * r.SlotEntryBytes);
        if (directoryEnd > d.PageSize)
        {
            return false;
        }
        int minStart = d.PageSize;
        int slotBase = r.SlotBase;
        int slotEntryBytes = r.SlotEntryBytes;
        int mask = r.RowOffsetMask;
        for (int i = 0; i < count; i++)
        {
            int off = slotBase + (i * slotEntryBytes);
            int slotStart = (page[off] | (page[off + 1] << 8)) & mask;
            if (slotStart < directoryEnd || slotStart > minStart)
            {
                return false;
            }
            minStart = slotStart;
        }
        if (free != minStart - directoryEnd)
        {
            return false;
        }
        slot = (byte)count;
        return true;
    }
}

/// <summary>Append one long-value row to an existing LVAL page at <paramref name="expectedSlot"/> (R-FMT-2 LV form selection).</summary>
public sealed class LvalAppendDelta(byte[] rowBytes, byte expectedSlot, FormatDescriptor d) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    public void Apply(Span<byte> decodedPage)
    {
        if (decodedPage.Length == d.PageSize
            && decodedPage[d.DataPage.Kind.Offset] == 0x01
            && DataPages.IsLvalPage(decodedPage, d))
        {
            int count = (int)d.DataPage.RowCount.Read(decodedPage);
            if (count != expectedSlot && count < d.DataPage.WriterSlotLimit)
            {
                throw new FormatViolationException($"LVAL page append: expected slot {expectedSlot}, landed at slot {count}");
            }
        }
        if (!DataPages.TryAppendRow(decodedPage, rowBytes, d, out byte actualSlot, out string? failure, lval: true) || actualSlot != expectedSlot)
        {
            throw new FormatViolationException($"LVAL page append: {failure ?? $"expected slot {expectedSlot}, landed at slot {actualSlot}"}");
        }
    }
}

/// <summary>
/// Delete one single long-value row from an LVAL page in place (<see cref="DataPages.TryDeleteSlot"/> with
/// <c>lval: true</c>; R-FMT-2 "LV form selection and Overflow / deletion",
/// <c>evidence/r-q19-growth-open/lv-op-single-*</c>, <c>lv-op-delete-row-single</c>), optionally marking an emptied
/// LVAL page released (<c>0x01 -&gt; 0x09</c>, <see cref="DataPages.MarkReleased"/>;
/// <c>evidence/r-q39-querydef-bytes/delete-querydef-*</c>, <c>evidence/r-q37-valrule-put</c>).
/// </summary>
public sealed class LvalDeleteDelta(byte slot, FormatDescriptor d, bool release = false) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    public byte Slot => slot;

    public bool Release => release;

    public void Apply(Span<byte> decodedPage)
    {
        if (!DataPages.TryDeleteSlot(decodedPage, slot, d, out string? failure, lval: true))
        {
            throw new FormatViolationException($"LVAL page delete: {failure}");
        }
        if (release)
        {
            DataPages.MarkReleased(decodedPage, d);
        }
    }
}

/// <summary>Replace one live ordinary slot's body in place, longer or shorter (<see cref="DataPages.TryReplaceRow"/>).</summary>
public sealed class DataPageReplaceRowDelta(byte slot, byte[] rowBytes, FormatDescriptor d) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    public byte Slot => slot;

    public ReadOnlySpan<byte> RowBytes => rowBytes;

    public void Apply(Span<byte> decodedPage)
    {
        if (!DataPages.TryReplaceRow(decodedPage, slot, rowBytes, d, out string? failure))
        {
            throw new FormatViolationException($"Data page row replacement: {failure}");
        }
    }
}

/// <summary>Turn one live slot into an overflow root that names <paramref name="target"/> (<see cref="DataPages.TryMakeOverflowRoot"/>).</summary>
public sealed class OverflowRootDelta(byte slot, RowLocator target, FormatDescriptor d) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    public byte Slot => slot;

    public RowLocator Target => target;

    public void Apply(Span<byte> decodedPage)
    {
        if (!DataPages.TryMakeOverflowRoot(decodedPage, slot, target, d, out string? failure))
        {
            throw new FormatViolationException($"Overflow root: {failure}");
        }
    }
}

/// <summary>
/// Delete one ordinary slot from a data page in place (II-03 §§1.3, 3.3; <see cref="DataPages.TryDeleteSlot"/>),
/// optionally marking the emptied page released (<c>0x01</c> &gt; <c>0x09</c>, <see cref="DataPages.MarkReleased"/>;
/// R-FMT-2 "Overflow / deletion and Map ownership", evidence/r-q20-delete-pages/where-empty-all, dynaset-empty-all-asc;
/// evidence/r-q19-growth-open/split-empty-right-leaf, split-empty-left-leaf).
/// </summary>
public sealed class DataPageDeleteDelta(byte slot, FormatDescriptor d, bool release = false) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    public byte Slot => slot;

    public bool Release => release;

    public void Apply(Span<byte> decodedPage)
    {
        if (!DataPages.TryDeleteSlot(decodedPage, slot, d, out string? failure))
        {
            throw new FormatViolationException($"Data page delete: {failure}");
        }
        if (release)
        {
            DataPages.MarkReleased(decodedPage, d);
        }
    }
}

/// <summary>
/// One index entry replaced by another in the same leaf (II-05 §2, II-08 §12's I90.0 → I90.2): the leaf is rebuilt from
/// its full entry set with the old entry removed and the new one in its sorted place, under the page's own prefix
/// (<see cref="IndexPages.TryWriteEntries"/>; ACE's prefix rule is not known, so it is kept). Its footprint is the whole
/// leaf: the leaf is in the change's lock footprint, so a rebase over a leaf another publication changed is a conflict.
/// </summary>
public sealed class IndexEntryReplacement(byte[] oldEntry, byte[] newEntry, FormatDescriptor d) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    public ReadOnlySpan<byte> OldEntry => oldEntry;

    public ReadOnlySpan<byte> NewEntry => newEntry;

    public void Apply(Span<byte> decodedPage)
    {
        if (!TryApply(decodedPage, oldEntry, newEntry, d, out string? failure))
        {
            // The compiler checked this replacement on the bytes it was accepted over, and a rebase applies it only to
            // identical bytes (its whole-page footprint): reaching here is a format contradiction, not a policy case.
            throw new FormatViolationException($"Index entry replacement: {failure}");
        }
    }

    /// <summary>The replacement on a decoded leaf, or false with the page unchanged and the reason.</summary>
    internal static bool TryApply(Span<byte> page, ReadOnlySpan<byte> oldEntry, ReadOnlySpan<byte> newEntry, FormatDescriptor d, out string? failure)
    {
        if (IndexPages.Decode(page, d, out failure) is not { } leaf)
        {
            return false;
        }
        List<byte[]> entries = [.. IndexPages.Entries(leaf)];
        int at = -1;
        for (int i = 0; i < entries.Count && at < 0; i++)
        {
            at = entries[i].AsSpan().SequenceEqual(oldEntry) ? i : -1;
        }
        if (at < 0)
        {
            failure = "the old entry is not on the leaf";
            return false;
        }
        entries.RemoveAt(at);
        byte[] added = newEntry.ToArray();
        int to = entries.FindIndex(e => IndexKeys.Compare(e, added) > 0);
        entries.Insert(to < 0 ? entries.Count : to, added);
        return IndexPages.TryWriteEntries(page, entries, leaf.PrefixLength, d, out failure);
    }
}

/// <summary>
/// One index entry inserted into an existing leaf whose stored prefix still covers it (II-05 §2, W-05/growth-structural-closure).
/// An entry that does not fit a leaf storing prefix 0 rewrites the leaf under its entries' whole common prefix when that
/// makes it fit (II-05 §9 "Recompression"; the area bytes past the new payload are kept, <see cref="IndexPages.TryWriteEntries"/>),
/// wherever the leaf lies; a leaf with a stored prefix is not rewritten and splits (R-FMT-2 gqv4 "Rewrite when full").
/// ACE's root held 602 LONG entries under prefix 3 before it split (3 + 602 × 6 = 3,615 of the 3,616-byte area, free 1;
/// prefix 0 holds 401), the new right leaf 49, begun under prefix 0, was rewritten under prefix 3 when its 402nd entry did
/// not fit (evidence/r-q7-index-prefix/long-split pages 48 and 49; r-fmt-2b/create-w-accdb IxM root 70), and so was leaf 48
/// before its next peer 49 (evidence/r-q17-growth/split-long-descending-sync); leaf 48 of split-inner-below, prefix 2 with
/// entries sharing 3, was not.
/// </summary>
public sealed class IndexEntryInsert(byte[] newEntry, FormatDescriptor d) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    public ReadOnlySpan<byte> NewEntry => newEntry;

    public void Apply(Span<byte> decodedPage)
    {
        if (!TryApply(decodedPage, newEntry, d, out string? failure))
        {
            throw new FormatViolationException($"Index entry insert: {failure}");
        }
    }

    private const int StackBoundaryEntries = 4096;
    private const int StackKeyBufferBytes = 512;

    /// <summary>The stored key of one index for a row's values (II-05 §§4–6: each field's contribution, then the long-key finish).</summary>
    public static byte[]? EncodeKey(
        IReadOnlyList<ColumnDescriptor> columns,
        IReadOnlyList<IndexColumn> keyColumns,
        IReadOnlyList<NativeValue> values,
        out string? failure,
        bool valuesByColumnOrdinal = false,
        bool allowCatalogUnsupportedSentinel = false) =>
        EncodeKeyOrEntry(columns, keyColumns, values, out failure, appendTrailer: false, root: default, valuesByColumnOrdinal, allowCatalogUnsupportedSentinel);

    /// <summary>
    /// Encode an index key directly into a single leaf-entry buffer (<c>key || 4-byte RowId trailer</c>; Wave 19C),
    /// eliminating the intermediate key array allocation on every index insert, delete, and bulk index build.
    /// </summary>
    internal static byte[]? EncodeEntryDirect(
        IReadOnlyList<ColumnDescriptor> columns,
        IReadOnlyList<IndexColumn> keyColumns,
        IReadOnlyList<NativeValue> values,
        RowId root,
        out string? failure,
        bool valuesByColumnOrdinal = false,
        bool allowCatalogUnsupportedSentinel = false) =>
        EncodeKeyOrEntry(columns, keyColumns, values, out failure, appendTrailer: true, root: root, valuesByColumnOrdinal, allowCatalogUnsupportedSentinel);

    [SkipLocalsInit]
    private static byte[]? EncodeKeyOrEntry(
        IReadOnlyList<ColumnDescriptor> columns,
        IReadOnlyList<IndexColumn> keyColumns,
        IReadOnlyList<NativeValue> values,
        out string? failure,
        bool appendTrailer,
        RowId root,
        bool valuesByColumnOrdinal,
        bool allowCatalogUnsupportedSentinel)
    {
        if (appendTrailer && root.Page > LargeFileMode.LargeFileMaxPageNumber)
        {
            throw new InvalidOperationException($"Index leaf entry data page {root.Page} exceeds 24-bit ceiling {LargeFileMode.LargeFileMaxPageNumber} (0x00FF_FFFF; A-04 §4.1).");
        }
        failure = null;
        int colCount = columns.Count;
        int capacity = 0;
        FieldKeyCodec? c0 = null;
        TextSortOrder? l0 = null;
        FieldKeyCodec?[]? codecs = colCount > 1 ? new FieldKeyCodec?[colCount] : null;
        TextSortOrder?[]? localeOrders = colCount > 1 ? new TextSortOrder?[colCount] : null;
        for (int i = 0; i < colCount; i++)
        {
            if (IndexKeys.CodecFor(columns[i], out KeyCodecRefusal refusal, keyColumns[i].Ascending) is { } codec)
            {
                if (colCount == 1)
                {
                    c0 = codec;
                }
                else
                {
                    codecs![i] = codec;
                }
                capacity += codec.MaxFieldBytes;
            }
            else if (refusal == KeyCodecRefusal.SortOrderNotModelled
                && columns[i].TextSort is { } localeOrder
                && (allowCatalogUnsupportedSentinel
                    ? LocaleTextKeys.IsCatalogSupported(localeOrder)
                    : (!LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel(localeOrder) && LocaleTextKeys.IsSupported(localeOrder))))
            {
                if (colCount == 1)
                {
                    l0 = localeOrder;
                }
                else
                {
                    localeOrders![i] = localeOrder;
                }
                capacity += 1 + LocaleTextKeys.MaxPayloadBytes();
            }
            else
            {
                failure = $"column {columns[i].Name} has no key codec ({refusal})";
                return null;
            }
        }
        int bufLen = Math.Max(capacity, IndexKeys.MaxUnshortenedKey + 2);
        byte[]? rented = bufLen > StackKeyBufferBytes ? ArrayPool<byte>.Shared.Rent(bufLen) : null;
        Span<byte> key = rented is null ? stackalloc byte[bufLen] : rented.AsSpan(0, bufLen);
        try
        {
            int length = 0;
            for (int i = 0; i < colCount; i++)
            {
                NativeValue v = values[valuesByColumnOrdinal ? columns[i].Ordinal : i];
                int written;
                FieldKeyCodec? codec = colCount == 1 ? c0 : codecs![i];
                if (codec is { } fc)
                {
                    if (EntryKeys.ValueOf(v) is not { } value
                        || (keyColumns.Count > 1 && value.Kind == KeyValueKind.Bytes && value.Bytes.Length == 0)
                        || !IndexKeys.TryWriteField(key[length..], fc, keyColumns[i].Ascending, value, out written))
                    {
                        failure = $"a {v.Kind} key value for column {columns[i].Name}";
                        return null;
                    }
                }
                else
                {
                    TextSortOrder localeOrder = (colCount == 1 ? l0 : localeOrders![i])!.Value;
                    if (EntryKeys.ValueOf(v) is not { } value
                        || !LocaleTextKeys.TryEncodeField(localeOrder, value, keyColumns[i].Ascending, key[length..], out written, TextKeyExtent.IndexedPrefix))
                    {
                        failure = $"a {v.Kind} key value for column {columns[i].Name} (sort {localeOrder})";
                        return null;
                    }
                }
                length += written;
            }
            int finishedLen = IndexKeys.FinishComposite(key, length);
            if (!appendTrailer)
            {
                return key[..finishedLen].ToArray();
            }
            byte[] entry = GC.AllocateUninitializedArray<byte>(finishedLen + 4);
            key[..finishedLen].CopyTo(entry);
            entry[finishedLen] = (byte)(root.Page >> 16);
            entry[finishedLen + 1] = (byte)(root.Page >> 8);
            entry[finishedLen + 2] = (byte)root.Page;
            entry[finishedLen + 3] = root.Row;
            return entry;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Complete leaf entry: encoded key followed by big-endian 3-byte page number and 1-byte row slot (II-05 §2).</summary>
    public static byte[] EncodeEntry(byte[] key, RowId root)
    {
        if (root.Page > LargeFileMode.LargeFileMaxPageNumber)
        {
            throw new InvalidOperationException($"Index leaf entry data page {root.Page} exceeds 24-bit ceiling {LargeFileMode.LargeFileMaxPageNumber} (0x00FF_FFFF; A-04 §4.1).");
        }
        return [.. key, (byte)(root.Page >> 16), (byte)(root.Page >> 8), (byte)root.Page, root.Row];
    }

    [SkipLocalsInit]
    internal static bool TryScanBoundaries(
        ReadOnlySpan<byte> page,
        FormatDescriptor d,
        Span<int> endsBuffer,
        out int count,
        out int prefixLength,
        out bool isLeaf,
        out string? failure)
    {
        IndexPageRules r = d.IndexPage;
        count = 0;
        prefixLength = 0;
        isLeaf = false;
        failure = null;
        if (page.Length != d.PageSize)
        {
            failure = "not a full page";
            return false;
        }
        byte kind = page[d.DataPage.Kind.Offset];
        if (kind != r.LeafKind && kind != r.InteriorKind)
        {
            failure = $"kind {kind:X2} is not an index page";
            return false;
        }
        isLeaf = kind == r.LeafKind;
        int trailer = isLeaf ? r.LeafTrailerBytes : r.InteriorTrailerBytes;
        prefixLength = (int)r.PrefixLength.Read(page);
        ReadOnlySpan<byte> mask = page.Slice(r.EntryMaskOffset, r.EntryMaskBytes);
        if ((mask[0] & 1) != 0)
        {
            failure = "boundary bit 0 cannot end a nonempty entry";
            return false;
        }
        int entryAreaBytes = r.EntryAreaBytes;
        int minSuffix = trailer - prefixLength;
        int n = 0;
        int prevEnd = 0;
        int byteIdx = 0;
        int maskLen = mask.Length;
        while (byteIdx + 8 <= maskLen)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(mask.Slice(byteIdx, 8));
            if (word != 0)
            {
                int baseBit = byteIdx * 8;
                while (word != 0)
                {
                    int b = baseBit + BitOperations.TrailingZeroCount(word);
                    if (b > entryAreaBytes)
                    {
                        failure = $"boundary {b} claims an end outside the {entryAreaBytes}-byte entry area";
                        return false;
                    }
                    if (n >= endsBuffer.Length)
                    {
                        failure = $"entry count exceeds buffer ({endsBuffer.Length})";
                        return false;
                    }
                    if (n == 0)
                    {
                        if (prefixLength > b)
                        {
                            failure = $"{r.PrefixLength.Id}: prefix {prefixLength} exceeds the first entry end {b}";
                            return false;
                        }
                        if (b < trailer)
                        {
                            failure = $"entry 0 has {b} bytes, fewer than its {trailer}-byte trailer";
                            return false;
                        }
                    }
                    else if (b - prevEnd < minSuffix)
                    {
                        failure = $"entry {n} has {prefixLength + (b - prevEnd)} bytes, fewer than its {trailer}-byte trailer";
                        return false;
                    }
                    endsBuffer[n++] = b;
                    prevEnd = b;
                    word &= word - 1;
                }
            }
            byteIdx += 8;
        }
        for (; byteIdx < maskLen; byteIdx++)
        {
            uint bv = mask[byteIdx];
            if (bv != 0)
            {
                int baseBit = byteIdx * 8;
                while (bv != 0)
                {
                    int b = baseBit + BitOperations.TrailingZeroCount(bv);
                    if (b > entryAreaBytes)
                    {
                        failure = $"boundary {b} claims an end outside the {entryAreaBytes}-byte entry area";
                        return false;
                    }
                    if (n >= endsBuffer.Length)
                    {
                        failure = $"entry count exceeds buffer ({endsBuffer.Length})";
                        return false;
                    }
                    if (n == 0)
                    {
                        if (prefixLength > b)
                        {
                            failure = $"{r.PrefixLength.Id}: prefix {prefixLength} exceeds the first entry end {b}";
                            return false;
                        }
                        if (b < trailer)
                        {
                            failure = $"entry 0 has {b} bytes, fewer than its {trailer}-byte trailer";
                            return false;
                        }
                    }
                    else if (b - prevEnd < minSuffix)
                    {
                        failure = $"entry {n} has {prefixLength + (b - prevEnd)} bytes, fewer than its {trailer}-byte trailer";
                        return false;
                    }
                    endsBuffer[n++] = b;
                    prevEnd = b;
                    bv &= bv - 1;
                }
            }
        }
        if (n == 0 && prefixLength != 0)
        {
            failure = $"{r.PrefixLength.Id}: an empty page with prefix length {prefixLength}";
            return false;
        }
        count = n;
        return true;
    }

    internal static int CompareStoredEntry(
        ReadOnlySpan<byte> area,
        ReadOnlySpan<int> ends,
        int prefixLength,
        int index,
        ReadOnlySpan<byte> target)
    {
        if (index == 0)
        {
            return area[..ends[0]].SequenceCompareTo(target);
        }
        int suffixStart = ends[index - 1];
        int suffixLen = ends[index] - suffixStart;
        if (prefixLength > 0)
        {
            int pCmp = area[..prefixLength].SequenceCompareTo(target.Length >= prefixLength ? target[..prefixLength] : target);
            if (pCmp != 0)
            {
                return pCmp;
            }
            return area.Slice(suffixStart, suffixLen).SequenceCompareTo(target[prefixLength..]);
        }
        return area.Slice(suffixStart, suffixLen).SequenceCompareTo(target);
    }

    internal static int CompareEntryWithoutTrailer(
        ReadOnlySpan<byte> area,
        ReadOnlySpan<int> ends,
        int prefixLength,
        int index,
        int trailerBytes,
        ReadOnlySpan<byte> target)
    {
        if (index == 0)
        {
            return area[..(ends[0] - trailerBytes)].SequenceCompareTo(target);
        }
        int suffixStart = ends[index - 1];
        int suffixLen = ends[index] - suffixStart;
        int keyLen = prefixLength + suffixLen - trailerBytes;
        if (prefixLength == 0)
        {
            return area.Slice(suffixStart, keyLen).SequenceCompareTo(target);
        }
        if (keyLen <= prefixLength)
        {
            return area[..keyLen].SequenceCompareTo(target);
        }
        int pCmp = area[..prefixLength].SequenceCompareTo(target.Length >= prefixLength ? target[..prefixLength] : target);
        if (pCmp != 0)
        {
            return pCmp;
        }
        return area.Slice(suffixStart, keyLen - prefixLength).SequenceCompareTo(target[prefixLength..]);
    }

    internal static int CompareEntryKeyAgainstBoundPrefix(
        ReadOnlySpan<byte> area,
        ReadOnlySpan<int> ends,
        int prefixLength,
        int index,
        int trailerBytes,
        ReadOnlySpan<byte> boundKey,
        out bool startsWith)
    {
        if (index == 0)
        {
            ReadOnlySpan<byte> k = area[..(ends[0] - trailerBytes)];
            int cut = Math.Min(k.Length, boundKey.Length);
            int cmp = k[..cut].SequenceCompareTo(boundKey[..cut]);
            if (cmp != 0)
            {
                startsWith = false;
                return cmp;
            }
            startsWith = k.Length >= boundKey.Length;
            return k.Length < boundKey.Length ? -1 : 0;
        }
        int suffixStart = ends[index - 1];
        int suffixLen = ends[index] - suffixStart;
        int keyLen = prefixLength + suffixLen - trailerBytes;
        int totalCut = Math.Min(keyLen, boundKey.Length);
        int pCut = Math.Min(prefixLength, totalCut);
        if (pCut > 0)
        {
            int pCmp = area[..pCut].SequenceCompareTo(boundKey[..pCut]);
            if (pCmp != 0)
            {
                startsWith = false;
                return pCmp;
            }
        }
        int sCut = totalCut - pCut;
        if (sCut > 0)
        {
            int sCmp = area.Slice(suffixStart, sCut).SequenceCompareTo(boundKey.Slice(pCut, sCut));
            if (sCmp != 0)
            {
                startsWith = false;
                return sCmp;
            }
        }
        startsWith = keyLen >= boundKey.Length;
        return keyLen < boundKey.Length ? -1 : 0;
    }

    internal static uint ReadBigEndianTrailerUInt32(
        ReadOnlySpan<byte> area,
        ReadOnlySpan<int> ends,
        int prefixLength,
        int index)
    {
        if (index == 0)
        {
            return BinaryPrimitives.ReadUInt32BigEndian(area.Slice(ends[0] - 4, 4));
        }
        int suffixStart = ends[index - 1];
        int suffixLen = ends[index] - suffixStart;
        if (suffixLen >= 4)
        {
            return BinaryPrimitives.ReadUInt32BigEndian(area.Slice(ends[index] - 4, 4));
        }
        Span<byte> tail = stackalloc byte[4];
        int fromPrefix = 4 - suffixLen;
        area.Slice(prefixLength - fromPrefix, fromPrefix).CopyTo(tail);
        area.Slice(suffixStart, suffixLen).CopyTo(tail[fromPrefix..]);
        return BinaryPrimitives.ReadUInt32BigEndian(tail);
    }

    internal static RowId ReadLeafRowId(
        ReadOnlySpan<byte> area,
        ReadOnlySpan<int> ends,
        int prefixLength,
        int index)
    {
        uint raw = ReadBigEndianTrailerUInt32(area, ends, prefixLength, index);
        return new RowId(raw >> 8, (byte)raw);
    }

    /// <summary>
    /// Fast zero-allocation exact-key first-match probe for non-Null single/compound keys (W-01/perf Wave 13C):
    /// descends via <see cref="PinLeaseResult"/> + stack boundary arrays, validates TableDef page ownership and physical
    /// index OwnedMap membership, and returns <see langword="false"/> to fall back to <see cref="IndexNavigator"/> on
    /// any ambiguous boundary, self-match, cycle, or structural anomaly so exact error predicates are preserved.
    /// </summary>
    [SkipLocalsInit]
    public static bool TryFindFirstExactKey(
        PageSource source,
        FormatDescriptor d,
        PhysicalIndex physical,
        uint ownerTableDefPage,
        ReadOnlySpan<byte> exactKey,
        RowId? excludeSelf,
        out bool found,
        out RowId matchedRow)
    {
        found = false;
        matchedRow = default;
        if (source.HasWorkingPages)
        {
            return false;
        }
        IndexPageRules r = d.IndexPage;
        RowLocator effectiveOwned = physical.OwnedMap.Page != 0
            ? UsageMapRelocator.ResolveEffectiveIndexOwnedMap(ownerTableDefPage, physical.Number, physical.OwnedMap, source, d)
            : default;
        Span<int> ends = stackalloc int[StackBoundaryEntries];
        var visited = new VisitedSet<uint>(stackalloc uint[64]);
        uint page = physical.RootPage;
        while (true)
        {
            if (!visited.Add(page))
            {
                return false;
            }
            if (page != physical.RootPage && effectiveOwned.Page != 0)
            {
                if (!UsageMaps.ContainsPage(source, d, effectiveOwned, page, out _, out TraversalFailure? ownFail) || ownFail is not null)
                {
                    return false;
                }
            }
            using PinLeaseResult pin = source.PinLease(page);
            if (!pin.Succeeded || pin.Bytes.Length != d.PageSize)
            {
                return false;
            }
            if (!TryScanBoundaries(pin.Bytes, d, ends, out int count, out int prefixLength, out bool isLeaf, out _))
            {
                return false;
            }
            if ((uint)r.Owner.Read(pin.Bytes) != ownerTableDefPage)
            {
                return false;
            }
            ReadOnlySpan<byte> area = pin.Bytes.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
            int trailer = isLeaf ? r.LeafTrailerBytes : r.InteriorTrailerBytes;
            int low = 0, high = count;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                int cmp = CompareEntryWithoutTrailer(area, ends, prefixLength, mid, trailer, exactKey);
                if (cmp >= 0)
                {
                    high = mid;
                }
                else
                {
                    low = mid + 1;
                }
            }
            if (isLeaf)
            {
                if (low < count)
                {
                    int cmp = CompareEntryWithoutTrailer(area, ends, prefixLength, low, trailer, exactKey);
                    if (cmp == 0)
                    {
                        RowId candidate = ReadLeafRowId(area, ends, prefixLength, low);
                        if (excludeSelf is { } self && candidate == self)
                        {
                            return false;
                        }
                        found = true;
                        matchedRow = candidate;
                        return true;
                    }
                    // Strictly between entries on this leaf (or before first entry of a single-page root leaf):
                    // proven absent without touching peer leaves. If low == 0 on a non-root leaf, fall back to
                    // IndexNavigator so any non-standard fence layout is checked identically.
                    if (low > 0 || page == physical.RootPage)
                    {
                        return true;
                    }
                }
                return false;
            }
            uint nextChild;
            if (low < count)
            {
                nextChild = ReadBigEndianTrailerUInt32(area, ends, prefixLength, low);
            }
            else
            {
                uint tail = (uint)r.TailChild.Read(pin.Bytes);
                nextChild = tail != 0 ? tail : (count > 0 ? ReadBigEndianTrailerUInt32(area, ends, prefixLength, count - 1) : 0);
            }
            if (nextChild == 0)
            {
                return false;
            }
            page = nextChild;
        }
    }

    internal static uint ReadBigEndianBytesBeforeTrailerUInt32(
        ReadOnlySpan<byte> area,
        ReadOnlySpan<int> ends,
        int prefixLength,
        int index,
        int bytesFromEnd)
    {
        if (index == 0)
        {
            return BinaryPrimitives.ReadUInt32BigEndian(area.Slice(ends[0] - bytesFromEnd, 4));
        }
        int suffixStart = ends[index - 1];
        int suffixLen = ends[index] - suffixStart;
        int totalLen = prefixLength + suffixLen;
        int logicalStart = totalLen - bytesFromEnd;
        if (logicalStart >= prefixLength)
        {
            return BinaryPrimitives.ReadUInt32BigEndian(area.Slice(suffixStart + (logicalStart - prefixLength), 4));
        }
        if (logicalStart + 4 <= prefixLength)
        {
            return BinaryPrimitives.ReadUInt32BigEndian(area.Slice(logicalStart, 4));
        }
        Span<byte> buf = stackalloc byte[4];
        int fromPrefix = prefixLength - logicalStart;
        area.Slice(logicalStart, fromPrefix).CopyTo(buf);
        area.Slice(suffixStart, 4 - fromPrefix).CopyTo(buf[fromPrefix..]);
        return BinaryPrimitives.ReadUInt32BigEndian(buf);
    }

    /// <summary>
    /// Fast zero-allocation equality probe matching <see cref="IndexNavigator.LowerBound"/> +
    /// <see cref="IndexNavigator.KeyMatches"/> for <see cref="StoredUniqueProbe"/>.
    /// </summary>
    [SkipLocalsInit]
    internal static bool TryFindEqualKey(
        PageSource source,
        FormatDescriptor d,
        PhysicalIndex physical,
        uint ownerTableDefPage,
        ReadOnlySpan<byte> seekKey,
        out bool found,
        out RowId matchedRow)
    {
        found = false;
        matchedRow = default;
        IndexPageRules r = d.IndexPage;
        Span<int> ends = stackalloc int[StackBoundaryEntries];
        var visited = new VisitedSet<uint>(stackalloc uint[64]);
        uint page = physical.RootPage;
        while (true)
        {
            if (!visited.Add(page))
            {
                return false;
            }
            using PinLeaseResult pin = source.PinLease(page);
            if (!pin.Succeeded)
            {
                return false;
            }
            if (!TryScanBoundaries(pin.Bytes, d, ends, out int count, out int prefixLength, out bool isLeaf, out _))
            {
                return false;
            }
            if ((uint)r.Owner.Read(pin.Bytes) != ownerTableDefPage)
            {
                return false;
            }
            ReadOnlySpan<byte> area = pin.Bytes.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
            int trailer = isLeaf ? r.LeafTrailerBytes : r.InteriorTrailerBytes;
            int low = 0, high = count;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                int cmp = CompareEntryKeyAgainstBoundPrefix(area, ends, prefixLength, mid, trailer, seekKey, out _);
                if (cmp >= 0)
                {
                    high = mid;
                }
                else
                {
                    low = mid + 1;
                }
            }
            if (isLeaf)
            {
                if (low < count)
                {
                    _ = CompareEntryKeyAgainstBoundPrefix(area, ends, prefixLength, low, trailer, seekKey, out bool matches);
                    if (matches)
                    {
                        found = true;
                        matchedRow = ReadLeafRowId(area, ends, prefixLength, low);
                    }
                    return true;
                }
                uint nextPeer = (uint)r.NextPeer.Read(pin.Bytes);
                if (nextPeer == 0)
                {
                    return true;
                }
                return TryFindEqualKeyInNextPeers(source, d, physical, ownerTableDefPage, page, nextPeer, seekKey, out found, out matchedRow);
            }
            uint nextChild;
            if (low < count)
            {
                nextChild = ReadBigEndianTrailerUInt32(area, ends, prefixLength, low);
            }
            else
            {
                uint tail = (uint)r.TailChild.Read(pin.Bytes);
                nextChild = tail != 0 ? tail : (count > 0 ? ReadBigEndianTrailerUInt32(area, ends, prefixLength, count - 1) : 0);
            }
            if (nextChild == 0)
            {
                return false;
            }
            page = nextChild;
        }
    }

    [SkipLocalsInit]
    private static bool TryFindEqualKeyInNextPeers(
        PageSource source,
        FormatDescriptor d,
        PhysicalIndex physical,
        uint ownerTableDefPage,
        uint startLeaf,
        uint nextPeer,
        ReadOnlySpan<byte> seekKey,
        out bool found,
        out RowId matchedRow)
    {
        found = false;
        matchedRow = default;
        IndexPageRules r = d.IndexPage;
        Span<int> ends = stackalloc int[StackBoundaryEntries];
        var visited = new VisitedSet<uint>(stackalloc uint[16], (int)LargeFileMode.LargeFileMaxPages);
        visited.Add(startLeaf);
        uint page = nextPeer;
        while (page != 0)
        {
            if (!visited.Add(page))
            {
                return false;
            }
            if (page != physical.RootPage
                && physical.OwnedMap.Page != 0
                && !UsageMaps.ContainsPage(source, d, physical.OwnedMap, page, out _, out _))
            {
                return false;
            }
            using PinLeaseResult pin = source.PinLease(page);
            if (!pin.Succeeded)
            {
                return false;
            }
            if (!TryScanBoundaries(pin.Bytes, d, ends, out int count, out int prefixLength, out bool isLeaf, out _)
                || !isLeaf
                || (uint)r.Owner.Read(pin.Bytes) != ownerTableDefPage)
            {
                return false;
            }
            if (count > 0)
            {
                ReadOnlySpan<byte> area = pin.Bytes.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
                _ = CompareEntryKeyAgainstBoundPrefix(area, ends, prefixLength, 0, r.LeafTrailerBytes, seekKey, out bool matches);
                if (matches)
                {
                    found = true;
                    matchedRow = ReadLeafRowId(area, ends, prefixLength, 0);
                }
                return true;
            }
            page = (uint)r.NextPeer.Read(pin.Bytes);
        }
        return true;
    }

    private static bool TryCheckAppendAtEnd(
        ReadOnlySpan<byte> page,
        ReadOnlySpan<byte> newEntry,
        FormatDescriptor d,
        out int prefixLength,
        out int oldUsed,
        out int prevEnd,
        out int newUsed,
        out int trailer)
    {
        IndexPageRules r = d.IndexPage;
        prefixLength = 0;
        oldUsed = 0;
        prevEnd = 0;
        newUsed = 0;
        trailer = 0;
        if (page.Length != d.PageSize)
        {
            return false;
        }
        byte kind = page[d.DataPage.Kind.Offset];
        if (kind != r.LeafKind)
        {
            return false;
        }
        trailer = r.LeafTrailerBytes;
        int entryAreaBytes = r.EntryAreaBytes;
        int freeCount = (int)r.FreeCount.Read(page);
        oldUsed = entryAreaBytes - freeCount;
        if (oldUsed <= 0 || oldUsed > entryAreaBytes)
        {
            return false;
        }
        prefixLength = (int)r.PrefixLength.Read(page);
        if (newEntry.Length < prefixLength)
        {
            return false;
        }
        newUsed = oldUsed + (newEntry.Length - prefixLength);
        if (newUsed > entryAreaBytes)
        {
            return false;
        }
        ReadOnlySpan<byte> mask = page.Slice(r.EntryMaskOffset, r.EntryMaskBytes);
        if ((mask[0] & 1) != 0)
        {
            return false;
        }
        int endByte = oldUsed >> 3;
        int endBit = oldUsed & 7;
        if ((mask[endByte] & (1 << endBit)) == 0)
        {
            return false;
        }
        // Verify no boundary bit is set strictly after oldUsed.
        if ((mask[endByte] >> (endBit + 1)) != 0)
        {
            return false;
        }
        int checkByte = endByte + 1;
        int maskLen = mask.Length;
        while (checkByte + 8 <= maskLen)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(mask.Slice(checkByte, 8)) != 0)
            {
                return false;
            }
            checkByte += 8;
        }
        for (; checkByte < maskLen; checkByte++)
        {
            if (mask[checkByte] != 0)
            {
                return false;
            }
        }
        // Find the previous boundary bit strictly below oldUsed (0 if oldUsed is entry 0).
        int prev = 0;
        int loMask = endBit == 0 ? 0 : (mask[endByte] & ((1 << endBit) - 1));
        if (loMask != 0)
        {
            prev = (endByte << 3) + (31 - BitOperations.LeadingZeroCount((uint)loMask));
        }
        else
        {
            for (int b = endByte - 1; b >= 0; b--)
            {
                uint bv = mask[b];
                if (bv != 0)
                {
                    prev = (b << 3) + (31 - BitOperations.LeadingZeroCount(bv));
                    break;
                }
            }
        }
        prevEnd = prev;
        ReadOnlySpan<byte> area = page.Slice(r.EntryAreaOffset, entryAreaBytes);
        if (prev == 0)
        {
            if (prefixLength > oldUsed || oldUsed < trailer)
            {
                return false;
            }
            if (prefixLength > 0 && !newEntry[..prefixLength].SequenceEqual(area[..prefixLength]))
            {
                return false;
            }
            return area[..oldUsed].SequenceCompareTo(newEntry) < 0;
        }
        if (prefixLength + (oldUsed - prev) < trailer)
        {
            return false;
        }
        // Validate entry 0's boundary (first set bit in mask) so corrupt pages with prefixLength > ends[0] or ends[0] < trailer never take the fast path.
        int firstEnd = 0;
        for (int b = 0; b <= endByte; b++)
        {
            uint bv = mask[b];
            if (bv != 0)
            {
                firstEnd = (b << 3) + BitOperations.TrailingZeroCount(bv);
                break;
            }
        }
        if (firstEnd < trailer || prefixLength > firstEnd)
        {
            return false;
        }
        if (prefixLength > 0)
        {
            if (!newEntry[..prefixLength].SequenceEqual(area[..prefixLength]))
            {
                return false;
            }
            return area[prev..oldUsed].SequenceCompareTo(newEntry[prefixLength..]) < 0;
        }
        return area[prev..oldUsed].SequenceCompareTo(newEntry) < 0;
    }

    /// <summary>
    /// Zero-allocation read-only analysis of inserting <paramref name="newEntry"/> (with key <paramref name="newKey"/>)
    /// into a leaf page: validates the leaf, checks whether <paramref name="newEntry"/> fits (or can recompress from
    /// prefix 0), and determines <paramref name="keyPresent"/> from adjacent entries whenever possible.
    /// </summary>
    [SkipLocalsInit]
    internal static bool TryAnalyzeLeafInsert(
        ReadOnlySpan<byte> page,
        ReadOnlySpan<byte> newEntry,
        ReadOnlySpan<byte> newKey,
        uint expectedOwner,
        FormatDescriptor d,
        out bool canApply,
        out bool keyPresentKnown,
        out bool keyPresent,
        out string? failure) =>
        TryAnalyzeLeafInsert(page, newEntry, newKey, expectedOwner, d, out canApply, out keyPresentKnown, out keyPresent, out _, out failure);

    [SkipLocalsInit]
    internal static bool TryAnalyzeLeafInsert(
        ReadOnlySpan<byte> page,
        ReadOnlySpan<byte> newEntry,
        ReadOnlySpan<byte> newKey,
        uint expectedOwner,
        FormatDescriptor d,
        out bool canApply,
        out bool keyPresentKnown,
        out bool keyPresent,
        out bool payloadOverflow,
        out string? failure)
    {
        canApply = false;
        keyPresentKnown = false;
        keyPresent = false;
        payloadOverflow = false;
        IndexPageRules r = d.IndexPage;
        if (newEntry.Length > 0
            && TryCheckAppendAtEnd(page, newEntry, d, out int fastPrefix, out int fastOldUsed, out int fastPrevEnd, out _, out int fastTrailer))
        {
            if ((uint)r.Owner.Read(page) != expectedOwner)
            {
                failure = $"index page is owned by TableDef {(uint)r.Owner.Read(page)}, not {expectedOwner}";
                return false;
            }
            ReadOnlySpan<byte> fastArea = page.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
            int lastKeyLen = (fastPrevEnd == 0 ? fastOldUsed : fastPrefix + (fastOldUsed - fastPrevEnd)) - fastTrailer;
            int totalCut = Math.Min(lastKeyLen, newKey.Length);
            int cmp = 0;
            if (fastPrevEnd == 0)
            {
                cmp = fastArea[..totalCut].SequenceCompareTo(newKey[..totalCut]);
            }
            else
            {
                int pCut = Math.Min(fastPrefix, totalCut);
                if (pCut > 0)
                {
                    cmp = fastArea[..pCut].SequenceCompareTo(newKey[..pCut]);
                }
                if (cmp == 0)
                {
                    int sCut = totalCut - pCut;
                    if (sCut > 0)
                    {
                        cmp = fastArea.Slice(fastPrevEnd, sCut).SequenceCompareTo(newKey.Slice(pCut, sCut));
                    }
                }
            }
            bool fastLeftMatches = cmp == 0 && lastKeyLen >= newKey.Length;
            bool fastLeftStrictlyLess = cmp < 0 || (cmp == 0 && lastKeyLen < newKey.Length);
            if (fastLeftMatches)
            {
                keyPresentKnown = true;
                keyPresent = true;
            }
            else if (fastLeftStrictlyLess && (uint)r.NextPeer.Read(page) == 0)
            {
                keyPresentKnown = true;
                keyPresent = false;
            }
            canApply = true;
            failure = null;
            return true;
        }
        Span<int> ends = stackalloc int[StackBoundaryEntries];
        if (!TryScanBoundaries(page, d, ends, out int count, out int prefixLength, out bool isLeaf, out failure))
        {
            return false;
        }
        if (!isLeaf)
        {
            failure = "not an index leaf";
            return false;
        }
        if ((uint)r.Owner.Read(page) != expectedOwner)
        {
            failure = $"index page is owned by TableDef {(uint)r.Owner.Read(page)}, not {expectedOwner}";
            return false;
        }
        ReadOnlySpan<byte> area = page.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
        int low = 0, high = count;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            int cmp = CompareStoredEntry(area, ends, prefixLength, mid, newEntry);
            if (cmp == 0)
            {
                failure = "the entry is already on the leaf";
                keyPresentKnown = true;
                keyPresent = true;
                return true;
            }
            if (cmp < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }
        int to = low;

        bool leftMatches = false;
        bool leftStrictlyLess;
        if (to > 0)
        {
            int lCmp = CompareEntryKeyAgainstBoundPrefix(area, ends, prefixLength, to - 1, r.LeafTrailerBytes, newKey, out leftMatches);
            leftStrictlyLess = lCmp < 0;
        }
        else
        {
            leftStrictlyLess = (uint)r.PreviousPeer.Read(page) == 0;
        }
        bool rightMatches = false;
        bool rightStrictlyGreater;
        if (to < count)
        {
            int rCmp = CompareEntryKeyAgainstBoundPrefix(area, ends, prefixLength, to, r.LeafTrailerBytes, newKey, out rightMatches);
            rightStrictlyGreater = rCmp > 0;
        }
        else
        {
            rightStrictlyGreater = (uint)r.NextPeer.Read(page) == 0;
        }

        if (leftMatches || rightMatches)
        {
            keyPresentKnown = true;
            keyPresent = true;
        }
        else if (leftStrictlyLess && rightStrictlyGreater)
        {
            keyPresentKnown = true;
            keyPresent = false;
        }

        if (newEntry.Length == 0)
        {
            failure = "entry is empty";
            return true;
        }
        if (count > 0 && prefixLength > 0
            && (newEntry.Length < prefixLength || !newEntry[..prefixLength].SequenceEqual(area[..prefixLength])))
        {
            failure = $"new entry does not start with the leaf's {prefixLength}-byte prefix (gqv4)";
            return true;
        }
        int prefix = count == 0 ? 0 : prefixLength;
        int oldUsed = count == 0 ? 0 : ends[count - 1];
        int delta = count == 0 ? newEntry.Length : newEntry.Length - prefix;
        int newUsed = oldUsed + delta;
        if (newUsed <= r.EntryAreaBytes)
        {
            canApply = true;
            failure = null;
            return true;
        }
        if (prefix == 0 && count > 0)
        {
            ReadOnlySpan<byte> firstEntry = to == 0 ? newEntry : area[..ends[0]];
            ReadOnlySpan<byte> lastEntry = to == count
                ? newEntry
                : (count == 1 ? area[..ends[0]] : area[ends[count - 2]..ends[count - 1]]);
            int common = firstEntry.CommonPrefixLength(lastEntry);
            if (common > 0 && newUsed - (count * common) <= r.EntryAreaBytes)
            {
                canApply = true;
                failure = null;
                return true;
            }
        }
        payloadOverflow = true;
        failure = $"{newUsed} payload bytes do not fit the {r.EntryAreaBytes}-byte entry area";
        return true;
    }

    [SkipLocalsInit]
    public static bool TryApply(Span<byte> page, ReadOnlySpan<byte> newEntry, FormatDescriptor d, out string? failure, bool allowRecompress = true)
    {
        if (newEntry.Length == 0)
        {
            failure = "entry is empty";
            return false;
        }
        IndexPageRules r = d.IndexPage;
        if (TryCheckAppendAtEnd(page, newEntry, d, out int fastPrefix, out int fastOldUsed, out _, out int fastNewUsed, out _))
        {
            Span<byte> fastArea = page.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
            Span<byte> fastMask = page.Slice(r.EntryMaskOffset, r.EntryMaskBytes);
            newEntry[fastPrefix..].CopyTo(fastArea[fastOldUsed..]);
            fastMask[fastNewUsed >> 3] |= (byte)(1 << (fastNewUsed & 7));
            r.FreeCount.Write(page, (ulong)(r.EntryAreaBytes - fastNewUsed));
            failure = null;
            return true;
        }
        Span<int> ends = stackalloc int[StackBoundaryEntries];
        if (!TryScanBoundaries(page, d, ends, out int count, out int prefixLength, out _, out failure))
        {
            return false;
        }
        Span<byte> area = page.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
        if (count > 0 && prefixLength > 0
            && (newEntry.Length < prefixLength || !newEntry[..prefixLength].SequenceEqual(area[..prefixLength])))
        {
            failure = $"new entry does not start with the leaf's {prefixLength}-byte prefix (gqv4)";
            return false;
        }
        int low = 0, high = count;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            int cmp = CompareStoredEntry(area, ends, prefixLength, mid, newEntry);
            if (cmp == 0)
            {
                failure = "the entry is already on the leaf";
                return false;
            }
            if (cmp < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }
        int to = low;
        int prefix = count == 0 ? 0 : prefixLength;
        int oldUsed = count == 0 ? 0 : ends[count - 1];
        int delta = count == 0 ? newEntry.Length : newEntry.Length - prefix;
        int newUsed = oldUsed + delta;
        if (newUsed <= r.EntryAreaBytes)
        {
            Span<byte> mask = page.Slice(r.EntryMaskOffset, r.EntryMaskBytes);
            if (to == count)
            {
                ReadOnlySpan<byte> toWrite = count == 0 ? newEntry : newEntry[prefix..];
                toWrite.CopyTo(area[oldUsed..]);
                mask[newUsed / 8] |= (byte)(1 << (newUsed % 8));
            }
            else if (to > 0)
            {
                int insertAtByte = ends[to - 1];
                area[insertAtByte..oldUsed].CopyTo(area[(insertAtByte + delta)..]);
                newEntry[prefix..].CopyTo(area[insertAtByte..]);
                for (int i = to; i < count; i++)
                {
                    int b = ends[i];
                    mask[b / 8] &= (byte)~(1 << (b % 8));
                }
                int newBit = insertAtByte + delta;
                mask[newBit / 8] |= (byte)(1 << (newBit % 8));
                for (int i = to; i < count; i++)
                {
                    int nb = ends[i] + delta;
                    mask[nb / 8] |= (byte)(1 << (nb % 8));
                }
            }
            else
            {
                area[prefix..oldUsed].CopyTo(area[newEntry.Length..]);
                newEntry.CopyTo(area);
                for (int i = 0; i < count; i++)
                {
                    int b = ends[i];
                    mask[b / 8] &= (byte)~(1 << (b % 8));
                }
                mask[newEntry.Length / 8] |= (byte)(1 << (newEntry.Length % 8));
                for (int i = 0; i < count; i++)
                {
                    int nb = ends[i] + delta;
                    mask[nb / 8] |= (byte)(1 << (nb % 8));
                }
            }
            r.PrefixLength.Write(page, (ulong)prefix);
            r.FreeCount.Write(page, (ulong)(r.EntryAreaBytes - newUsed));
            failure = null;
            return true;
        }
        // Rewrite when full: only a leaf that stores prefix 0 is rewritten under its entries' common prefix, wherever it
        // lies; a leaf with a stored prefix splits instead (qualified.md gqv4 "Rewrite when full", r-q17-growth: the root at
        // its 402nd entry, leaf 48 of split-long-descending-sync with its next peer 49; split-inner-below and -middle leaf 48
        // full at 516 entries under prefix 2 although its entries share 3).
        if (!allowRecompress || prefix != 0 || count == 0)
        {
            failure = $"{newUsed} payload bytes do not fit the {r.EntryAreaBytes}-byte entry area";
            return false;
        }
        ReadOnlySpan<byte> first = to == 0 ? newEntry : area[..ends[0]];
        ReadOnlySpan<byte> last = to == count
            ? newEntry
            : (count == 1 ? area[..ends[0]] : area[ends[count - 2]..ends[count - 1]]);
        int common = first.CommonPrefixLength(last);
        if (common == 0 || newUsed - (count * common) > r.EntryAreaBytes)
        {
            failure = $"{newUsed} payload bytes do not fit the {r.EntryAreaBytes}-byte entry area";
            return false;
        }
        IndexPage? leaf = IndexPages.Decode(page, d, out failure);
        if (leaf is null)
        {
            return false;
        }
        List<byte[]> entries = [.. IndexPages.Entries(leaf)];
        entries.Insert(to, newEntry.ToArray());
        return IndexPages.TryWriteEntries(page, entries, common, d, out failure);
    }
}

/// <summary>One index entry removed from an existing leaf (II-05 §2, W-05/growth-structural-closure).</summary>
public sealed class IndexEntryDelete(byte[] oldEntry, FormatDescriptor d) : IPageDelta
{
    public bool IsDeterministicWholePageCompactable => true;

    private const int StackBoundaryEntries = 4096;

    internal enum DeleteValidationKind : byte
    {
        None = 0,
        Structural = 1,
        MissingEntry = 2,
        RewriteInvalid = 3,
    }

    public ReadOnlySpan<byte> OldEntry => oldEntry;

    public void Apply(Span<byte> decodedPage)
    {
        if (!TryApply(decodedPage, oldEntry, d, out string? failure))
        {
            throw new FormatViolationException($"Index entry delete: {failure}");
        }
    }

    /// <summary>
    /// Shared zero-allocation validator for leaf deletion (W-01/perf Wave 11): verifies leaf structure, locates the
    /// first occurrence of <paramref name="oldEntry"/>, and validates strict ascending order of all surviving entries
    /// (matching <see cref="IndexPages.TryWriteEntries"/>). Guarantees that analysis and application agree identically
    /// on every valid and malformed leaf.
    /// </summary>
    [SkipLocalsInit]
    private static bool TryValidateDelete(
        ReadOnlySpan<byte> page,
        ReadOnlySpan<byte> oldEntry,
        FormatDescriptor d,
        Span<int> ends,
        out int count,
        out int prefixLength,
        out int deleteIndex,
        out DeleteValidationKind failureKind,
        out string? failure)
    {
        count = 0;
        prefixLength = 0;
        deleteIndex = -1;
        failureKind = DeleteValidationKind.None;
        if (!IndexEntryInsert.TryScanBoundaries(page, d, ends, out count, out prefixLength, out bool isLeaf, out failure))
        {
            failureKind = DeleteValidationKind.Structural;
            return false;
        }
        if (!isLeaf)
        {
            failureKind = DeleteValidationKind.Structural;
            failure = "not an index leaf";
            return false;
        }
        return TryValidateDeleteFromBoundaries(page, ends, count, prefixLength, oldEntry, d, out deleteIndex, out failureKind, out failure);
    }

    /// <summary>
    /// Shared post-boundary-scan delete validation (first-match membership + strict surviving-entry ordering)
    /// used by both <see cref="TryValidateDelete"/> and <see cref="SameWidthWriter"/>'s fast leaf descent
    /// (Wave 19B; preserves exact duplicate-entry semantics without rescanning boundaries).
    /// </summary>
    internal static bool TryValidateDeleteFromBoundaries(
        ReadOnlySpan<byte> page,
        ReadOnlySpan<int> ends,
        int count,
        int prefixLength,
        ReadOnlySpan<byte> oldEntry,
        FormatDescriptor d,
        out int deleteIndex,
        out DeleteValidationKind failureKind,
        out string? failure)
    {
        deleteIndex = -1;
        failureKind = DeleteValidationKind.None;
        if (count == 0 || oldEntry.Length == 0)
        {
            failureKind = DeleteValidationKind.MissingEntry;
            failure = "the old entry is not on the leaf";
            return false;
        }
        IndexPageRules r = d.IndexPage;
        ReadOnlySpan<byte> area = page.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
        if (prefixLength > 0
            && (oldEntry.Length < prefixLength || !oldEntry[..prefixLength].SequenceEqual(area[..prefixLength])))
        {
            failureKind = DeleteValidationKind.MissingEntry;
            failure = "the old entry is not on the leaf";
            return false;
        }
        ReadOnlySpan<byte> targetSuffix = oldEntry[prefixLength..];
        ReadOnlySpan<byte> prevSurvivor = default;
        bool hasPrevSurvivor = false;
        int survivingOrdinal = 0;
        int orderFailIdx = -1;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> cur = i == 0
                ? area[prefixLength..ends[0]]
                : area[ends[i - 1]..ends[i]];
            if (deleteIndex < 0 && cur.SequenceEqual(targetSuffix))
            {
                deleteIndex = i;
                continue;
            }
            if (orderFailIdx < 0 && hasPrevSurvivor && prevSurvivor.SequenceCompareTo(cur) >= 0)
            {
                orderFailIdx = survivingOrdinal;
            }
            prevSurvivor = cur;
            hasPrevSurvivor = true;
            survivingOrdinal++;
        }
        if (deleteIndex < 0)
        {
            failureKind = DeleteValidationKind.MissingEntry;
            failure = "the old entry is not on the leaf";
            return false;
        }
        if (orderFailIdx >= 0)
        {
            failureKind = DeleteValidationKind.RewriteInvalid;
            failure = $"entry {orderFailIdx} does not follow entry {orderFailIdx - 1}";
            return false;
        }
        failure = null;
        return true;
    }

    /// <summary>
    /// Zero-allocation read-only validation of deleting <paramref name="oldEntry"/> from a leaf page, using the exact
    /// same structural, first-match membership, and surviving-entry ordering checks as <see cref="TryApply"/>.
    /// </summary>
    [SkipLocalsInit]
    internal static bool TryAnalyzeLeafDelete(
        ReadOnlySpan<byte> page,
        ReadOnlySpan<byte> oldEntry,
        FormatDescriptor d,
        out int entryCount,
        out DeleteValidationKind failureKind,
        out string? failure)
    {
        Span<int> ends = stackalloc int[StackBoundaryEntries];
        return TryValidateDelete(page, oldEntry, d, ends, out entryCount, out _, out _, out failureKind, out failure);
    }

    [SkipLocalsInit]
    internal static bool TryApply(Span<byte> page, ReadOnlySpan<byte> oldEntry, FormatDescriptor d, out string? failure)
    {
        Span<int> ends = stackalloc int[StackBoundaryEntries];
        if (!TryValidateDelete(page, oldEntry, d, ends, out int count, out int prefixLength, out int at, out _, out failure))
        {
            return false;
        }
        IndexPageRules r = d.IndexPage;
        Span<byte> area = page.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
        Span<byte> mask = page.Slice(r.EntryMaskOffset, r.EntryMaskBytes);
        if (count == 1)
        {
            int b = ends[0];
            mask[b >> 3] &= (byte)~(1 << (b & 7));
            r.PrefixLength.Write(page, 0);
            r.FreeCount.Write(page, (ulong)r.EntryAreaBytes);
        }
        else if (at == 0)
        {
            int delta = ends[0] - prefixLength;
            int oldUsed = ends[count - 1];
            if (delta > 0)
            {
                area[ends[0]..oldUsed].CopyTo(area[prefixLength..]);
            }
            for (int i = 0; i < count; i++)
            {
                int b = ends[i];
                mask[b >> 3] &= (byte)~(1 << (b & 7));
            }
            for (int i = 1; i < count; i++)
            {
                int nb = ends[i] - delta;
                mask[nb >> 3] |= (byte)(1 << (nb & 7));
            }
            r.PrefixLength.Write(page, (ulong)prefixLength);
            r.FreeCount.Write(page, (ulong)(r.EntryAreaBytes - (oldUsed - delta)));
        }
        else
        {
            int start = ends[at - 1];
            int end = ends[at];
            int delta = end - start;
            int oldUsed = ends[count - 1];
            if (at < count - 1)
            {
                area[end..oldUsed].CopyTo(area[start..]);
            }
            for (int i = at; i < count; i++)
            {
                int b = ends[i];
                mask[b >> 3] &= (byte)~(1 << (b & 7));
            }
            for (int i = at + 1; i < count; i++)
            {
                int nb = ends[i] - delta;
                mask[nb >> 3] |= (byte)(1 << (nb & 7));
            }
            r.PrefixLength.Write(page, (ulong)prefixLength);
            r.FreeCount.Write(page, (ulong)(r.EntryAreaBytes - (oldUsed - delta)));
        }
        failure = null;
        return true;
    }
}

/// <summary>
/// In-place TableDef counter update on the TableDef's first page (II-04 §1.2, II-05 §1.1, R-FMT-2). The AutoNumber word
/// takes <c>autoNumberFloor</c> when it is higher, or exactly when <c>reseedAutoNumber</c> is set: the reseed of a
/// refused 3022 on the AutoNumber's own primary key (<see cref="SameWidthWriter.CompileRefusedUniqueInsert"/>).
/// </summary>
public sealed class TableDefCountsDelta(int rowCountDelta, uint? autoNumberFloor, int[] incrementUniqueEntryCounts, int[] decrementEntryCounts, FormatDescriptor d, bool reseedAutoNumber = false, uint? complexAutoNumberFloor = null) : IPageDelta
{
    public TableDefCountsDelta(int rowCountDelta, uint? autoNumberFloor, int[] incrementUniqueEntryCounts, FormatDescriptor d)
        : this(rowCountDelta, autoNumberFloor, incrementUniqueEntryCounts, [], d)
    {
    }

    public int RowCountDelta => rowCountDelta;

    public uint? AutoNumberFloor => autoNumberFloor;

    public uint? ComplexAutoNumberFloor => complexAutoNumberFloor;

    public IReadOnlyList<int> IncrementUniqueEntryCounts => incrementUniqueEntryCounts;

    public IReadOnlyList<int> DecrementEntryCounts => decrementEntryCounts;

    /// <summary>
    /// TableDef lock excludes other lockers, and counter updates compose cleanly over a same-locker non-transactional
    /// AutoNumber or refused-unique advance (II-09 §23–24).
    /// </summary>
    public DeltaFootprint Footprint => DeltaFootprint.None;

    /// <summary>In-place TableDef header/AutoNumber/index-entry counters never move UsageMap locators or segment links.</summary>
    public bool PreservesTableDefMapLocators => true;

    public bool IsDeterministicWholePageCompactable => true;

    public void Apply(Span<byte> decodedPage)
    {
        if (!TryApply(decodedPage, rowCountDelta, autoNumberFloor, reseedAutoNumber, incrementUniqueEntryCounts, decrementEntryCounts, d, out string? failure, complexAutoNumberFloor))
        {
            throw new FormatViolationException($"TableDef counts update: {failure}");
        }
    }

    /// <summary>The update <see cref="Apply"/> makes, for a compiler that checks it on a copy of the page first.</summary>
    internal static bool TryApply(
        Span<byte> firstPage,
        int rowCountDelta,
        uint? autoNumberFloor,
        bool reseedAutoNumber,
        IReadOnlyList<int> incrementUniqueEntryCounts,
        IReadOnlyList<int> decrementEntryCounts,
        FormatDescriptor d,
        out string? failure,
        uint? complexAutoNumberFloor = null)
    {
        failure = null;
        if (firstPage.Length != d.PageSize || firstPage[d.DataPage.Kind.Offset] != 0x02)
        {
            failure = "page is not a TableDef page";
            return false;
        }
        TableDefRules t = d.TableDef;
        IndexDescriptorRules ix = d.IndexDescriptor;
        if (reseedAutoNumber && autoNumberFloor is not null)
        {
            int increment = unchecked((int)(uint)t.AutoNumberIncrement.Read(firstPage));
            if (increment == 0 || (increment != 1 && rowCountDelta <= 0))
            {
                failure = $"AutoNumber reseed under non-1 increment ({increment}) is not recorded";
                return false;
            }
        }
        if (ix.EntryCount.Width != 4 || ix.EntryCount.Order != ByteOrder.Little
            || ix.UniqueEntryCount.Width != 4 || ix.UniqueEntryCount.Order != ByteOrder.Little)
        {
            if (!TableDefUpdater.TryUpdateCounts(firstPage, rowCountDelta, reseedAutoNumber ? null : autoNumberFloor, incrementUniqueEntryCounts, decrementEntryCounts, d, out failure, complexAutoNumberFloor))
            {
                return false;
            }
            if (reseedAutoNumber && autoNumberFloor is { } reseedFallback)
            {
                t.AutoNumber.Write(firstPage, reseedFallback);
            }
            return true;
        }
        long nextRows = (long)t.RowCount.Read(firstPage) + rowCountDelta;
        if (nextRows < 0 || nextRows > LargeFileMode.MaxRowsPerTable)
        {
            failure = $"TableDef RowCount delta {rowCountDelta} moves count out of range ({nextRows}; max {LargeFileMode.MaxRowsPerTable}, A-04 D-LARGE-6)";
            return false;
        }
        uint realIndexCount = (uint)t.RealIndexCount.Read(firstPage);
        for (int i = 0; i < incrementUniqueEntryCounts.Count; i++)
        {
            int idx = incrementUniqueEntryCounts[i];
            if (idx < 0 || (uint)idx >= realIndexCount)
            {
                failure = $"physical index {idx} is outside TableDef RealIndexCount ({realIndexCount})";
                return false;
            }
            long w0Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.EntryCount.Offset;
            long w1Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.UniqueEntryCount.Offset;
            if (w0Off < 0 || w1Off < 0 || w0Off + 4 > d.PageSize || w1Off + 4 > d.PageSize)
            {
                failure = $"physical index {idx} counter at logical offset {w1Off} does not lie on the TableDef's first page";
                return false;
            }
        }
        for (int i = 0; i < decrementEntryCounts.Count; i++)
        {
            int idx = decrementEntryCounts[i];
            if (idx < 0 || (uint)idx >= realIndexCount)
            {
                failure = $"physical index {idx} is outside TableDef RealIndexCount ({realIndexCount})";
                return false;
            }
            long w0Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.EntryCount.Offset;
            long w1Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.UniqueEntryCount.Offset;
            if (w0Off < 0 || w1Off < 0 || w0Off + 4 > d.PageSize || w1Off + 4 > d.PageSize)
            {
                failure = $"physical index {idx} counter at logical offset {w0Off} does not lie on the TableDef's first page";
                return false;
            }
        }
        t.RowCount.Write(firstPage, (ulong)nextRows);
        if (reseedAutoNumber && autoNumberFloor is { } reseed)
        {
            t.AutoNumber.Write(firstPage, reseed);
        }
        else if (autoNumberFloor is uint floor)
        {
            int stored = unchecked((int)(uint)t.AutoNumber.Read(firstPage));
            int candidate = unchecked((int)floor);
            int increment = unchecked((int)(uint)t.AutoNumberIncrement.Read(firstPage));
            if (increment < 0 ? candidate < stored : candidate > stored)
            {
                t.AutoNumber.Write(firstPage, floor);
            }
        }
        if (complexAutoNumberFloor is uint complexFloor)
        {
            uint storedComplex = (uint)t.ComplexAutoNumber.Read(firstPage);
            if (complexFloor > storedComplex)
            {
                t.ComplexAutoNumber.Write(firstPage, complexFloor);
            }
        }
        for (int i = 0; i < decrementEntryCounts.Count; i++)
        {
            int idx = decrementEntryCounts[i];
            int w0Off = t.RealIndexRecordsOffset + (idx * t.RealIndexRecordBytes) + ix.EntryCount.Offset;
            int w1Off = t.RealIndexRecordsOffset + (idx * t.RealIndexRecordBytes) + ix.UniqueEntryCount.Offset;
            uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(firstPage.Slice(w0Off, 4));
            if (w0 > 0)
            {
                w0--;
                BinaryPrimitives.WriteUInt32LittleEndian(firstPage.Slice(w0Off, 4), w0);
                uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(firstPage.Slice(w1Off, 4));
                if (w1 > w0)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(firstPage.Slice(w1Off, 4), w0);
                }
            }
        }
        for (int i = 0; i < incrementUniqueEntryCounts.Count; i++)
        {
            int idx = incrementUniqueEntryCounts[i];
            int w1Off = t.RealIndexRecordsOffset + (idx * t.RealIndexRecordBytes) + ix.UniqueEntryCount.Offset;
            uint curW1 = BinaryPrimitives.ReadUInt32LittleEndian(firstPage.Slice(w1Off, 4));
            uint nextW1 = curW1 >= LargeFileMode.MaxRowsPerTable ? (uint)LargeFileMode.MaxRowsPerTable : curW1 + 1U;
            BinaryPrimitives.WriteUInt32LittleEndian(firstPage.Slice(w1Off, 4), nextW1);
        }
        return true;
    }

    /// <summary>
    /// Zero-copy read-only validation mirroring <see cref="TryApply"/> and <see cref="TableDefUpdater.TryUpdateCounts"/>
    /// so <see cref="SameWidthWriter.CompileInsert"/> avoids copying the 4 KB TableDef page on every row.
    /// </summary>
    internal static bool CanApply(
        ReadOnlySpan<byte> firstPage,
        int rowCountDelta,
        uint? autoNumberFloor,
        bool reseedAutoNumber,
        IReadOnlyList<int> incrementUniqueEntryCounts,
        IReadOnlyList<int> decrementEntryCounts,
        FormatDescriptor d,
        out string? failure)
    {
        failure = null;
        if (firstPage.Length != d.PageSize || firstPage[d.DataPage.Kind.Offset] != 0x02)
        {
            failure = "page is not a TableDef page";
            return false;
        }
        TableDefRules t = d.TableDef;
        IndexDescriptorRules ix = d.IndexDescriptor;
        if (reseedAutoNumber && autoNumberFloor is not null)
        {
            int increment = unchecked((int)(uint)t.AutoNumberIncrement.Read(firstPage));
            if (increment == 0 || (increment != 1 && rowCountDelta <= 0))
            {
                failure = $"AutoNumber reseed under non-1 increment ({increment}) is not recorded";
                return false;
            }
        }
        long nextRows = (long)t.RowCount.Read(firstPage) + rowCountDelta;
        if (nextRows < 0 || nextRows > LargeFileMode.MaxRowsPerTable)
        {
            failure = $"TableDef RowCount delta {rowCountDelta} moves count out of range ({nextRows}; max {LargeFileMode.MaxRowsPerTable}, A-04 D-LARGE-6)";
            return false;
        }
        uint realIndexCount = (uint)t.RealIndexCount.Read(firstPage);
        for (int i = 0; i < incrementUniqueEntryCounts.Count; i++)
        {
            int idx = incrementUniqueEntryCounts[i];
            if (idx < 0 || (uint)idx >= realIndexCount)
            {
                failure = $"physical index {idx} is outside TableDef RealIndexCount ({realIndexCount})";
                return false;
            }
            long w0Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.EntryCount.Offset;
            long w1Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.UniqueEntryCount.Offset;
            if (w0Off < 0 || w1Off < 0 || w0Off + ix.EntryCount.Width > d.PageSize || w1Off + ix.UniqueEntryCount.Width > d.PageSize)
            {
                failure = $"physical index {idx} counter at logical offset {w1Off} does not lie on the TableDef's first page";
                return false;
            }
        }
        for (int i = 0; i < decrementEntryCounts.Count; i++)
        {
            int idx = decrementEntryCounts[i];
            if (idx < 0 || (uint)idx >= realIndexCount)
            {
                failure = $"physical index {idx} is outside TableDef RealIndexCount ({realIndexCount})";
                return false;
            }
            long w0Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.EntryCount.Offset;
            long w1Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.UniqueEntryCount.Offset;
            if (w0Off < 0 || w1Off < 0 || w0Off + ix.EntryCount.Width > d.PageSize || w1Off + ix.UniqueEntryCount.Width > d.PageSize)
            {
                failure = $"physical index {idx} counter at logical offset {w0Off} does not lie on the TableDef's first page";
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// Writes a TableDef page's reached counter words (RowCount, AutoNumber, and each physical index's UniqueEntryCount)
/// without altering any other TableDef byte (R-TXN-1 TXN-STMT, R-CRASH-1 CRASH-ORDER;
/// <c>evidence/r-q18-statements/ins-dup-fail</c>, <c>ins-dup-fail-txn</c>, <c>ins-dup-fail-count</c>).
/// </summary>
public sealed class TableDefCounterSnapshotDelta(uint rowCount, uint autoNumber, uint[] uniqueEntryCounts, FormatDescriptor d, uint complexAutoNumber = 0) : IPageDelta
{
    public uint RowCount => rowCount;

    public uint AutoNumber => autoNumber;

    public uint ComplexAutoNumber => complexAutoNumber;

    public IReadOnlyList<uint> UniqueEntryCounts => uniqueEntryCounts;

    public DeltaFootprint Footprint => DeltaFootprint.None;

    public void Apply(Span<byte> decodedPage)
    {
        if (decodedPage.Length != d.PageSize || decodedPage[d.DataPage.Kind.Offset] != 0x02)
        {
            throw new FormatViolationException("TableDef counter snapshot: page is not a TableDef page");
        }
        d.TableDef.RowCount.Write(decodedPage, rowCount);
        d.TableDef.AutoNumber.Write(decodedPage, autoNumber);
        d.TableDef.ComplexAutoNumber.Write(decodedPage, complexAutoNumber);
        for (int idx = 0; idx < uniqueEntryCounts.Length; idx++)
        {
            int w1Off = TableDefUpdater.UniqueEntryCountOffset(idx, d);
            if (w1Off + d.IndexDescriptor.UniqueEntryCount.Width <= d.PageSize)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(decodedPage.Slice(w1Off, 4), uniqueEntryCounts[idx]);
            }
        }
    }

    public static TableDefCounterSnapshotDelta? Capture(ReadOnlySpan<byte> tableDefPage, FormatDescriptor d)
    {
        if (tableDefPage.Length != d.PageSize || tableDefPage[d.DataPage.Kind.Offset] != 0x02)
        {
            return null;
        }
        uint rows = (uint)d.TableDef.RowCount.Read(tableDefPage);
        uint auto = (uint)d.TableDef.AutoNumber.Read(tableDefPage);
        uint complexAuto = (uint)d.TableDef.ComplexAutoNumber.Read(tableDefPage);
        int realIndexes = (int)d.TableDef.RealIndexCount.Read(tableDefPage);
        var uniqueCounts = new uint[realIndexes];
        for (int idx = 0; idx < realIndexes; idx++)
        {
            if (!TableDefUpdater.TryReadUniqueEntryCount(tableDefPage, idx, d, out uniqueCounts[idx]))
            {
                return null;
            }
        }
        return new TableDefCounterSnapshotDelta(rows, auto, uniqueCounts, d, complexAuto);
    }
}

/// <summary>
/// Marks a page modified in a publication without changing its bytes (e.g., ACCDB page 1 written unchanged in the
/// write group of a Rollback or refused INSERT ... SELECT; <c>evidence/r-q18-statements/ins-clean-fail-txn-rollback</c>,
/// <c>ins-dup-fail</c>, <c>ins-dup-fail-txn</c>).
/// </summary>
public sealed class NoOpPageDelta : IPageDelta
{
    public static NoOpPageDelta Instance { get; } = new();

    public DeltaFootprint Footprint => DeltaFootprint.None;

    public void Apply(Span<byte> decodedPage)
    {
    }
}

/// <summary>
/// Increment the Jet 4 MDB / ACCDB page-0 commit counter by 1: offset 3584 (<c>0x0E00</c>) for exclusive sessions
/// (<paramref name="exclusive"/> = <c>true</c>), offset 3588 (<c>0x0E04</c>) for read-only-first shared sessions
/// (<paramref name="secondarySlot"/> = <c>true</c>), or offset 3586 (<c>0x0E02</c>) for shared sessions (R-FMT-2; R-CRASH-1
/// CRASH-ORDER; evidence/r-q8-header-counter, evidence/r-q10-commit-counter-edits, evidence/r-q40-mdb-counter,
/// evidence/r-q41-create-session-counter, evidence/r-q52-ddl-make-domain/mh-rofirst-dynaset-edit-*).
/// </summary>
public sealed class CommitCounterDelta(FormatDescriptor d, bool exclusive = false, bool secondarySlot = false) : IPageDelta
{
    public DeltaFootprint Footprint => DeltaFootprint.None;

    public void Apply(Span<byte> decodedPage)
    {
        if (!DatabaseHeader.TryIncrementCommitCounter(decodedPage, d, exclusive, secondarySlot, out string? failure))
        {
            throw new FormatViolationException($"Page 0 commit counter: {failure}");
        }
    }
}

/// <summary>
/// The physical compiler of row changes (W-05/same-width-mutation, W-05/growth-structural-closure; II-07 §16,
/// II-16 §17):
/// <list type="bullet">
/// <item><b>Edit</b>: fixed-width byte patches, mask-bit changes, in-leaf index entry replacements, and bulk-built index
/// statistics-word decrements when <c>word0 &gt; 0</c>; a changed variable-width field re-encodes the row, which grows
/// or shrinks in place when its page has room and otherwise overflows (<see cref="OverflowedRow"/>).</item>
/// <item><b>AddNew</b>: encodes a new row onto the page <see cref="PlaceRow"/> chooses (a FreeMap page with room, else a
/// new data page), inserts each physical index entry into the leaf the fences lead to (<see cref="LeafForInsert"/>),
/// rewriting a full prefix-0 leaf under its common prefix and splitting as <see cref="GrownTree"/> records ACE's shape,
/// and updates TableDef RowCount, AutoNumber and each physical index's UniqueEntryCount (DistinctCount, clamped to
/// <c>word0</c> while <c>word0 &gt; 0</c>).</item>
/// <item><b>Delete</b>: marks and compacts an ordinary slot in place (the page's last row too: the page stays owned),
/// removes each physical index entry without emptying a non-root leaf (fences stay), decrements TableDef RowCount, and
/// decrements <c>word0</c> (clamping <c>word1 &lt;= word0</c>) for bulk-built indexes; a dynaset's Delete leaves the
/// TableDef to its Close. <c>DELETE</c> without WHERE releases the table's data page (<see cref="CompileRelease"/>).</item>
/// </list>
/// Every unestablished case (a split of an odd count or under a second level, an uncovered entry inside a leaf with a
/// stored prefix, an emptied non-root leaf, calculated column, overflow-body delete or rewrite, dropped columns,
/// partial-Null IgnoreNulls key) is refused with a named reason.
/// </summary>
public sealed class SameWidthWriter(TableFootprints footprints, bool allowCatalogUnsupportedSentinel = false)
{
    private readonly PageCache _cache = footprints.File;
    private readonly FormatDescriptor _d = footprints.Format;
    private readonly TableDefinition _table = footprints.Table;
    private readonly ulong _pageCount = footprints.PageCount;
    private readonly Func<uint> _ticks = footprints.LongValueTicks;

    public PageCache File => _cache;

    internal ulong BasePageCount => _pageCount;

    /// <summary>Whether the file header at page 0 is ACCDB (format version 2); false for Jet 4 MDB (format version 1).</summary>
    public bool IsAccdb(PrivateOverlay? seen = null)
    {
        using PinLeaseResult page0 = Seen(seen).PinLease(0);
        return !page0.Succeeded || DatabaseHeader.IsAccdb(page0.Bytes, _d);
    }

    /// <summary>
    /// Whether page 0 is readable and positively identifies ACCDB (format version 2); false for Jet 4 MDB or when page 0
    /// cannot be pinned.
    /// </summary>
    public bool IsVerifiedAccdb(PrivateOverlay? seen = null)
    {
        using PinLeaseResult page0 = Seen(seen).PinLease(0);
        return page0.Succeeded && DatabaseHeader.IsAccdb(page0.Bytes, _d);
    }

    /// <summary>Whether the file header at page 0 positively selects the Jet 4 MDB profile (not an ACCDB or rejected page 0).</summary>
    public bool IsJet4Mdb(PrivateOverlay? seen = null)
    {
        using PinLeaseResult page0 = Seen(seen).PinLease(0);
        return page0.Succeeded
            && ProfileSelector.Select(page0.Bytes, out FileProfile? profile, _d) == ProfileRefusal.None
            && profile!.Format == FileFormat.Jet4;
    }

    /// <summary>The live TableDef RowCount on this table's first page as seen through <paramref name="seen"/>.</summary>
    public uint LiveRowCount(PrivateOverlay? seen = null)
    {
        using PinLeaseResult tdef = Seen(seen).PinLease(_table.FirstPage);
        if (tdef.Succeeded && tdef.Bytes.Length == _d.PageSize && tdef.Bytes[_d.DataPage.Kind.Offset] == 0x02)
        {
            return (uint)_d.TableDef.RowCount.Read(tdef.Bytes);
        }
        return _table.RowCount;
    }

    /// <summary>The maximum signed 32-bit integer stored in <paramref name="column"/> across committed and overlay rows (0 when empty).</summary>
    public int MaxInt32ColumnValue(ColumnDescriptor column, PrivateOverlay? seen = null)
    {
        using TableCursor? cursor = TableCursor.Open(Seen(seen), _d, _table, ExtentOf(seen), 0, out _);
        if (cursor is null)
        {
            return 0;
        }
        int max = 0;
        if (!cursor.Eof)
        {
            do
            {
                FieldResult read = cursor.Read(column);
                if (read.Failure is null && read.Value.Kind == NativeKind.Long && read.Value.Integer > max)
                {
                    max = (int)read.Value.Integer;
                }
            } while (cursor.MoveNext() == MoveOutcome.Moved);
        }
        return max;
    }

    /// <summary>
    /// Whether the table currently has zero rows (<see cref="LiveRowCount"/> == 0) and zero owned data pages in its
    /// usage map as seen through <paramref name="seen"/>. Returns <see langword="false"/> if the usage map cannot be read.
    /// </summary>
    public bool IsEmptyWithoutDataPages(PrivateOverlay? seen = null)
    {
        // A table with no owned data pages has zero committed rows even if a prior rolled-back CHECK statement left
        // TableDef.RowCount > 0 (evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb, 4081d67d77.a1 calls 126 -> 147).
        RowLocator effectiveOwned = UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.OwnedMap, _cache, _d, seen, edits: null);
        IReadOnlyList<uint>? owned = UsageMaps.Pages(Seen(seen), _d, effectiveOwned, ExtentOf(seen), out TraversalFailure? ownedFailure);
        return ownedFailure is null && owned is { Count: 0 };
    }

    /// <summary>
    /// Materialize Null values in ordinary Yes/No columns as <see langword="false"/> (mask bit 0) before row and index
    /// compilation (R-FMT-2 Ordinary Boolean; evidence/r-fmt-2-pres-1/bool-ladder, evidence/r-expr-locale/invoke-1031,
    /// evidence/r-ado-1b/edit-update-args). Non-Null mismatched kinds stay unnormalized so the compiler refuses them.
    /// </summary>
    private IReadOnlyList<NativeValue> NormalizeMaskBooleans(IReadOnlyList<NativeValue> values)
    {
        IReadOnlyList<ColumnDescriptor> columns = _table.Columns;
        int count = Math.Min(columns.Count, values.Count);
        NativeValue[]? copy = null;
        for (int i = 0; i < count; i++)
        {
            if (columns[i].IsMaskBoolean && values[i].Kind == NativeKind.Null)
            {
                copy ??= [.. values];
                copy[i] = new NativeValue(NativeKind.Boolean) { Boolean = false };
            }
        }
        return copy ?? values;
    }

    /// <summary>
    /// Compile the modification of <paramref name="root"/> to <paramref name="values"/> (every column, in order). The row,
    /// its index entries and its leaves are read as <paramref name="seen"/>, the Workspace's overlay, shows them: an
    /// earlier change of the level or statement can have moved the row in its page or replaced another entry of a leaf
    /// (an Edit of a row this Workspace changed is refused before, PrivateRow).
    /// </summary>
    public CompiledChange Compile(
        MutationSemantics semantics,
        RowId root,
        IReadOnlyList<NativeValue> values,
        PrivateOverlay? seen = null,
        bool inStatement = false,
        bool inExplicitTransaction = false,
        bool hasPriorGlobalMapActivity = false,
        bool hasUnpublishedGlobalMapActivity = false,
        IReadOnlyList<uint>? sessionReservedPages = null,
        bool reusableExtentSession = false,
        bool allowNonContiguousReserved = false,
        bool allowInteriorReserved = false,
        bool allowPastExtentGap = false,
        uint? complexAutoNumberFloor = null)
    {
        PageAllocator CreateAllocator() => new(
            _cache,
            _d,
            ExtentOf(seen),
            sessionReservedPages,
            allowNonContiguousReserved: allowNonContiguousReserved,
            reusableExtentSession: reusableExtentSession,
            allowInteriorReserved: allowInteriorReserved,
            allowPastExtentGap: allowPastExtentGap);
        values = NormalizeMaskBooleans(values);
        using RowView? resolved = RowResolver.Resolve(Seen(seen), _d, root, out TraversalFailure? failure);
        if (resolved is not { } row)
        {
            return NotWritten($"row {root} cannot be read: {failure?.Predicate ?? "deleted"}");
        }
        ReadOnlySpan<byte> body = row.Body;
        if (!RowEnvelope.TryOpen(body, _d, out RowEnvelope envelope, out string? envelopeFailure))
        {
            return NotWritten($"row {root}: {envelopeFailure}");
        }
        List<PageEdit> edits = [];
        var stored = new NativeValue[values.Count];
        IReadOnlyList<ColumnDescriptor> columns = _table.Columns;
        int slot = row.Slot.Start;
        bool rewrite = false;
        ulong changedLowMask = 0;
        bool changedHigh = false;
        Span<byte> fixedScratch = stackalloc byte[64];
        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDescriptor c = columns[i];
            NativeValue candidate = values[i];
            stored[i] = FieldDecoder.Read(row, _table, c, Seen(seen), _d);
            if (stored[i].Kind == NativeKind.Failed)
            {
                return NotWritten($"field {c.Name} of row {root} cannot be read: {stored[i].Failure}");
            }
            if (c.PhysicalNumber >= envelope.ColumnCount)
            {
                // evidence/r-q67-ready-gate/calc-recompute-and-text-date-accdb (69ae3fe147.a1.json pg_m0 -> pg_m1, call 467):
                // UPDATE M8 SET YB = True after DROP COLUMN C3 rewrites the pre-ADD-COLUMN row to MaxColumns.
                if (c.IsMaskBoolean && candidate.Kind != NativeKind.Boolean)
                {
                    return NotWritten($"a {candidate.Kind} value for the Yes/No field {c.Name}");
                }
                if (NativeValue.SameStored(stored[i], candidate))
                {
                    continue;
                }
                if (ScalarCodecs.IsCalculated(c, _d.Payload))
                {
                    return NotWritten($"field {c.Name} is a fixed calculated column: only variable-stored calculated columns are written");
                }
                if ((uint)i < 64u) changedLowMask |= 1UL << i; else changedHigh = true;
                rewrite = true;
                continue;
            }
            int maskByte = slot + envelope.MaskStart + (c.PhysicalNumber / 8);
            byte bit = (byte)(1 << (c.PhysicalNumber % 8));
            bool present = envelope.MaskBit(c.PhysicalNumber);
            if (c.IsMaskBoolean)
            {
                if (candidate.Kind != NativeKind.Boolean)
                {
                    return NotWritten($"a {candidate.Kind} value for the Yes/No field {c.Name}");
                }
                if (candidate.Boolean != present)
                {
                    if ((uint)i < 64u) changedLowMask |= 1UL << i; else changedHigh = true;
                    edits.Add(new PageEdit(row.Data.Page, new BitDelta(maskByte, candidate.Boolean ? bit : (byte)0, candidate.Boolean ? (byte)0 : bit), PageRole.Data));
                }
                continue;
            }
            if (!c.IsFixed || ScalarCodecs.IsCalculated(c, _d.Payload))
            {
                if (!NativeValue.SameStored(stored[i], candidate))
                {
                    if (c.IsFixed)
                    {
                        return NotWritten($"field {c.Name} is a fixed calculated column: only variable-stored calculated columns are written");
                    }
                    if ((uint)i < 64u) changedLowMask |= 1UL << i; else changedHigh = true;
                    rewrite = true;
                }
                continue;
            }
            if (candidate.Kind == NativeKind.Null)
            {
                if (present)
                {
                    if ((uint)i < 64u) changedLowMask |= 1UL << i; else changedHigh = true;
                    // R-FMT-2 r-q36 (evidence/r-q36-publication-bytes/nullfix-pure-inplace-*, nullfix-ext-*):
                    // setting a fixed field to Null clears only its null-mask bit and leaves the existing fixed bytes
                    // untouched in place (all fixed scalar types and DATETIME2, ACCDB and MDB, DAO/ADO/SQL).
                    edits.Add(new PageEdit(row.Data.Page, new BitDelta(maskByte, 0, bit), PageRole.Data));
                }
                continue;
            }
            int width = NativeTypes.FixedWidth(c.TypeCode) ?? c.Length;
            int begin = _d.Row.FixedBase + c.FixedOffset;
            if (begin + width > envelope.MaskStart)
            {
                return NotWritten($"fixed field {c.Name} [{begin}, {begin + width}) runs past the mask of row {root}");
            }
            byte[]? heapFixed = width > fixedScratch.Length ? new byte[width] : null;
            Span<byte> encodedFixed = heapFixed is not null ? heapFixed : fixedScratch[..width];
            if (!FieldEncoder.TryEncodeFixed(candidate, c, _d, encodedFixed, out string? encodeFailure))
            {
                return NotWritten($"field {c.Name}: {encodeFailure}");
            }
            if (!present || !body.Slice(begin, width).SequenceEqual(encodedFixed))
            {
                if ((uint)i < 64u) changedLowMask |= 1UL << i; else changedHigh = true;
                edits.Add(new PageEdit(row.Data.Page, new BytePatch(slot + begin, heapFixed ?? encodedFixed.ToArray()), PageRole.Data));
            }
            if (!present)
            {
                edits.Add(new PageEdit(row.Data.Page, new BitDelta(maskByte, bit, 0), PageRole.Data));
            }
        }
        List<uint>? releasedAtClose = null;
        bool hasReservedExtent = false;
        ChainExtentReserveCapture? chainExtentCapture = null;
        PageAllocator? allocator = null;
        if (rewrite)
        {
            allocator = CreateAllocator();
            if (RewrittenRow(row, envelope, values, stored, allocator, seen, inStatement, inExplicitTransaction, hasPriorGlobalMapActivity, hasUnpublishedGlobalMapActivity, ref releasedAtClose, out chainExtentCapture, out string? rewriteFailure) is not { } rewritten)
            {
                return NotWrittenOrSizeLimit(allocator, rewriteFailure!);
            }
            edits.Clear();
            edits.AddRange(rewritten);
        }
        List<LockResource> footprint = [TableFootprints.Row(root)];
        if (row.Data.Page != root.Page)
        {
            footprint.Add(TableFootprints.Row(row.Data));
        }
        HashSet<LockResource>? updateFootprintSet = null;
        foreach (PageEdit e in edits)
        {
            AddUnique(footprint, new LockResource(e.Page, e.Role switch
            {
                PageRole.Map => LockPurpose.Map,
                PageRole.Catalog => LockPurpose.TableDef,
                _ => LockPurpose.DataPage,
            }), ref updateFootprintSet);
        }
        List<int>? changedPhysical = null;
        IReadOnlyList<IndexCheck> distinctIndexes = semantics.DistinctPhysicalIndexes;
        ulong[] indexLowMasks = semantics.DistinctPhysicalIndexLowMasks;
        bool[] indexHighFlags = semantics.DistinctPhysicalIndexHasHighColumns;
        for (int idxPos = 0; idxPos < distinctIndexes.Count; idxPos++)
        {
            IndexCheck index = distinctIndexes[idxPos];
            PhysicalIndex physical = index.Physical;
            bool ignoreNulls = physical.IgnoreNulls(_d.IndexDescriptor);
            // W-01/perf Wave 13A: skip index key encoding when every column of this physical index is unchanged
            // (retaining unrecorded multi-column IgnoreNulls refusal checks so existing partial-Null rows still refuse).
            if ((changedLowMask & indexLowMasks[idxPos]) == 0
                && !(changedHigh && indexHighFlags[idxPos])
                && index.Columns.Count == physical.Columns.Count
                && (!ignoreNulls || index.Columns.Count <= 1 || IsRecordedPartialIgnoreNull(index)))
            {
                continue;
            }
            if (ignoreNulls)
            {
                NullsInKey(index, stored, out bool oldAllNull, out bool oldAnyNull);
                NullsInKey(index, values, out bool newAllNull, out bool newAnyNull);
                if ((oldAnyNull && !oldAllNull && !IsRecordedPartialIgnoreNull(index))
                    || (newAnyNull && !newAllNull && !IsRecordedPartialIgnoreNull(index)))
                {
                    return NotWritten($"{index.Logical.Name}: partial-Null key in multi-column IgnoreNulls index (ACE entry rule is recorded only for 2-column ascending Long/Text)");
                }
                if (oldAllNull && newAllNull)
                {
                    continue;
                }
                if (oldAllNull)
                {
                    if (!InsertIndexEntryForUpdate(index, root, values, seen, ref allocator, CreateAllocator, edits, footprint, out string? insFailure))
                    {
                        return NotWrittenOrSizeLimit(allocator, insFailure!);
                    }
                    // evidence/r-q79-ready-gate/ignorenulls-update-null-to-nonnull-word1 (ae1379f896.a1):
                    // UPDATE Null -> non-Null on an IgnoreNulls index (both new key 20 and dup key 10, on both
                    // empty-built TEmpty and bulk-built TBulk) inserts the index entry while leaving BOTH TableDef
                    // index statistics words (word0 EntryCount and word1 UniqueEntryCount) completely unchanged.
                    continue;
                }
                if (newAllNull)
                {
                    if (!DeleteIndexEntryForUpdate(index, root, stored, seen, ref releasedAtClose, edits, footprint, out string? delFailure))
                    {
                        return NotWritten(delFailure!);
                    }
                    (changedPhysical ??= []).Add(physical.Number);
                    continue;
                }
            }
            if (Entry(index, root, stored, values, seen, out byte[]? oldEntry, out byte[]? newEntry, out string? keyFailure) is not { } at)
            {
                if (keyFailure is not null)
                {
                    return NotWritten(keyFailure);
                }
                continue; // the key did not change
            }
            if (Replacement(physical, at, oldEntry!, newEntry!, seen) is not { } refused)
            {
                edits.Add(new PageEdit(at.Leaf, new IndexEntryReplacement(oldEntry!, newEntry!, _d), PageRole.Index));
                AddUnique(footprint, new LockResource(at.Leaf, LockPurpose.IndexLeaf));
                (changedPhysical ??= []).Add(physical.Number);
                continue;
            }
            int beforeEditCount = edits.Count;
            allocator ??= CreateAllocator();
            releasedAtClose ??= [];
            int beforeReleasedCount = releasedAtClose.Count;
            if (!UpdateIndexEntryCrossLeaf(physical, at, oldEntry!, newEntry!, allocator, seen, edits, releasedAtClose, out string? updateIdxFailure))
            {
                return NotWrittenOrSizeLimit(allocator, $"{index.Logical.Name}: {updateIdxFailure ?? refused}");
            }
            for (int ei = beforeEditCount; ei < edits.Count; ei++)
            {
                PageEdit pe = edits[ei];
                AddUnique(footprint, new LockResource(pe.Page, pe.Role switch
                {
                    PageRole.Map => LockPurpose.Map,
                    PageRole.Catalog => LockPurpose.TableDef,
                    _ => LockPurpose.IndexLeaf,
                }));
            }
            for (int ri = beforeReleasedCount; ri < releasedAtClose.Count; ri++)
            {
                AddUnique(footprint, new LockResource(releasedAtClose[ri], LockPurpose.IndexLeaf));
            }
            (changedPhysical ??= []).Add(physical.Number);
        }
        if ((changedPhysical is not null && changedPhysical.Count > 0) || complexAutoNumberFloor is not null)
        {
            using PinLeaseResult tdefPin = Seen(seen).PinLease(_table.FirstPage);
            if (!tdefPin.Succeeded)
            {
                return NotWritten($"TableDef page {_table.FirstPage} could not be pinned");
            }
            List<int> decrementBulk = [];
            if (changedPhysical is not null)
            {
                foreach (int physNum in changedPhysical)
                {
                    if (TableDefUpdater.TryReadEntryCount(tdefPin.Bytes, physNum, _d, out uint w0) && w0 > 0)
                    {
                        decrementBulk.Add(physNum);
                    }
                }
            }
            uint? effectiveComplexFloor = complexAutoNumberFloor is uint cf && cf > (uint)_d.TableDef.ComplexAutoNumber.Read(tdefPin.Bytes) ? cf : null;
            if (decrementBulk.Count > 0 || effectiveComplexFloor is not null)
            {
                if (!TableDefCountsDelta.CanApply(tdefPin.Bytes, 0, null, false, [], decrementBulk, _d, out string? tdefFailure))
                {
                    return NotWritten($"TableDef {_table.FirstPage}: {tdefFailure}");
                }
                edits.Add(new PageEdit(_table.FirstPage, new TableDefCountsDelta(0, null, [], [.. decrementBulk], _d, complexAutoNumberFloor: effectiveComplexFloor), PageRole.Catalog));
                AddUnique(footprint, new LockResource(_table.FirstPage, LockPurpose.TableDef));
            }
        }
        // Reserve the 32-page page-1 extent for chain-freeing SQL UPDATE AFTER all allocations (LVALs, row overflow,
        // and index splits) have completed so live allocated pages are excluded from the reserved block and never enter
        // ReleasedAtClose (BUG-CRB-108). Cross-byte allocations within the 32-page block are recorded in
        // evidence/r-enc-link/update-pwd-accdb (a5b498d7f4.a1: firstFreeBefore=183 byte 22 -> pages 183, 184 byte 23).
        List<uint> chainReserved = [];
        if (chainExtentCapture is { } cap)
        {
            int beforeReserveEdits = edits.Count;
            if (!allocator!.TryReserveExtent(cap.FirstFreeBefore, cap.GlobalMapBefore, edits, chainReserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
            {
                return NotWritten($"row {root}: {reserveFailure}");
            }
            for (int ei = beforeReserveEdits; ei < edits.Count; ei++)
            {
                AddUnique(footprint, new LockResource(edits[ei].Page, LockPurpose.Map));
            }
            hasReservedExtent = true;
            if (chainReserved.Count > 0)
            {
                releasedAtClose ??= [];
                releasedAtClose.AddRange(chainReserved);
            }
        }
        if (allocator is { ZeroGapPages.Count: > 0 })
        {
            foreach (uint gapPage in allocator.ZeroGapPages)
            {
                edits.Add(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data));
                AddUnique(footprint, new LockResource(gapPage, LockPurpose.DataPage));
            }
        }
        IReadOnlyList<uint> newlyReserved = allocator is { NewlyReservedExtentPages.Count: > 0 } ? [.. allocator.NewlyReservedExtentPages] : [];
        // When an allocating chain-freeing SQL UPDATE reserves a contiguous 32-page extent tail starting at ExtentPages
        // (evidence/r-enc-link/update-pwd-accdb a5b498d7f4.a1, evidence/r-enc-link/update-pwd-mdb 7675cf8363.a1,
        // evidence/r-q89-ready-gate/update-pwd-lval-chain-freeing-accdb-mdb 73f45197a5.a1), expose that tail in
        // ReservedExtentPages so subsequent statements in the same session reuse it; 0-allocation chain-freeing UPDATEs
        // (whose reservation skips firstFreeBefore) keep ReservedExtentPages empty.
        IReadOnlyList<uint> reusableReserved = newlyReserved.Count > 0
            ? newlyReserved
            : (chainExtentCapture is not null && allocator is { AllocatedCount: > 0 } && chainReserved.Count > 0
                ? [.. chainReserved]
                : []);
        List<uint> finalReleasedAtClose = [];
        HashSet<uint> allocatedPages = allocator is { AllocatedCount: > 0 } ? [.. allocator.AllocatedPages] : [];
        if (releasedAtClose is not null)
        {
            foreach (uint page in releasedAtClose)
            {
                if (!allocatedPages.Contains(page) && !finalReleasedAtClose.Contains(page))
                {
                    finalReleasedAtClose.Add(page);
                }
            }
        }
        foreach (uint page in newlyReserved)
        {
            if (!allocatedPages.Contains(page) && !finalReleasedAtClose.Contains(page))
            {
                finalReleasedAtClose.Add(page);
            }
        }
        return new CompiledChange(new PhysicalChange(_cache, edits, footprint)
        {
            AllocatedGlobalMapPages = allocator is { AllocatedCount: > 0 } ? [.. allocator.AllocatedPages] : [],
            BaseExtentPages = allocator is { AllocatedCount: > 0 } ? Math.Max(_pageCount, _cache.KnownExtentPages) : 0,
            ConsumedReservedPages = allocator is { ConsumedReservedPages.Count: > 0 } ? [.. allocator.ConsumedReservedPages] : [],
            ReleasedAtClose = finalReleasedAtClose,
            HasReservedExtent = hasReservedExtent || newlyReserved.Count > 0 || (allocator?.AllocatedNextExtent ?? false),
            AllocatedNextExtent = allocator?.AllocatedNextExtent ?? false,
            ReservedExtentPages = reusableReserved,
        }, null);
    }

    /// <summary>
    /// Compile the insertion of a new row (<paramref name="values"/>, in <see cref="TableDefinition.Columns"/> order)
    /// (W-05/growth-structural-closure; II-04 §§1.2, 2, 9.3, II-05 §§2, 9, II-16 §17; R-LOCK-4 WRITE-ALLOC): encodes the
    /// row, places it (<see cref="PlaceRow"/>: the first FreeMap page with room, else a new data page), inserts one entry
    /// per physical index into its leaf (an entry past the rightmost leaf's last extends it; a full leaf is recompressed or
    /// split, <see cref="GrownTree"/>), and updates TableDef RowCount, AutoNumber (setting 0x14..0x17 to the explicit
    /// value when <paramref name="reseedAutoNumber"/> is true under unit increment,
    /// <c>evidence/r-q27-autonumber-txn/exp-gap-5</c>, <c>exp-gap-10</c>) and each physical index's
    /// UniqueEntryCount (DistinctCount) when the user key was not already present (evidence/r-q51-codecs-props-compact/dec-desc-keys-accdb: not clamped to word0 on insert).
    /// The pages one insert allocates come from one <see cref="PageAllocator"/>.
    /// </summary>
    public CompiledChange CompileInsert(
        MutationSemantics semantics,
        IReadOnlyList<NativeValue> values,
        uint? autoNumberFloor,
        PrivateOverlay? seen = null,
        bool reseedAutoNumber = false,
        PageAllocator? externalAllocator = null,
        bool deferTableDefCountUpdate = false,
        IReadOnlyList<uint>? sessionReservedPages = null,
        bool reusableExtentSession = false,
        bool allowNonContiguousReserved = false,
        bool allowInteriorReserved = false,
        bool allowPastExtentGap = false,
        uint? complexAutoNumberFloor = null,
        ulong? precomputedExtent = null,
        IReadOnlyCollection<uint>? allowedInteriorFreePages = null)
    {
        if (_pageCount == 0)
        {
            return NotWritten("file page count is not supplied for insert usage-map traversal");
        }
        values = NormalizeMaskBooleans(values);
        IReadOnlyList<ColumnDescriptor> columns = _table.Columns;
        InlineEncodedFieldInputs32 inlineEncoded = default;
        Span<EncodedFieldInput> encoded = columns.Count <= 32 ? ((Span<EncodedFieldInput>)inlineEncoded)[..columns.Count] : new EncodedFieldInput[columns.Count];
        Span<byte> fixedScratch = stackalloc byte[16];
        List<(int Index, ColumnDescriptor Column, PreparedLongValue LongValue)>? longValues = null;
        List<int>? inlineCandidates = null;
        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDescriptor c = columns[i];
            NativeValue v = values[i];
            if (IsCalculatedMemo(c))
            {
                // Calculated Memo long values share LVAL / inline placement with wrapped payload
                // (including 23B zero wrapper for ""/Null per evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb 60435d744e.a1).
            }
            else if (ScalarCodecs.IsCalculated(c, _d.Payload))
            {
                if (c.IsFixed)
                {
                    return NotWritten($"calculated column {c.Name}: fixed calculated-column insert is not written");
                }
                if ((c.ExtendedFlags & 0x80) == 0 && v.Kind == NativeKind.Null)
                {
                    // evidence/r-q88-ready-gate/calc-append-after-drop-and-broken-insert-accdb (862886c39b.a1 p4 page 46):
                    // an invalidated calculated column (ExtendedFlags 0x40, bit 0x80 cleared) stores raw NULL (0 bytes,
                    // null-bitmap bit 0) on INSERT instead of the 23-byte calculated NULL wrapper.
                    encoded[i] = EncodedFieldInput.Null;
                    continue;
                }
                if (!FieldEncoder.TryEncodeCalculated(v, c, _d, out EncodedField calcEncoded, out string? calcFailure))
                {
                    return NotWritten($"field {c.Name}: {calcFailure}");
                }
                encoded[i] = EncodedFieldInput.From(calcEncoded);
                continue;
            }
            if ((c.UsesLongValueStorage && v.Kind != NativeKind.Null)
                || IsCalculatedMemo(c))
            {
                if (PrepareLongValuePayload(c, v, seen, out string? lvFailure) is not { } prepared)
                {
                    return NotWritten($"field {c.Name}: {lvFailure}");
                }
                longValues ??= [];
                int lvIndex = longValues.Count;
                longValues.Add((i, c, prepared));
                if (prepared.IsInlineCandidate)
                {
                    (inlineCandidates ??= []).Add(lvIndex);
                    encoded[i] = EncodedFieldInput.OfBytes(LongValuePlan.EncodeInline(prepared.Payload!));
                }
                else
                {
                    // 12-byte placeholder while measuring whether inline-sized LV columns fit the 4,060-byte row ceiling.
                    encoded[i] = EncodedFieldInput.OfBytes(new byte[LongValuePlan.DefinitionBytes]);
                }
                continue;
            }
            if (c.IsMaskBoolean)
            {
                if (v.Kind != NativeKind.Boolean)
                {
                    return NotWritten($"a {v.Kind} value for the Yes/No field {c.Name}");
                }
                encoded[i] = EncodedFieldInput.OfBoolean(v.Boolean);
                continue;
            }
            if (v.Kind == NativeKind.Null)
            {
                encoded[i] = EncodedFieldInput.Null;
                continue;
            }
            if (c.IsFixed)
            {
                int width = NativeTypes.FixedWidth(c.TypeCode) ?? c.Length;
                if (width <= fixedScratch.Length)
                {
                    Span<byte> dest = fixedScratch[..width];
                    dest.Clear();
                    if (!FieldEncoder.TryEncodeFixed(v, c, _d, dest, out string? encodeFailure))
                    {
                        return NotWritten($"field {c.Name}: {encodeFailure}");
                    }
                    encoded[i] = EncodedFieldInput.OfInlineBytes(dest);
                }
                else
                {
                    byte[] bytes = new byte[width];
                    if (!FieldEncoder.TryEncodeFixed(v, c, _d, bytes, out string? encodeFailure))
                    {
                        return NotWritten($"field {c.Name}: {encodeFailure}");
                    }
                    encoded[i] = EncodedFieldInput.OfBytes(bytes);
                }
            }
            else
            {
                if (!FieldEncoder.TryEncodeVariable(v, c, _d, out byte[]? bytes, out string? encodeFailure))
                {
                    return NotWritten($"field {c.Name}: {encodeFailure}");
                }
                encoded[i] = EncodedFieldInput.OfBytes(bytes!);
            }
        }
        // R-FMT-2 "LV form selection" (evidence/r-q22-lv-open/lv-inline-tight-3958, lv-inline-tight-3960,
        // lv-inline-two-memos-60): the 64-byte inline limit is per column, and a <= 64-byte value spills to a single
        // LVAL row when inlining it would make the data row exceed 4,060 bytes.
        int spilledInlineIndex = -1;
        if (inlineCandidates is { Count: > 0 } && MeasureEncodedRowBytes(encoded) is { } tentativeBytes && tentativeBytes > RowEncoder.MaxOrdinaryRowBytes)
        {
            if (inlineCandidates.Count > 1)
            {
                return NotWritten($"the {tentativeBytes}-byte row with {inlineCandidates.Count} <= {LongValuePlan.InlinePayloadMax}-byte long-value columns exceeds {RowEncoder.MaxOrdinaryRowBytes} bytes: spill order when two or more inline-sized long-value columns push the row past {RowEncoder.MaxOrdinaryRowBytes} bytes is not recorded (R-FMT-2 LV form selection Open)");
            }
            spilledInlineIndex = inlineCandidates[0];
        }
        // A long value's LVAL pages are taken before the row's page (evidence/r-q17-growth/lval-memo: LVAL page 45, then
        // data page 46; evidence/r-q22-lv-open/lv-inline-tight-3960: spilled LVAL page 45, then data page 46), from the
        // one allocator of the insert (or the caller's shared allocator for multi-row catalog writes). When the session
        // holds an active page-1 extent reservation (evidence/r-q42-field-rule-and/rule-*, multirow-*), PlaceRow /
        // NewLvalPage consume contiguous pages from sessionReservedPages without re-editing page 1. When another
        // unclosed shared session holds a page-1 extent reservation (evidence/r-dec-read/{accdb,mdb}-{dao-put,sql-literal},
        // r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb), allowPastExtentGap permits allocating at candidate > ExtentPages.
        ulong extent = precomputedExtent ?? ExtentOf(seen);
        PageAllocator? allocator = externalAllocator;
        var allocatorSpec = new LazyAllocatorSpec(
            _cache,
            _d,
            extent,
            sessionReservedPages,
            allowNonContiguousReserved,
            reusableExtentSession,
            allowInteriorReserved,
            allowPastExtentGap,
            allowedInteriorFreePages);
        IReadOnlyList<IndexCheck> distinctIndexes = semantics.DistinctPhysicalIndexes;
        List<PageEdit> edits = new(distinctIndexes.Count + 2);
        if (longValues is { Count: > 0 })
        {
            for (int lvIndex = 0; lvIndex < longValues.Count; lvIndex++)
            {
                (int colIndex, ColumnDescriptor c, PreparedLongValue prepared) = longValues[lvIndex];
                if (prepared.IsInlineCandidate && lvIndex != spilledInlineIndex)
                {
                    continue;
                }
                bool spilled = lvIndex == spilledInlineIndex;
                ReadOnlySpan<byte> externalPayload = ExternalLongValuePayload(c, in prepared, spilled);
                PageAllocator activeAllocator = allocatorSpec.GetOrCreate(ref allocator);
                if (PlaceExternalLongValue(c, externalPayload, activeAllocator, seen, edits, out string? lvFailure, spilled: spilled, allowInteriorNextExtent: activeAllocator.AllowInteriorReserved) is not { } reference)
                {
                    return NotWrittenOrSizeLimit(activeAllocator, $"field {c.Name}: {lvFailure}");
                }
                encoded[colIndex] = EncodedFieldInput.OfBytes(reference);
            }
        }
        if (!RowEncoder.TryEncode(_table, (ReadOnlySpan<EncodedFieldInput>)encoded, _d, out byte[]? rowBytes, out string? rowFailure, allowDroppedColumns: true))
        {
            // evidence/r-q-fmt-sort/wide-accdb (calls 139, 155, 171): inserting an ordinary row (no AutoNumber, no
            // long-value columns, no calculated columns) exceeding MaxOrdinaryRowBytes (4,060) fails 3047 ("Record is too large.").
            if (!_table.Columns.Any(c => c.IsAutoNumber || c.UsesLongValueStorage || ScalarCodecs.IsCalculated(c, _d.Payload))
                && MeasureEncodedRowBytes(encoded) is > RowEncoder.MaxOrdinaryRowBytes)
            {
                return new CompiledChange(null, $"row encoding: {rowFailure}", new MutationError(MutationError.RecordTooLarge, MutationErrorSource.Database));
            }
            return NotWritten($"row encoding: {rowFailure}");
        }
        if (PlaceRowFromFreeMap(rowBytes!, extent, overflowTarget: false, ref allocator, in allocatorSpec, seen, edits, out string? placeFailure) is not { } placed)
        {
            return allocator is not null ? NotWrittenOrSizeLimit(allocator, placeFailure!) : NotWritten(placeFailure!);
        }
        RowId root = RowId.From(placed);
        List<LockResource> footprint = new(distinctIndexes.Count + 3) { TableFootprints.Row(root) };
        List<int>? incrementUnique = null;
        for (int idx = 0; idx < distinctIndexes.Count; idx++)
        {
            IndexCheck index = distinctIndexes[idx];
            PhysicalIndex physical = index.Physical;
            NullsInKey(index, values, out bool allNull, out bool anyNull);
            if (physical.IgnoreNulls(_d.IndexDescriptor))
            {
                if (allNull)
                {
                    continue;
                }
                if (anyNull && !IsRecordedPartialIgnoreNull(index))
                {
                    return NotWritten($"{index.Logical.Name}: partial-Null key in multi-column IgnoreNulls index (ACE entry rule is recorded only for 2-column ascending Long/Text)");
                }
            }
            byte[]? newEntry = Entry(index, values, root, out string? keyFailure);
            if (newEntry is null)
            {
                return NotWritten($"{index.Logical.Name}: {keyFailure}");
            }
            ReadOnlySpan<byte> newKey = newEntry.AsSpan(0, newEntry.Length - _d.IndexPage.LeafTrailerBytes);
            if (LeafForInsert(physical, newEntry, seen, out string? descentFailure) is not { } targetLeaf)
            {
                return NotWritten($"{index.Logical.Name}: {descentFailure}");
            }
            using PinLeaseResult leafPin = Seen(seen).PinLease(targetLeaf);
            if (!leafPin.Succeeded)
            {
                return NotWritten($"{index.Logical.Name}: leaf {targetLeaf} could not be pinned");
            }
            if (!IndexEntryInsert.TryAnalyzeLeafInsert(
                leafPin.Bytes,
                newEntry,
                newKey,
                _table.FirstPage,
                _d,
                out bool canApply,
                out bool keyPresentKnown,
                out bool keyPresent,
                out string? insertFailure))
            {
                return NotWritten($"{index.Logical.Name}: page {targetLeaf}: {insertFailure}");
            }
            if (!keyPresentKnown)
            {
                byte[] newKeyBytes = newKey.ToArray();
                var navigator = new IndexNavigator(Seen(seen), _d, physical, _table.FirstPage);
                IndexPosition? lb = navigator.LowerBound(KeyBound.Low(newKeyBytes));
                if (navigator.LastFailure is { } navFailure)
                {
                    return NotWritten($"{index.Logical.Name}: {navFailure.Predicate}");
                }
                keyPresent = lb is { } hit && navigator.KeyMatches(hit, KeyBound.Low(newKeyBytes));
            }
            if (!keyPresent)
            {
                (incrementUnique ??= new(distinctIndexes.Count)).Add(physical.Number);
            }
            if (canApply)
            {
                edits.Add(new PageEdit(targetLeaf, new IndexEntryInsert(newEntry, _d), PageRole.Index));
                AddUnique(footprint, new LockResource(targetLeaf, LockPurpose.IndexLeaf));
                continue;
            }
            if (IndexPages.Decode(leafPin.Bytes, _d, out string? leafFailure) is not { } leaf || !leaf.IsLeaf)
            {
                return NotWritten($"{index.Logical.Name}: page {targetLeaf}: {leafFailure ?? "not an index leaf"}");
            }
            byte[][] entries = IndexPages.Entries(leaf);
            int before = edits.Count;
            PageAllocator growAllocator = allocatorSpec.GetOrCreate(ref allocator);
            if (!GrownTree(physical, targetLeaf, leaf, entries, newEntry, growAllocator, seen, edits, out string? growFailure, allowUncoveredRecompress: true))
            {
                return NotWrittenOrSizeLimit(growAllocator, $"{index.Logical.Name}: leaf {targetLeaf}: {insertFailure}; {growFailure} (W-05/growth-structural-closure)");
            }
            for (int e = before; e < edits.Count; e++)
            {
                AddUnique(footprint, new LockResource(edits[e].Page, edits[e].Role switch
                {
                    PageRole.Map => LockPurpose.Map,
                    PageRole.Catalog => LockPurpose.TableDef,
                    _ => LockPurpose.IndexLeaf,
                }));
            }
        }
        if (externalAllocator is null && allocator is { ZeroGapPages.Count: > 0 })
        {
            foreach (uint gapPage in allocator.ZeroGapPages)
            {
                edits.Add(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data));
            }
        }
        HashSet<LockResource>? footprintSet = null;
        foreach (PageEdit e in edits)
        {
            if (e.Role is PageRole.Data or PageRole.Map or PageRole.Catalog)
            {
                AddUnique(footprint, new LockResource(e.Page, e.Role switch
                {
                    PageRole.Map => LockPurpose.Map,
                    PageRole.Catalog => LockPurpose.TableDef,
                    _ => LockPurpose.DataPage,
                }), ref footprintSet);
            }
        }

        int[] incrementUniqueArr = incrementUnique is { Count: > 0 } ? [.. incrementUnique] : [];
        if (!deferTableDefCountUpdate)
        {
            using PinLeaseResult tdefPin = Seen(seen).PinLease(_table.FirstPage);
            if (!tdefPin.Succeeded)
            {
                return NotWritten($"TableDef page {_table.FirstPage} could not be pinned");
            }
            if (!TableDefCountsDelta.CanApply(tdefPin.Bytes, +1, autoNumberFloor, reseedAutoNumber, incrementUniqueArr, [], _d, out string? tdefFailure))
            {
                return NotWritten($"TableDef {_table.FirstPage}: {tdefFailure}");
            }
            edits.Add(new PageEdit(_table.FirstPage, new TableDefCountsDelta(+1, autoNumberFloor, incrementUniqueArr, [], _d, reseedAutoNumber, complexAutoNumberFloor), PageRole.Catalog));
            AddUnique(footprint, new LockResource(_table.FirstPage, LockPurpose.TableDef));
        }
        IReadOnlyList<uint> newlyReserved = externalAllocator is null && allocator is { NewlyReservedExtentPages.Count: > 0 } ? [.. allocator.NewlyReservedExtentPages] : [];
        return new CompiledChange(new PhysicalChange(_cache, edits, footprint, root)
        {
            AllocatedGlobalMapPages = externalAllocator is null && allocator is { AllocatedCount: > 0 } ? [.. allocator.AllocatedPages] : [],
            BaseExtentPages = externalAllocator is null && allocator is { AllocatedCount: > 0 } ? Math.Max(_pageCount, _cache.KnownExtentPages) : 0,
            ConsumedReservedPages = externalAllocator is null && allocator is { ConsumedReservedPages.Count: > 0 } ? [.. allocator.ConsumedReservedPages] : [],
            HasReservedExtent = newlyReserved.Count > 0 || (externalAllocator is null && allocator is { AllocatedNextExtent: true }),
            AllocatedNextExtent = externalAllocator is null && allocator is { AllocatedNextExtent: true },
            ReservedExtentPages = newlyReserved,
            ReleasedAtClose = newlyReserved,
            DeferredEntryIncrements = deferTableDefCountUpdate ? incrementUniqueArr : null,
        }, null);
    }

    /// <summary>
    /// Compile the deletion of <paramref name="root"/> (W-05/growth-structural-closure; II-03 §§1.3, 3.3, II-04 §1.2,
    /// II-05 §2, II-16 §17): marks and compacts the ordinary slot in place (<c>0xC000 | (o + len)</c>, shifting every
    /// later slot — live or already deleted — up by <c>len</c>; R-FMT-2 "deleted row slot word",
    /// evidence/r-q20-delete-pages/slot-delete-*, dynaset-empty-all-desc; evidence/r-q19-growth-open/lv-op-delete-row-chain,
    /// -single; evidence/r-q22-lv-open/lv-free-timing-delete-chain), removes each physical index entry without emptying
    /// or changing the boundaries of a non-root leaf, and decrements TableDef RowCount (AutoNumber and UniqueEntryCount
    /// stay unchanged).
    /// <list type="bullet">
    /// <item>When live rows remain on <paramref name="root"/>'s page, the page rejoins the FreeMap if it was not there
    /// (evidence/r-q16-overflow/room-middle-grow-row2-plus-30, noroom-middle-room-last-grow-row2-plus-30; evidence/r-q20-delete-pages/slot-delete-*).</item>
    /// <item>When deleting <paramref name="root"/> empties data page <c>P</c> and the table's FreeMap already holds a
    /// page <c>Q &lt; P</c> at that moment (from an earlier session or earlier in the same statement), <c>P</c> is
    /// compacted and released: type byte <c>0x01</c> &gt; <c>0x09</c>, cleared from the table's owned map and FreeMap,
    /// and marked free in page 1 at Database.Close (<see cref="PhysicalChange.ReleasedAtClose"/>; R-FMT-2 "Overflow /
    /// deletion and Map ownership": evidence/r-q20-delete-pages/where-empty-all, where-empty-last-after-partial-first,
    /// where-empty-last-after-empty-first, dynaset-empty-all-asc; evidence/r-q19-growth-open/split-empty-right-leaf,
    /// split-empty-left-leaf).</item>
    /// <item>When deleting <paramref name="root"/> empties <c>P</c> and the FreeMap holds no page <c>Q &lt; P</c>,
    /// <c>P</c> stays owned with type byte <c>0x01</c>, empty and compacted, and joins the FreeMap if not already in it
    /// (evidence/r-q20-delete-pages/where-empty-first, where-empty-middle, where-empty-last, where-empty-last-read-open,
    /// dynaset-empty-all-desc; evidence/r-q19-growth-open/split-empty-left-leaf page 45;
    /// evidence/r-q17-growth/retire-delete-au1-where-all, retire-delete-au1-nine-then-last, retire-rs-delete-au1).</item>
    /// <item>Refused by name (Open in R-FMT-2): emptying a data page when the table's FreeMap is initially empty, a
    /// table-type recordset Delete emptying a data page of a multi-page table, emptying a data page in an MDB file
    /// outside recorded exclusive depth-0 SQL DELETE with a lower FreeMap page (<paramref name="allowMdbEmptiedDataPageRelease"/>),
    /// overflow-row deletion, and emptying a non-root index leaf.</item>
    /// </list>
    /// With <paramref name="deferTableDefCounts"/> (a dynaset's Delete) the TableDef is not written: its row count and
    /// the indexes' bulk-built counters change at the recordset's Close (<see cref="PhysicalChange.DeferredEntryDecrements"/>).
    /// </summary>
    private static bool IsRecordedPartialIgnoreNull(IndexCheck index) =>
        index.Columns.Count == 2
        && index.Physical.Columns.All(static c => c.Ascending)
        && index.Columns.All(static c => c.TypeCode is NativeTypes.Long or NativeTypes.Text);

    private static bool HasComplexOrAppendOnlyBacking(MutationSemantics semantics, TableDefinition table) =>
        semantics.HasAppendOnlyColumns
        || table.Columns.Any(static c => c.TypeCode == NativeTypes.Complex)
        || semantics.Table.Columns.Any(static c => c.TypeCode == NativeTypes.Complex);

    public CompiledChange CompileDelete(
        MutationSemantics semantics,
        RowId root,
        PrivateOverlay? seen = null,
        bool deferTableDefCounts = false,
        bool tableCursorDelete = false,
        bool catalogDelete = false,
        bool allowChainedCatalogOleReleaseAtClose = false,
        bool allowComplexParentDelete = false,
        bool allowEmptySingleLvalReleaseAtClose = false,
        bool allowAppendOnlyParentDelete = false,
        bool allowEmptyMemoSingleLvalReleaseAtClose = false,
        bool allowMdbEmptiedDataPageRelease = false,
        bool allowMdbSinglePageEmpty = false)
    {
        bool allowComplexParent = allowComplexParentDelete && (!semantics.HasAppendOnlyColumns || allowAppendOnlyParentDelete);
        if (!catalogDelete && !allowComplexParent && HasComplexOrAppendOnlyBacking(semantics, _table))
        {
            return NotWritten($"NotModelled.Edit.ComplexRowDelete: deleting a row from table '{semantics.TableName}' with complex, Attachment, or AppendOnly VersionHistory backing table(s) is not recorded; refusing before mutation to prevent orphaned backing rows/LVAL chains (BUG-CRB-038)");
        }
        if (_pageCount == 0)
        {
            return NotWritten("file page count is not supplied for delete usage-map check");
        }
        // Full-validation bitmap membership check without page-list allocation for non-emptying deletes (Wave 7: SQL-13/ISAM-09),
        // resolving D-LARGE-5 relocated usage map locators (W-13); full page-list enumeration is deferred until emptiesPage == true.
        PageSource seenSource = Seen(seen);
        ulong extent = ExtentOf(seen);
        RowLocator effectiveOwned = UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.OwnedMap, _cache, _d, seen, edits: null);
        RowLocator effectiveFree = UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.FreeMap, _cache, _d, seen, edits: null);
        if (!UsageMaps.TryContainsValidatedPage(seenSource, _d, effectiveOwned, extent, root.Page, out bool inOwnedMap, out TraversalFailure? ownedCheckFailure))
        {
            return NotWritten($"owned map cannot be read: {ownedCheckFailure?.Predicate}");
        }
        if (!inOwnedMap)
        {
            return NotWritten($"data page {root.Page} is not in the table's owned map");
        }
        if (!UsageMaps.TryContainsValidatedPage(seenSource, _d, effectiveFree, extent, root.Page, out bool inFreeMap, out TraversalFailure? freeCheckFailure))
        {
            return NotWritten($"FreeMap cannot be read: {freeCheckFailure?.Predicate}");
        }
        using PinLeaseResult dataPin = seenSource.PinLease(root.Page);
        if (!dataPin.Succeeded)
        {
            return NotWritten($"data page {root.Page} could not be pinned");
        }
        if (DataPages.CheckedSlot(dataPin.Bytes, root.Row, _d, out string? slotFailure) is not { } slotView)
        {
            return NotWritten($"row {root}: {slotFailure}");
        }
        if (slotView.Deleted)
        {
            return NotWritten($"row {root} is already deleted");
        }
        if (slotView.Overflow)
        {
            return NotWritten($"row {root} is an overflow row: overflow-body delete is not written (W-05/growth-structural-closure)");
        }
        if (dataPin.Bytes[_d.DataPage.Kind.Offset] == _d.DataPage.ReleasedDataKind)
        {
            return NotWritten($"row {root} cannot be read: deleted");
        }
        if (dataPin.Bytes[_d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(dataPin.Bytes, _d))
        {
            return NotWritten($"row {root} cannot be read: page {root.Page} is not an ordinary data page");
        }
        ReadOnlySpan<byte> rowBody = dataPin.Bytes.Slice(slotView.Start, slotView.Length);
        if (!RowEnvelope.TryOpen(rowBody, _d, out RowEnvelope envelope, out string? envelopeFailure))
        {
            return NotWritten($"row {root}: {envelopeFailure}");
        }
        IReadOnlyList<ColumnDescriptor> columns = _table.Columns;
        PageAllocator? allocator = null;
        List<PageEdit>? lvEdits = null;
        List<uint>? lvReleasedAtClose = null;
        int knownFixedEnd = _table.KnownFixedEnd(envelope.ColumnCount, _d);
        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDescriptor c = columns[i];
            if (c.UsesLongValueStorage && c.PhysicalNumber < envelope.ColumnCount && envelope.MaskBit(c.PhysicalNumber))
            {
                FieldRead lvRead = envelope.ReadField(c, knownFixedEnd);
                if (lvRead.Outcome != FieldOutcome.Bytes)
                {
                    return NotWritten($"field {c.Name} of row {root}: {lvRead.Failure ?? $"unexpected field outcome {lvRead.Outcome}"}");
                }
                allocator ??= new PageAllocator(_cache, _d, extent);
                lvEdits ??= [];
                lvReleasedAtClose ??= [];
                // R-FMT-2 "LV form selection and Overflow / deletion" (evidence/r-q19-growth-open/lv-op-delete-row-single,
                // lv-op-delete-row-chain; evidence/r-q22-lv-open/lv-free-timing-delete-chain) and R-CAT-1 CAT-Q r-q39
                // (evidence/r-q39-querydef-bytes/delete-querydef-*, sql-put-*): DELETE removes a single LVAL row from its
                // page (or retires an emptied catalog LVAL page to Close), or clears a chain's pages from the LV owned map.
                if (!RemoveLongValue(c, rowBody[lvRead.Start..lvRead.End], allocator, seen, lvEdits, clearedFreeLvalPages: null, out string? lvFailure, catalogDelete: catalogDelete, releasedAtClose: lvReleasedAtClose, allowChainedCatalogOleReleaseAtClose: allowChainedCatalogOleReleaseAtClose, allowEmptySingleLvalReleaseAtClose: allowEmptySingleLvalReleaseAtClose, allowEmptyMemoSingleLvalReleaseAtClose: allowEmptyMemoSingleLvalReleaseAtClose))
                {
                    return NotWritten($"field {c.Name} of row {root}: {lvFailure}");
                }
            }
        }
        if (!DataPages.CanDeleteSlot(dataPin.Bytes, root.Row, _d, out bool emptiesPage, out string? deleteFailure))
        {
            return NotWritten($"data page {root.Page}: {deleteFailure}");
        }

        // R-FMT-2 "Overflow / deletion and Map ownership" (evidence/r-q20-delete-pages/where-empty-*, dynaset-empty-all-*;
        // evidence/r-q19-growth-open/split-empty-right-leaf, split-empty-left-leaf; evidence/r-q17-growth/retire-*):
        // emptying data page P releases it (kind 01 -> 09, cleared from OwnedMap and FreeMap, freed in page 1 at
        // Database.Close) if and only if the table's FreeMap already holds a page Q < P at that moment; otherwise P
        // stays owned (kind 01), empty and compacted, and joins the FreeMap.
        bool releasePage = false;
        if (emptiesPage)
        {
            ulong latestExtent = ExtentOf(seen);
            IReadOnlyList<uint>? owned = UsageMaps.Pages(seenSource, _d, effectiveOwned, latestExtent, out TraversalFailure? ownedFailure);
            if (owned is null)
            {
                return NotWritten($"owned map cannot be read: {ownedFailure?.Predicate}");
            }
            IReadOnlyList<uint>? freePages = UsageMaps.Pages(seenSource, _d, effectiveFree, latestExtent, out TraversalFailure? freeFailure);
            if (freePages is null)
            {
                return NotWritten($"FreeMap cannot be read: {freeFailure?.Predicate}");
            }
            if (owned.Count == 0 || !owned.Contains(root.Page))
            {
                return NotWritten($"data page {root.Page} is not in the table's owned map");
            }
            if (freePages.Count == 0)
            {
                return NotWritten($"emptying data page {root.Page} when the table's FreeMap is empty is not recorded (R-FMT-2 Overflow / deletion and Map ownership)");
            }
            if (tableCursorDelete && owned.Count > 1)
            {
                return NotWritten($"table-type recordset Delete emptying data page {root.Page} of a {owned.Count}-page table is not recorded (R-FMT-2 Overflow / deletion and Map ownership)");
            }
            releasePage = freePages.Any(q => q < root.Page);
            using PinLeaseResult page0 = seenSource.PinLease(0);
            // evidence/r-cplx-rebuild/create-rb-bloat-mdb (26774ada63.a1 call 19),
            // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 calls 211 & 219),
            // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1 hbm0 -> hbm1 -> hbm2):
            // emptying a Jet 4 MDB data page in a depth-0 SQL DELETE releases it when a lower FreeMap page exists
            // (releasePage == true: kind 01 -> 09, cleared from OwnedMap/FreeMap, freed in page 1 at Close), and keeps it
            // owned (kind 01) in FreeMap when it is the lowest page (releasePage == false), matching ACCDB;
            // transactional and non-SQL MDB emptied data pages remain refused by name.
            bool isRecordedMdbSqlEmptyKeep = !releasePage && allowMdbSinglePageEmpty;
            if (page0.Succeeded
                && !DatabaseHeader.IsAccdb(page0.Bytes, _d)
                && !(releasePage && allowMdbEmptiedDataPageRelease)
                && !(catalogDelete && !releasePage)
                && !isRecordedMdbSqlEmptyKeep)
            {
                return NotWritten($"emptying data page {root.Page} in an MDB file is not recorded (R-FMT-2 Overflow / deletion and Map ownership)");
            }
        }

        IReadOnlyList<IndexCheck> distinctIndexes = semantics.DistinctPhysicalIndexes;
        List<PageEdit> edits = new((lvEdits?.Count ?? 0) + distinctIndexes.Count + 2);
        if (lvEdits is { Count: > 0 })
        {
            edits.AddRange(lvEdits);
        }
        edits.Add(new PageEdit(root.Page, new DataPageDeleteDelta(root.Row, _d, releasePage), PageRole.Data));
        List<LockResource> footprint = new((lvEdits?.Count ?? 0) + distinctIndexes.Count + 3) { TableFootprints.Row(root) };
        HashSet<LockResource>? deleteFootprintSet = null;
        if (lvEdits is { Count: > 0 })
        {
            foreach (PageEdit e in lvEdits)
            {
                AddUnique(footprint, new LockResource(e.Page, e.Role == PageRole.Map ? LockPurpose.Map : LockPurpose.DataPage), ref deleteFootprintSet);
            }
        }
        if (lvReleasedAtClose is { Count: > 0 })
        {
            foreach (uint lvReleased in lvReleasedAtClose)
            {
                AddUnique(footprint, new LockResource(lvReleased, LockPurpose.DataPage), ref deleteFootprintSet);
            }
        }
        if (releasePage)
        {
            (lvReleasedAtClose ??= []).Add(root.Page);
            AddUnique(footprint, new LockResource(root.Page, LockPurpose.DataPage));
        }
        uint[] releasedAtClose = lvReleasedAtClose is { Count: > 0 } ? [.. lvReleasedAtClose] : [];
        if (releasePage)
        {
            int mapEditStart = edits.Count;
            if (!TryApplyMapBit(_table.OwnedMap, root.Page, seen, edits, allocator: null, out string? ownClearFailure, member: false))
            {
                return NotWritten($"released data page {root.Page} leaves the owned map: {ownClearFailure}");
            }
            if (inFreeMap)
            {
                if (!TryApplyMapBit(_table.FreeMap, root.Page, seen, edits, allocator: null, out string? freeClearFailure, member: false))
                {
                    return NotWritten($"released data page {root.Page} leaves the FreeMap: {freeClearFailure}");
                }
            }
            for (int ei = mapEditStart; ei < edits.Count; ei++)
            {
                AddUnique(footprint, new LockResource(edits[ei].Page, LockPurpose.Map));
            }
        }
        else if (!inFreeMap)
        {
            // A kept page outside the FreeMap rejoins it when one of its rows is deleted (evidence/r-q16-overflow/room-middle-grow-row2-plus-30,
            // noroom-middle-room-last-grow-row2-plus-30; evidence/r-q20-delete-pages/slot-delete-*, where-empty-first, where-empty-middle,
            // dynaset-empty-all-desc; evidence/r-q19-growth-open/split-empty-left-leaf page 45).
            int mapEditStart = edits.Count;
            allocator ??= new PageAllocator(_cache, _d, ExtentOf(seen));
            if (!TryApplyMapBit(_table.FreeMap, root.Page, seen, edits, allocator, out string? rejoinFailure))
            {
                return NotWrittenOrSizeLimit(allocator, $"data page {root.Page} rejoins the FreeMap: {rejoinFailure}");
            }
            for (int ei = mapEditStart; ei < edits.Count; ei++)
            {
                AddUnique(footprint, new LockResource(edits[ei].Page, edits[ei].Role == PageRole.Catalog ? LockPurpose.TableDef : LockPurpose.Map));
            }
        }
        List<int> removedPhysical = distinctIndexes.Count == 0 ? [] : new List<int>(distinctIndexes.Count);
        NativeValue[]? stored = distinctIndexes.Count == 0 ? null : new NativeValue[columns.Count];
        Span<bool> decoded = distinctIndexes.Count == 0
            ? []
            : columns.Count <= 64
                ? stackalloc bool[columns.Count]
                : new bool[columns.Count];
        if (!decoded.IsEmpty)
        {
            decoded.Clear();
        }
        for (int idxPos = 0; idxPos < distinctIndexes.Count; idxPos++)
        {
            IndexCheck index = distinctIndexes[idxPos];
            PhysicalIndex physical = index.Physical;
            foreach (ColumnDescriptor c in index.Columns)
            {
                if (!decoded[c.Ordinal])
                {
                    stored![c.Ordinal] = FieldDecoder.ReadFromBody(rowBody, in envelope, knownFixedEnd, c, seenSource, _d);
                    if (stored[c.Ordinal].Kind == NativeKind.Failed)
                    {
                        return NotWritten($"field {c.Name} of row {root} cannot be read: {stored[c.Ordinal].Failure}");
                    }
                    decoded[c.Ordinal] = true;
                }
            }
            NullsInKey(index, stored!, out bool allNull, out bool anyNull);
            if (physical.IgnoreNulls(_d.IndexDescriptor))
            {
                if (allNull)
                {
                    continue;
                }
                if (anyNull && !IsRecordedPartialIgnoreNull(index))
                {
                    return NotWritten($"{index.Logical.Name}: partial-Null key in multi-column IgnoreNulls index (ACE entry rule is recorded only for 2-column ascending Long/Text)");
                }
            }
            byte[]? oldEntry = Entry(index, stored!, root, out string? keyFailure);
            if (oldEntry is null)
            {
                return NotWritten($"{index.Logical.Name}: {keyFailure}");
            }
            ReadOnlySpan<byte> oldKey = oldEntry.AsSpan(0, oldEntry.Length - _d.IndexPage.LeafTrailerBytes);
            uint targetLeaf;
            int leafEntryCount;
            IndexPage? emptyLeafDecoded = null;
            if (!TryFindAndAnalyzeDeleteLeafFast(physical, oldKey, oldEntry, seen, out targetLeaf, out leafEntryCount, out emptyLeafDecoded))
            {
                byte[] oldKeyBytes = oldKey.ToArray();
                var navigator = new IndexNavigator(Seen(seen), _d, physical, _table.FirstPage);
                IndexPosition? found = navigator.FindEntry(oldKeyBytes, root);
                if (found is not { } target)
                {
                    return NotWritten($"{index.Logical.Name}: the entry of row {root} is not under its stored key{(navigator.LastFailure is { } f ? ": " + f.Predicate : "")}");
                }
                targetLeaf = target.Leaf;
                using PinLeaseResult leafPin = Seen(seen).PinLease(targetLeaf);
                if (!leafPin.Succeeded)
                {
                    return NotWritten($"{index.Logical.Name}: leaf {targetLeaf} could not be pinned");
                }
                if (!IndexEntryDelete.TryAnalyzeLeafDelete(leafPin.Bytes, oldEntry, _d, out leafEntryCount, out IndexEntryDelete.DeleteValidationKind delFailKind, out string? leafFailure))
                {
                    return NotWritten(delFailKind switch
                    {
                        IndexEntryDelete.DeleteValidationKind.Structural => $"{index.Logical.Name}: page {targetLeaf}: {leafFailure ?? "not an index leaf"}",
                        IndexEntryDelete.DeleteValidationKind.MissingEntry => $"{index.Logical.Name}: leaf {targetLeaf} does not hold the row's stored entry",
                        _ => $"{index.Logical.Name}: leaf {targetLeaf}: {leafFailure}",
                    });
                }
                if (targetLeaf != physical.RootPage && leafEntryCount <= 1)
                {
                    emptyLeafDecoded = IndexPages.Decode(leafPin.Bytes, _d, out string? decodeFailure);
                    if (emptyLeafDecoded is null || !emptyLeafDecoded.IsLeaf)
                    {
                        return NotWritten($"{index.Logical.Name}: page {targetLeaf}: {decodeFailure ?? "not an index leaf"}");
                    }
                }
            }
            if (targetLeaf != physical.RootPage && leafEntryCount <= 1)
            {
                int before = edits.Count;
                lvReleasedAtClose ??= [];
                int beforeReleased = lvReleasedAtClose.Count;
                if (!UnlinkEmptyIndexLeaf(physical, targetLeaf, emptyLeafDecoded!, seen, edits, releasedAtCloseList: lvReleasedAtClose, out string? unlinkFailure, hintEntry: oldEntry))
                {
                    return NotWritten($"{index.Logical.Name}: {unlinkFailure}");
                }
                releasedAtClose = [.. lvReleasedAtClose];
                for (int ei = before; ei < edits.Count; ei++)
                {
                    PageEdit pe = edits[ei];
                    AddUnique(footprint, new LockResource(pe.Page, pe.Role == PageRole.Map ? LockPurpose.Map : LockPurpose.IndexLeaf));
                }
                for (int ri = beforeReleased; ri < lvReleasedAtClose.Count; ri++)
                {
                    AddUnique(footprint, new LockResource(lvReleasedAtClose[ri], LockPurpose.IndexLeaf));
                }
                AddUnique(footprint, new LockResource(targetLeaf, LockPurpose.IndexLeaf));
                removedPhysical.Add(physical.Number);
                continue;
            }
            edits.Add(new PageEdit(targetLeaf, new IndexEntryDelete(oldEntry, _d), PageRole.Index));
            AddUnique(footprint, new LockResource(targetLeaf, LockPurpose.IndexLeaf));
            removedPhysical.Add(physical.Number);
        }

        if (allocator is { ZeroGapPages.Count: > 0 })
        {
            foreach (uint gapPage in allocator.ZeroGapPages)
            {
                edits.Add(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data));
                AddUnique(footprint, new LockResource(gapPage, LockPurpose.DataPage));
            }
        }
        IReadOnlyList<uint> allocatedGlobalMapPages = allocator is { AllocatedCount: > 0 } ? [.. allocator.AllocatedPages] : [];
        ulong baseExtentPages = allocator is { AllocatedCount: > 0 } ? Math.Max(_pageCount, _cache.KnownExtentPages) : 0;
        int[] removedPhysicalArr = removedPhysical.Count == 0 ? [] : [.. removedPhysical];

        if (deferTableDefCounts)
        {
            return new CompiledChange(new PhysicalChange(_cache, edits, footprint)
            {
                AllocatedGlobalMapPages = allocatedGlobalMapPages,
                BaseExtentPages = baseExtentPages,
                DeferredEntryDecrements = removedPhysicalArr,
                ReleasedAtClose = releasedAtClose,
            }, null);
        }
        using PinLeaseResult tdefPin = Seen(seen).PinLease(_table.FirstPage);
        if (!tdefPin.Succeeded)
        {
            return NotWritten($"TableDef page {_table.FirstPage} could not be pinned");
        }
        if (!TableDefCountsDelta.CanApply(tdefPin.Bytes, -1, null, false, [], removedPhysicalArr, _d, out string? tdefFailure))
        {
            return NotWritten($"TableDef {_table.FirstPage}: {tdefFailure}");
        }
        edits.Add(new PageEdit(_table.FirstPage, new TableDefCountsDelta(-1, null, [], removedPhysicalArr, _d), PageRole.Catalog));
        AddUnique(footprint, new LockResource(_table.FirstPage, LockPurpose.TableDef));
        return new CompiledChange(new PhysicalChange(_cache, edits, footprint)
        {
            AllocatedGlobalMapPages = allocatedGlobalMapPages,
            BaseExtentPages = baseExtentPages,
            ReleasedAtClose = releasedAtClose,
        }, null);
    }

    /// <summary>
    /// The TableDef counts a recordset's Deletes left for its Close (<see cref="PhysicalChange.DeferredEntryDecrements"/>;
    /// evidence/r-q17-growth/retire-rs-delete-au1: after ten Deletes, one at a time and each its own commit, the
    /// recordset's Close writes page 107 byte 16, the row count, as one more commit).
    /// </summary>
    public CompiledChange CompileTableDefCounts(int rowCountDelta, IReadOnlyList<int> decrementEntryCounts, PrivateOverlay? seen = null) =>
        CompileTableDefCounts(rowCountDelta, [], decrementEntryCounts, seen);

    /// <summary>
    /// Compile a combined TableDef counter commit (row count delta plus index UniqueEntryCount increments and decrements).
    /// </summary>
    public CompiledChange CompileTableDefCounts(int rowCountDelta, IReadOnlyList<int> incrementEntryCounts, IReadOnlyList<int> decrementEntryCounts, PrivateOverlay? seen = null, uint? complexAutoNumberFloor = null)
    {
        using PinLeaseResult tdefPin = Seen(seen).PinLease(_table.FirstPage);
        if (!tdefPin.Succeeded)
        {
            return NotWritten($"TableDef page {_table.FirstPage} could not be pinned");
        }
        byte[] tdefCopy = tdefPin.Bytes.ToArray();
        if (!TableDefUpdater.TryUpdateCounts(tdefCopy, rowCountDelta, null, incrementEntryCounts, decrementEntryCounts, _d, out string? tdefFailure, complexAutoNumberFloor))
        {
            return NotWritten($"TableDef {_table.FirstPage}: {tdefFailure}");
        }
        return new CompiledChange(new PhysicalChange(
            _cache,
            [new PageEdit(_table.FirstPage, new TableDefCountsDelta(rowCountDelta, null, [.. incrementEntryCounts], [.. decrementEntryCounts], _d, complexAutoNumberFloor: complexAutoNumberFloor), PageRole.Catalog)],
            [new LockResource(_table.FirstPage, LockPurpose.TableDef)]), null);
    }

    /// <summary>
    /// Compile <c>DELETE FROM T</c> without WHERE (W-05/growth-structural-closure; R-FMT-2 "only DELETE without WHERE
    /// releases a table's data page", evidence/r-q17-growth/retire-delete-au1, retire-delete-au1-read-open): the table's
    /// data pages are released without being written (their rows and slots stay as they were). In the statement their bits
    /// leave the table's owned map and FreeMap, LVAL pages leave their column owned/free maps, any multi-level index pages
    /// leave the index owned map, the TableDef's row count and every index's counters (word0, word1) become 0, and every
    /// index's root becomes an empty leaf; page 1 (or its <c>0x05</c> bitmap page) marks all released pages free at the
    /// session's Close (<see cref="PhysicalChange.ReleasedAtClose"/>). <paramref name="rows"/> is the number of rows removed.
    /// Single-page, single-leaf-root, non-LVAL tables take the exact byte-identical <c>retire-delete-au1</c> path.
    /// </summary>
    public CompiledChange CompileRelease(MutationSemantics semantics, out int rows, PrivateOverlay? seen = null, bool allowComplexParentRelease = false, bool allowAppendOnlyParentRelease = false)
    {
        rows = 0;
        bool allowComplexRelease = allowComplexParentRelease && (!semantics.HasAppendOnlyColumns || allowAppendOnlyParentRelease);
        if (!allowComplexRelease && HasComplexOrAppendOnlyBacking(semantics, _table))
        {
            return NotWritten($"NotModelled.Edit.ComplexRowDelete: releasing pages of table '{semantics.TableName}' with complex, Attachment, or AppendOnly VersionHistory backing table(s) is not recorded; refusing before mutation to prevent orphaned backing rows/LVAL chains (BUG-CRB-038)");
        }
        if (_pageCount == 0)
        {
            return NotWritten("file page count is not supplied for the owned-map traversal");
        }
        RowLocator effectiveOwned = UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.OwnedMap, _cache, _d, seen, edits: null);
        ValidatedMapDeclaration? ownedDecl = UsageMaps.ReadValidated(Seen(seen), _d, effectiveOwned, ExtentOf(seen), out TraversalFailure? ownedFailure);
        if (ownedDecl is null)
        {
            return NotWritten($"owned map cannot be read: {ownedFailure?.Predicate}");
        }
        // Peek up to 2 pages via streaming UsageMapPageCursor to check the exact 1-page retire-delete-au1 fast path
        // without materializing a full owned-page list (A-04 §6.3, O2, P2).
        uint firstOwnedPage = 0;
        bool hasSingleOwnedPage = false;
        using (var peekCursor = UsageMapPageCursor.FromValidated(Seen(seen), _d, ownedDecl, ExtentOf(seen)))
        {
            if (peekCursor.TryMoveNext(out firstOwnedPage, out TraversalFailure? peekFail1))
            {
                bool hasSecond = peekCursor.TryMoveNext(out _, out TraversalFailure? peekFail2);
                if (peekFail2 is not null)
                {
                    return NotWritten($"owned map cannot be read: {peekFail2.Predicate}");
                }
                hasSingleOwnedPage = !hasSecond;
            }
            else if (peekFail1 is not null)
            {
                return NotWritten($"owned map cannot be read: {peekFail1.Predicate}");
            }
        }
        List<IGrouping<int, IndexCheck>> trees = [.. semantics.Indexes.GroupBy(x => x.Physical.Number)];
        bool hasLongValue = _table.Columns.Any(c => c.UsesLongValueStorage) || _table.LongValueMaps.Count > 0;

        // Preserve the exact byte-identical recorded path for 1 data page, 1 leaf-root index, no LVAL, no overflow.
        if (!hasLongValue && hasSingleOwnedPage && trees.Count == 1)
        {
            uint singlePage = firstOwnedPage;
            using PinLeaseResult dataPin = Seen(seen).PinLease(singlePage);
            if (!dataPin.Succeeded)
            {
                return NotWritten($"data page {singlePage} could not be pinned");
            }
            bool hasOverflow = false;
            int singleRows = 0;
            int count = (int)_d.DataPage.RowCount.Read(dataPin.Bytes);
            for (int i = 0; i < count; i++)
            {
                if (DataPages.CheckedSlot(dataPin.Bytes, i, _d, out string? slotFailure) is not { } slot)
                {
                    return NotWritten($"data page {singlePage} slot {i}: {slotFailure}");
                }
                if (slot.Overflow)
                {
                    hasOverflow = true;
                    break;
                }
                singleRows += slot.Deleted ? 0 : 1;
            }
            if (!hasOverflow)
            {
                PhysicalIndex physical = trees[0].First().Physical;
                using PinLeaseResult rootPin = Seen(seen).PinLease(physical.RootPage);
                if (!rootPin.Succeeded || IndexPages.Decode(rootPin.Bytes, _d, out string? rootFailure) is not { } root)
                {
                    return NotWritten($"index root {physical.RootPage} cannot be read");
                }
                if (root.IsLeaf)
                {
                    rows = singleRows;
                    List<PageEdit> fastEdits = [];
                    if (!TryApplyMapBit(_table.OwnedMap, singlePage, seen, fastEdits, allocator: null, out string? mapFailure, member: false))
                    {
                        return NotWritten($"the owned map: {mapFailure}");
                    }
                    TryApplyMapBit(_table.FreeMap, singlePage, seen, fastEdits, allocator: null, out _, member: false);
                    byte[] emptied = rootPin.Bytes.ToArray();
                    if (!IndexPages.TryWriteEntries(emptied, [], 0, _d, out string? emptyFailure))
                    {
                        return NotWritten($"index root {physical.RootPage}: {emptyFailure}");
                    }
                    fastEdits.Add(new PageEdit(physical.RootPage, new WholePage(emptied), PageRole.Index));
                    using PinLeaseResult tdefPin = Seen(seen).PinLease(_table.FirstPage);
                    if (!tdefPin.Succeeded)
                    {
                        return NotWritten($"TableDef page {_table.FirstPage} could not be pinned");
                    }
                    if (!TableDefUpdater.TryReadEntryCount(tdefPin.Bytes, physical.Number, _d, out _) || !TableDefUpdater.TryReadUniqueEntryCount(tdefPin.Bytes, physical.Number, _d, out _))
                    {
                        return NotWritten($"index {physical.Number}'s counter cannot be read");
                    }
                    byte[] tdef = tdefPin.Bytes.ToArray();
                    _d.TableDef.RowCount.Write(tdef, 0);
                    int w0 = TableDefUpdater.EntryCountOffset(physical.Number, _d);
                    int w1 = TableDefUpdater.UniqueEntryCountOffset(physical.Number, _d);
                    BinaryPrimitives.WriteUInt32LittleEndian(tdef.AsSpan(w0, 4), 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(tdef.AsSpan(w1, 4), 0);
                    int rowAt = _d.TableDef.RowCount.Offset;
                    fastEdits.Add(new PageEdit(_table.FirstPage, new BytePatch(rowAt, tdef.AsSpan(rowAt, _d.TableDef.RowCount.Width).ToArray()), PageRole.Catalog));
                    fastEdits.Add(new PageEdit(_table.FirstPage, new BytePatch(w0, tdef.AsSpan(w0, 4).ToArray()), PageRole.Catalog));
                    fastEdits.Add(new PageEdit(_table.FirstPage, new BytePatch(w1, tdef.AsSpan(w1, 4).ToArray()), PageRole.Catalog));
                    List<LockResource> fastFootprint = [new LockResource(singlePage, LockPurpose.DataPage), new LockResource(physical.RootPage, LockPurpose.IndexLeaf), new LockResource(_table.FirstPage, LockPurpose.TableDef)];
                    foreach (PageEdit e in fastEdits)
                    {
                        if (e.Role == PageRole.Map)
                        {
                            AddUnique(fastFootprint, new LockResource(e.Page, LockPurpose.Map));
                        }
                    }
                    return new CompiledChange(new PhysicalChange(_cache, fastEdits, fastFootprint) { ReleasedAtClose = [singlePage] }, null);
                }
            }
        }

        RowLocator effectiveFree = UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.FreeMap, _cache, _d, seen, edits: null);
        ValidatedMapDeclaration? freeMapDecl = UsageMaps.ReadValidated(Seen(seen), _d, effectiveFree, ExtentOf(seen), out TraversalFailure? freeFailure);
        if (freeMapDecl is null)
        {
            return NotWritten($"FreeMap cannot be read: {freeFailure?.Predicate}");
        }
        List<PageEdit> edits = [];
        List<uint> releasedAtClose = [];
        var releasedSet = new PageDedupSet();
        List<LockResource> footprint = [];
        var footprintPages = new HashSet<(ulong Page, LockPurpose Purpose)>();
        void AddFootprint(uint pg, LockPurpose purpose)
        {
            if (footprintPages.Add((pg, purpose)))
            {
                footprint.Add(new LockResource(pg, purpose));
            }
        }

        List<uint> clearedDataOwned = [];
        List<uint> clearedDataFree = [];
        using (var freeBmpHold = new SourceHold(Seen(seen)))
        using (var ownedCursor = UsageMapPageCursor.FromValidated(Seen(seen), _d, ownedDecl, ExtentOf(seen)))
        {
            TraversalFailure? ownStepFail = null;
            while (ownedCursor.TryMoveNext(out uint dataPage, out ownStepFail))
            {
                using PinLeaseResult dataPin = Seen(seen).PinLease(dataPage);
                if (!dataPin.Succeeded)
                {
                    return NotWritten($"data page {dataPage} could not be pinned");
                }
                if (dataPin.Bytes.Length != _d.PageSize || dataPin.Bytes[_d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(dataPin.Bytes, _d))
                {
                    continue;
                }
                int count = (int)_d.DataPage.RowCount.Read(dataPin.Bytes);
                for (int i = 0; i < count; i++)
                {
                    if (DataPages.CheckedSlot(dataPin.Bytes, i, _d, out string? slotFailure) is not { } slot)
                    {
                        return NotWritten($"data page {dataPage} slot {i}: {slotFailure}");
                    }
                    if (!slot.Deleted)
                    {
                        rows++;
                    }
                }
                clearedDataOwned.Add(dataPage);
                bool inFree = freeMapDecl.ContainsPage(Seen(seen), _d, dataPage, out _, out TraversalFailure? freeChkFail, freeBmpHold);
                if (freeChkFail is not null)
                {
                    return NotWritten($"the FreeMap: {freeChkFail.Predicate}");
                }
                if (inFree)
                {
                    clearedDataFree.Add(dataPage);
                }
                if (releasedSet.Add(dataPage))
                {
                    releasedAtClose.Add(dataPage);
                }
                AddFootprint(dataPage, LockPurpose.DataPage);
            }
            if (ownStepFail is not null)
            {
                return NotWritten($"owned map cannot be read: {ownStepFail.Predicate}");
            }
        }
        if (!TryClearMapBitsBulk(_table.OwnedMap, clearedDataOwned, seen, edits, out string? ownBulkFail))
        {
            return NotWritten($"the owned map: {ownBulkFail}");
        }
        if (!TryClearMapBitsBulk(_table.FreeMap, clearedDataFree, seen, edits, out string? freeBulkFail))
        {
            return NotWritten($"the FreeMap: {freeBulkFail}");
        }

        foreach (LvalColumnMapSpec lv in _table.LongValueMaps)
        {
            RowLocator effLvOwned = UsageMapRelocator.ResolveEffectiveMapLocator(_table, lv.OwnedMap, _cache, _d, seen, edits);
            RowLocator effLvFree = UsageMapRelocator.ResolveEffectiveMapLocator(_table, lv.FreeMap, _cache, _d, seen, edits);
            ValidatedMapDeclaration? lvFreeDecl = UsageMaps.ReadValidated(Seen(seen), _d, effLvFree, ExtentOf(seen), out TraversalFailure? lvFreeFail);
            if (lvFreeDecl is null)
            {
                return NotWritten($"LVAL free map for column {lv.PhysicalNumber} cannot be read: {lvFreeFail?.Predicate}");
            }
            List<uint> clearedLvOwned = [];
            List<uint> clearedLvFree = [];
            using var lvCursor = UsageMapPageCursor.Open(Seen(seen), _d, effLvOwned, ExtentOf(seen), out TraversalFailure? lvOwnFail);
            if (lvOwnFail is not null)
            {
                return NotWritten($"LVAL owned map for column {lv.PhysicalNumber} cannot be read: {lvOwnFail.Predicate}");
            }
            using (var lvFreeHold = new SourceHold(Seen(seen)))
            {
                TraversalFailure? lvStepFail = null;
                while (lvCursor.TryMoveNext(out uint lvPage, out lvStepFail))
                {
                    clearedLvOwned.Add(lvPage);
                    bool inLvFree = lvFreeDecl.ContainsPage(Seen(seen), _d, lvPage, out _, out TraversalFailure? lvChkFail, lvFreeHold);
                    if (lvChkFail is not null)
                    {
                        return NotWritten($"the LVAL free map: {lvChkFail.Predicate}");
                    }
                    if (inLvFree)
                    {
                        clearedLvFree.Add(lvPage);
                    }
                    if (releasedSet.Add(lvPage))
                    {
                        releasedAtClose.Add(lvPage);
                    }
                    AddFootprint(lvPage, LockPurpose.DataPage);
                }
                if (lvStepFail is not null)
                {
                    return NotWritten($"LVAL owned map for column {lv.PhysicalNumber} cannot be read: {lvStepFail.Predicate}");
                }
            }
            if (!TryClearMapBitsBulk(lv.OwnedMap, clearedLvOwned, seen, edits, out string? lvOwnClearFail))
            {
                return NotWritten($"the LVAL owned map: {lvOwnClearFail}");
            }
            if (!TryClearMapBitsBulk(lv.FreeMap, clearedLvFree, seen, edits, out string? lvFreeClearFail))
            {
                return NotWritten($"the LVAL free map: {lvFreeClearFail}");
            }
        }

        List<int> clearedIndexNumbers = [];
        foreach (IGrouping<int, IndexCheck> tree in trees)
        {
            PhysicalIndex physical = tree.First().Physical;
            using PinLeaseResult rootPin = Seen(seen).PinLease(physical.RootPage);
            if (!rootPin.Succeeded || IndexPages.Decode(rootPin.Bytes, _d, out string? rootFailure) is not { } root)
            {
                return NotWritten($"index root {physical.RootPage} cannot be read");
            }
            if (root.IsLeaf)
            {
                if (root.Count > 0 || root.PrefixLength != 0)
                {
                    byte[] emptied = rootPin.Bytes.ToArray();
                    if (!IndexPages.TryWriteEntries(emptied, [], 0, _d, out string? emptyFailure))
                    {
                        return NotWritten($"index root {physical.RootPage}: {emptyFailure}");
                    }
                    edits.Add(new PageEdit(physical.RootPage, new WholePage(emptied), PageRole.Index));
                }
            }
            else
            {
                RowLocator effIdxOwned = UsageMapRelocator.ResolveEffectiveMapLocator(_table, physical.OwnedMap, _cache, _d, seen, edits);
                List<uint> clearedIdxPages = [];
                using var idxCursor = UsageMapPageCursor.Open(Seen(seen), _d, effIdxOwned, ExtentOf(seen), out TraversalFailure? idxOwnFail);
                if (idxOwnFail is not null)
                {
                    return NotWritten($"index {physical.Number} owned map cannot be read: {idxOwnFail.Predicate}");
                }
                TraversalFailure? idxStepFail = null;
                while (idxCursor.TryMoveNext(out uint idxPage, out idxStepFail))
                {
                    if (idxPage == physical.RootPage)
                    {
                        continue;
                    }
                    clearedIdxPages.Add(idxPage);
                    if (releasedSet.Add(idxPage))
                    {
                        releasedAtClose.Add(idxPage);
                    }
                    AddFootprint(idxPage, LockPurpose.IndexLeaf);
                }
                if (idxStepFail is not null)
                {
                    return NotWritten($"index {physical.Number} owned map cannot be read: {idxStepFail.Predicate}");
                }
                if (!TryClearMapBitsBulk(physical.OwnedMap, clearedIdxPages, seen, edits, out string? idxClearFail))
                {
                    return NotWritten($"index {physical.Number} owned map: {idxClearFail}");
                }
                byte[] emptied = new byte[_d.PageSize];
                IndexPages.InitializeLeaf(emptied, _table.FirstPage, _d);
                edits.Add(new PageEdit(physical.RootPage, new WholePage(emptied), PageRole.Index));
            }
            AddUnique(footprint, new LockResource(physical.RootPage, LockPurpose.IndexLeaf));
            clearedIndexNumbers.Add(physical.Number);
        }

        using PinLeaseResult tdefAllPin = Seen(seen).PinLease(_table.FirstPage);
        if (!tdefAllPin.Succeeded)
        {
            return NotWritten($"TableDef page {_table.FirstPage} could not be pinned");
        }
        bool needTdefWrite = _d.TableDef.RowCount.Read(tdefAllPin.Bytes) != 0;
        byte[] tdefAll = tdefAllPin.Bytes.ToArray();
        _d.TableDef.RowCount.Write(tdefAll, 0);
        int rowCountAt = _d.TableDef.RowCount.Offset;
        if (needTdefWrite)
        {
            edits.Add(new PageEdit(_table.FirstPage, new BytePatch(rowCountAt, tdefAll.AsSpan(rowCountAt, _d.TableDef.RowCount.Width).ToArray()), PageRole.Catalog));
        }
        foreach (int physNum in clearedIndexNumbers)
        {
            if (!TableDefUpdater.TryReadEntryCount(tdefAllPin.Bytes, physNum, _d, out uint curW0)
                || !TableDefUpdater.TryReadUniqueEntryCount(tdefAllPin.Bytes, physNum, _d, out uint curW1))
            {
                return NotWritten($"index {physNum}'s counter cannot be read");
            }
            if (curW0 != 0 || curW1 != 0 || needTdefWrite)
            {
                int w0Off = TableDefUpdater.EntryCountOffset(physNum, _d);
                int w1Off = TableDefUpdater.UniqueEntryCountOffset(physNum, _d);
                BinaryPrimitives.WriteUInt32LittleEndian(tdefAll.AsSpan(w0Off, 4), 0);
                BinaryPrimitives.WriteUInt32LittleEndian(tdefAll.AsSpan(w1Off, 4), 0);
                edits.Add(new PageEdit(_table.FirstPage, new BytePatch(w0Off, tdefAll.AsSpan(w0Off, 4).ToArray()), PageRole.Catalog));
                edits.Add(new PageEdit(_table.FirstPage, new BytePatch(w1Off, tdefAll.AsSpan(w1Off, 4).ToArray()), PageRole.Catalog));
                needTdefWrite = true;
            }
        }
        if (needTdefWrite)
        {
            AddUnique(footprint, new LockResource(_table.FirstPage, LockPurpose.TableDef));
        }
        foreach (PageEdit e in edits)
        {
            if (e.Role == PageRole.Map)
            {
                AddUnique(footprint, new LockResource(e.Page, LockPurpose.Map));
            }
        }
        return new CompiledChange(new PhysicalChange(_cache, edits, footprint) { ReleasedAtClose = releasedAtClose }, null);
    }

    /// <summary>
    /// Compile the non-transactional TableDef AutoNumber persistence when <c>AddNew</c> consumes a generated ticket
    /// (R-FMT-2 Generated values; evidence/r-q-fmt-sort/auto-cancel-fail-accdb, evidence/r-q10-commit-counter-edits,
    /// evidence/r-q27-autonumber-txn/ins-req-3314-fail, ins-val-3316-fail, ins-conv-3464-fail,
    /// memo-zerolength-false-fail, memo-zerolength-unset-fail) or reseeds 0x14..0x17 on a refused explicit value
    /// (<c>evidence/r-q27-autonumber-txn/exp-uk-dup-40</c>, <c>exp-uk-dup-5</c>): updates TableDef AutoNumber at offset
    /// 20 without changing RowCount or index counters.
    /// </summary>
    public CompiledChange CompileAutoNumberAdvance(uint autoNumberFloor, PrivateOverlay? seen = null, bool reseedAutoNumber = false)
    {
        using PinLeaseResult tdefPin = Seen(seen).PinLease(_table.FirstPage);
        if (!tdefPin.Succeeded)
        {
            return NotWritten($"TableDef page {_table.FirstPage} could not be pinned");
        }
        byte[] tdefCopy = tdefPin.Bytes.ToArray();
        if (!TableDefCountsDelta.TryApply(tdefCopy, 0, autoNumberFloor, reseedAutoNumber, [], [], _d, out string? tdefFailure))
        {
            return NotWritten($"TableDef {_table.FirstPage}: {tdefFailure}");
        }
        if (!reseedAutoNumber && tdefCopy.AsSpan().SequenceEqual(tdefPin.Bytes))
        {
            return new CompiledChange(new PhysicalChange(_cache, [], []), null);
        }
        return new CompiledChange(new PhysicalChange(
            _cache,
            [new PageEdit(_table.FirstPage, new TableDefCountsDelta(0, autoNumberFloor, [], [], _d, reseedAutoNumber), PageRole.Catalog)],
            [new LockResource(_table.FirstPage, LockPurpose.TableDef)]), null);
    }

    /// <summary>
    /// Compile the TableDef side effects of an <c>AddNew</c> whose <c>Update</c> is refused 3022 by unique physical
    /// index <paramref name="refusingPhysicalNumber"/> (R-FMT-2 II-05, evidence/r-q-fmt-sort/dc-rules-accdb,
    /// evidence/r-q10-commit-counter-edits, evidence/r-q18-statements/ins-dup-plain) or 3201 by a foreign-key physical
    /// index (<c>evidence/r-q27-autonumber-txn/ins-fk-3201-fail</c>): each physical index strictly before
    /// <paramref name="refusingPhysicalNumber"/> whose candidate key is not already present increments its
    /// UniqueEntryCount (word1), and the AutoNumber floor is persisted; with
    /// <paramref name="reseedAutoNumber"/> the word takes the explicit value exactly, also downward or when equal to the
    /// stored word (<c>evidence/r-q-expr-sql/act-ins-autonumber</c> seq 349,
    /// <c>evidence/r-q-fmt-sort/auto-cancel-fail-accdb</c> seq 257, <c>evidence/r-sql-2-3/act-ins-defaults</c> seq 81 and
    /// 91, <c>evidence/r-q27-autonumber-txn/exp-pk-dup-10</c>, <c>exp-pk-dup-5</c>, <c>exp-uk-dup-40</c>,
    /// <c>exp-uk-dup-5</c>). For an explicit AutoNumber reseed (<paramref name="reseedAutoNumber"/> with non-null
    /// <paramref name="autoNumberFloor"/>), emits the TableDef edit even when the stored word already equals the target
    /// so page 0 offset 3586 still bumps +1 (<c>exp-pk-dup-10</c>); otherwise returns empty edits when no TableDef word
    /// changes.
    /// </summary>
    public CompiledChange CompileRefusedUniqueInsert(
        MutationSemantics semantics,
        IReadOnlyList<NativeValue> values,
        int refusingPhysicalNumber,
        uint? autoNumberFloor,
        PrivateOverlay? seen = null,
        bool reseedAutoNumber = false,
        IReadOnlyList<uint>? sessionReservedPages = null,
        bool checkSplitRollback = false)
    {
        values = NormalizeMaskBooleans(values);
        List<int> incrementUnique = [];
        foreach (IGrouping<int, IndexCheck> tree in semantics.Indexes.GroupBy(x => x.Physical.Number).OrderBy(g => g.Key))
        {
            if (tree.Key >= refusingPhysicalNumber)
            {
                break;
            }
            IndexCheck index = tree.First();
            PhysicalIndex physical = index.Physical;
            NullsInKey(index, values, out bool allNull, out bool anyNull);
            if (physical.IgnoreNulls(_d.IndexDescriptor))
            {
                if (allNull)
                {
                    continue;
                }
                if (anyNull && !IsRecordedPartialIgnoreNull(index))
                {
                    return NotWritten($"{index.Logical.Name}: partial-Null key in multi-column IgnoreNulls index (ACE entry rule is recorded only for 2-column ascending Long/Text)");
                }
            }
            byte[]? newKey = Key(index, values, out string? keyFailure);
            if (newKey is null)
            {
                return NotWritten($"{index.Logical.Name}: {keyFailure}");
            }
            var navigator = new IndexNavigator(Seen(seen), _d, physical, _table.FirstPage);
            IndexPosition? lb = navigator.LowerBound(KeyBound.Low(newKey));
            if (navigator.LastFailure is { } navFailure)
            {
                return NotWritten($"{index.Logical.Name}: {navFailure.Predicate}");
            }
            bool keyPresent = lb is { } hit && navigator.KeyMatches(hit, KeyBound.Low(newKey));
            if (!keyPresent)
            {
                incrementUnique.Add(physical.Number);
            }
        }
        List<PageEdit> splitRollbackEdits = [];
        List<uint> splitRollbackHoles = [];
        if (checkSplitRollback)
        {
            // evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb (r-q113-unique-3022-holes-rover-v3.a1.json
            // LB row 83 UX_KN -> {62,63}, LC row 44 UX_K -> {65,66}) and
            // evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb (r-q112-len-series-sharp-s-v2.a1.json):
            // when a depth-0 non-AutoNumber ACCDB Recordset AddNew hits 3022 after its refusing unique root leaf
            // cannot fit the entry, ACE allocates 2 split pages from the session reserved pool, rolls back the split,
            // and frees those 2 pages directly back to Page 1 while advancing the session reserved cursor past them.
            IndexCheck? refusingIndex = semantics.DistinctPhysicalIndexes.FirstOrDefault(x => x.Physical.Number == refusingPhysicalNumber);
            if (refusingIndex is not null)
            {
                byte[]? refKey = Key(refusingIndex, values, out string? refKeyFailure);
                if (refKey is null)
                {
                    return NotWritten($"{refusingIndex.Logical.Name}: {refKeyFailure}");
                }
                byte[] refEntry = EncodeEntry(refKey, default);
                if (LeafForInsert(refusingIndex.Physical, refEntry, seen, out string? refDescentFailure) is not { } targetLeaf)
                {
                    return NotWritten($"{refusingIndex.Logical.Name}: {refDescentFailure}");
                }
                using PinLeaseResult leafPin = Seen(seen).PinLease(targetLeaf);
                if (!leafPin.Succeeded)
                {
                    return NotWritten($"{refusingIndex.Logical.Name}: leaf {targetLeaf} could not be pinned");
                }
                if (!IndexEntryInsert.TryAnalyzeLeafInsert(
                    leafPin.Bytes,
                    refEntry,
                    refKey,
                    _table.FirstPage,
                    _d,
                    out bool canApply,
                    out _,
                    out _,
                    out bool payloadOverflow,
                    out string? refInsertFailure))
                {
                    return NotWritten($"{refusingIndex.Logical.Name}: page {targetLeaf}: {refInsertFailure}");
                }
                if (!canApply && payloadOverflow)
                {
                    ulong extent = ExtentOf(seen);
                    if (refusingPhysicalNumber <= 0
                        || targetLeaf != refusingIndex.Physical.RootPage
                        || IndexPages.Decode(leafPin.Bytes, _d, out _) is not { IsLeaf: true }
                        || sessionReservedPages is not { Count: >= 2 }
                        || sessionReservedPages[0] != extent
                        || sessionReservedPages[1] != sessionReservedPages[0] + 1)
                    {
                        return NotWritten($"refused 3022 unique insert on {refusingIndex.Logical.Name} requiring a leaf split outside recorded secondary-index root-leaf contiguous tail reservation is not recorded (evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb)");
                    }
                    uint hole0 = sessionReservedPages[0];
                    uint hole1 = sessionReservedPages[1];
                    var freeAllocator = new PageAllocator(_cache, _d, extent);
                    if (freeAllocator.Free(seen, hole0, out string? freeFail0) is not { } edit0)
                    {
                        return NotWritten($"refused 3022 split-rollback freeing page {hole0}: {freeFail0}");
                    }
                    if (freeAllocator.Free(seen, hole1, out string? freeFail1) is not { } edit1)
                    {
                        return NotWritten($"refused 3022 split-rollback freeing page {hole1}: {freeFail1}");
                    }
                    if (edit0.Page == edit1.Page
                        && edit0.Delta is BitDelta b0
                        && edit1.Delta is BitDelta b1
                        && b0.Offset == b1.Offset)
                    {
                        splitRollbackEdits.Add(new PageEdit(edit0.Page, new BitDelta(b0.Offset, (byte)(b0.Set | b1.Set), (byte)(b0.Clear | b1.Clear)), PageRole.Map));
                    }
                    else
                    {
                        splitRollbackEdits.Add(edit0);
                        splitRollbackEdits.Add(edit1);
                    }
                    splitRollbackHoles.Add(hole0);
                    splitRollbackHoles.Add(hole1);
                }
            }
        }
        using PinLeaseResult tdefPin = Seen(seen).PinLease(_table.FirstPage);
        if (!tdefPin.Succeeded)
        {
            return NotWritten($"TableDef page {_table.FirstPage} could not be pinned");
        }
        byte[] tdefCopy = tdefPin.Bytes.ToArray();
        if (!TableDefCountsDelta.TryApply(tdefCopy, 0, autoNumberFloor, reseedAutoNumber, incrementUnique, [], _d, out string? tdefFailure))
        {
            return NotWritten($"TableDef {_table.FirstPage}: {tdefFailure}");
        }
        bool tdefChanged = (reseedAutoNumber && autoNumberFloor is not null) || !tdefCopy.AsSpan().SequenceEqual(tdefPin.Bytes);
        if (!tdefChanged && splitRollbackEdits.Count == 0)
        {
            return new CompiledChange(new PhysicalChange(_cache, [], []), null);
        }
        List<PageEdit> edits = [];
        List<LockResource> footprint = [];
        if (tdefChanged)
        {
            edits.Add(new PageEdit(_table.FirstPage, new TableDefCountsDelta(0, autoNumberFloor, [.. incrementUnique], [], _d, reseedAutoNumber), PageRole.Catalog));
            footprint.Add(new LockResource(_table.FirstPage, LockPurpose.TableDef));
        }
        for (int i = 0; i < splitRollbackEdits.Count; i++)
        {
            PageEdit edit = splitRollbackEdits[i];
            edits.Add(edit);
            AddUnique(footprint, new LockResource(edit.Page, LockPurpose.Map));
        }
        return new CompiledChange(new PhysicalChange(_cache, edits, footprint)
        {
            ConsumedReservedPages = splitRollbackHoles.Count > 0 ? [.. splitRollbackHoles] : [],
        }, null);
    }

    private static byte[] EncodeEntry(byte[] key, RowId root) => IndexEntryInsert.EncodeEntry(key, root);

    private static void NullsInKey(IndexCheck index, IReadOnlyList<NativeValue> values, out bool allNull, out bool anyNull)
    {
        allNull = index.Columns.Count > 0;
        anyNull = false;
        foreach (ColumnDescriptor c in index.Columns)
        {
            bool isNull = values[c.Ordinal].Kind == NativeKind.Null;
            allNull &= isNull;
            anyNull |= isNull;
        }
    }

    private static void AddUnique(List<LockResource> list, LockResource resource)
    {
        if (!list.Contains(resource))
        {
            list.Add(resource);
        }
    }

    private static void AddUnique(List<LockResource> list, LockResource resource, ref HashSet<LockResource>? seenSet)
    {
        if (seenSet is not null)
        {
            if (seenSet.Add(resource))
            {
                list.Add(resource);
            }
            return;
        }
        if (list.Contains(resource))
        {
            return;
        }
        list.Add(resource);
        if (list.Count >= 16)
        {
            seenSet = new HashSet<LockResource>(list);
        }
    }

    private readonly record struct ChainExtentReserveCapture(uint FirstFreeBefore, byte[] GlobalMapBefore);

    private bool InsertIndexEntryForUpdate(
        IndexCheck index,
        RowId root,
        IReadOnlyList<NativeValue> values,
        PrivateOverlay? seen,
        ref PageAllocator? allocator,
        Func<PageAllocator> createAllocator,
        List<PageEdit> edits,
        List<LockResource> footprint,
        out string? failure)
    {
        PhysicalIndex physical = index.Physical;
        byte[]? newKey = Key(index, values, out string? keyFailure);
        if (newKey is null)
        {
            failure = $"{index.Logical.Name}: {keyFailure}";
            return false;
        }
        byte[] newEntry = EncodeEntry(newKey, root);
        if (LeafForInsert(physical, newEntry, seen, out string? descentFailure) is not { } targetLeaf)
        {
            failure = $"{index.Logical.Name}: {descentFailure}";
            return false;
        }
        using PinLeaseResult leafPin = Seen(seen).PinLease(targetLeaf);
        if (!leafPin.Succeeded)
        {
            failure = $"{index.Logical.Name}: leaf {targetLeaf} could not be pinned";
            return false;
        }
        if (IndexPages.Decode(leafPin.Bytes, _d, out string? leafFailure) is not { } leaf || !leaf.IsLeaf)
        {
            failure = $"{index.Logical.Name}: page {targetLeaf}: {leafFailure ?? "not an index leaf"}";
            return false;
        }
        byte[][] entries = IndexPages.Entries(leaf);
        byte[] leafCopy = leafPin.Bytes.ToArray();
        if (IndexEntryInsert.TryApply(leafCopy, newEntry, _d, out string? insertFailure))
        {
            edits.Add(new PageEdit(targetLeaf, new IndexEntryInsert(newEntry, _d), PageRole.Index));
            AddUnique(footprint, new LockResource(targetLeaf, LockPurpose.IndexLeaf));
            failure = null;
            return true;
        }
        int before = edits.Count;
        allocator ??= createAllocator();
        if (!GrownTree(physical, targetLeaf, leaf, entries, newEntry, allocator, seen, edits, out string? growFailure, allowUncoveredRecompress: true))
        {
            failure = $"{index.Logical.Name}: leaf {targetLeaf}: {insertFailure}; {growFailure} (W-05/growth-structural-closure)";
            return false;
        }
        for (int e = before; e < edits.Count; e++)
        {
            AddUnique(footprint, new LockResource(edits[e].Page, edits[e].Role switch
            {
                PageRole.Map => LockPurpose.Map,
                PageRole.Catalog => LockPurpose.TableDef,
                _ => LockPurpose.IndexLeaf,
            }));
        }
        failure = null;
        return true;
    }

    private bool DeleteIndexEntryForUpdate(
        IndexCheck index,
        RowId root,
        NativeValue[] stored,
        PrivateOverlay? seen,
        ref List<uint>? releasedAtClose,
        List<PageEdit> edits,
        List<LockResource> footprint,
        out string? failure)
    {
        PhysicalIndex physical = index.Physical;
        byte[]? oldKey = Key(index, stored, out string? keyFailure);
        if (oldKey is null)
        {
            failure = $"{index.Logical.Name}: {keyFailure}";
            return false;
        }
        byte[] oldEntry = EncodeEntry(oldKey, root);
        var navigator = new IndexNavigator(Seen(seen), _d, physical, _table.FirstPage);
        IndexPosition? found = navigator.FindEntry(oldKey, root);
        if (found is not { } target)
        {
            failure = $"{index.Logical.Name}: the entry of row {root} is not under its stored key{(navigator.LastFailure is { } f ? ": " + f.Predicate : "")}";
            return false;
        }
        using PinLeaseResult leafPin = Seen(seen).PinLease(target.Leaf);
        if (!leafPin.Succeeded)
        {
            failure = $"{index.Logical.Name}: leaf {target.Leaf} could not be pinned";
            return false;
        }
        if (!IndexEntryDelete.TryAnalyzeLeafDelete(leafPin.Bytes, oldEntry, _d, out int leafEntryCount, out IndexEntryDelete.DeleteValidationKind delFailKind, out string? leafFailure))
        {
            failure = delFailKind switch
            {
                IndexEntryDelete.DeleteValidationKind.Structural => $"{index.Logical.Name}: page {target.Leaf}: {leafFailure ?? "not an index leaf"}",
                IndexEntryDelete.DeleteValidationKind.MissingEntry => $"{index.Logical.Name}: leaf {target.Leaf} does not hold the row's stored entry",
                _ => $"{index.Logical.Name}: leaf {target.Leaf}: {leafFailure}",
            };
            return false;
        }
        if (target.Leaf != physical.RootPage && leafEntryCount <= 1)
        {
            if (IndexPages.Decode(leafPin.Bytes, _d, out string? decodeFailure) is not { } leaf || !leaf.IsLeaf)
            {
                failure = $"{index.Logical.Name}: page {target.Leaf}: {decodeFailure ?? "not an index leaf"}";
                return false;
            }
            int before = edits.Count;
            releasedAtClose ??= [];
            int beforeReleased = releasedAtClose.Count;
            if (!UnlinkEmptyIndexLeaf(physical, target.Leaf, leaf, seen, edits, releasedAtCloseList: releasedAtClose, out string? unlinkFailure, hintEntry: oldEntry))
            {
                failure = $"{index.Logical.Name}: {unlinkFailure}";
                return false;
            }
            for (int ei = before; ei < edits.Count; ei++)
            {
                PageEdit pe = edits[ei];
                AddUnique(footprint, new LockResource(pe.Page, pe.Role == PageRole.Map ? LockPurpose.Map : LockPurpose.IndexLeaf));
            }
            for (int ri = beforeReleased; ri < releasedAtClose.Count; ri++)
            {
                AddUnique(footprint, new LockResource(releasedAtClose[ri], LockPurpose.IndexLeaf));
            }
            AddUnique(footprint, new LockResource(target.Leaf, LockPurpose.IndexLeaf));
            failure = null;
            return true;
        }
        edits.Add(new PageEdit(target.Leaf, new IndexEntryDelete(oldEntry, _d), PageRole.Index));
        AddUnique(footprint, new LockResource(target.Leaf, LockPurpose.IndexLeaf));
        failure = null;
        return true;
    }

    /// <summary>
    /// The old and new complete entries of one tree for the row (key, then the root's big-endian page and slot), and the
    /// position of the old one; null when the key is unchanged, or with the failure.
    /// </summary>
    private IndexPosition? Entry(IndexCheck index, RowId root, NativeValue[] stored, IReadOnlyList<NativeValue> values, PrivateOverlay? seen, out byte[]? oldEntry, out byte[]? newEntry, out string? failure)
    {
        oldEntry = newEntry = null;
        failure = null;
        byte[]? oldKey = Key(index, stored, out failure);
        byte[]? newKey = oldKey is null ? null : Key(index, values, out failure);
        if (oldKey is null || newKey is null)
        {
            failure = $"{index.Logical.Name}: {failure}";
            return null;
        }
        if (oldKey.AsSpan().SequenceEqual(newKey))
        {
            return null;
        }
        oldEntry = EncodeEntry(oldKey, root);
        newEntry = EncodeEntry(newKey, root);
        var navigator = new IndexNavigator(Seen(seen), _d, index.Physical, _table.FirstPage);
        if (navigator.FindEntry(oldKey, root) is { } hit)
        {
            return hit;
        }
        failure = $"{index.Logical.Name}: the entry of row {root} is not under its stored key{(navigator.LastFailure is { } f ? ": " + f.Predicate : "")}";
        return null;
    }

    /// <summary>The stored key of one tree for a row's values (II-05 §§4–6: each field's contribution, then the long-key finish).</summary>
    private byte[]? Key(IndexCheck index, IReadOnlyList<NativeValue> values, out string? failure) =>
        IndexEntryInsert.EncodeKey(
            index.Columns,
            index.Physical.Columns,
            values,
            out failure,
            valuesByColumnOrdinal: true,
            allowCatalogUnsupportedSentinel: allowCatalogUnsupportedSentinel);

    private byte[]? Entry(IndexCheck index, IReadOnlyList<NativeValue> values, RowId root, out string? failure) =>
        IndexEntryInsert.EncodeEntryDirect(
            index.Columns,
            index.Physical.Columns,
            values,
            root,
            out failure,
            valuesByColumnOrdinal: true,
            allowCatalogUnsupportedSentinel: allowCatalogUnsupportedSentinel);

    /// <summary>
    /// Whether the replacement stays inside its leaf (null) or why not: on a leaf that is not the root, the new entry must
    /// have an entry of the leaf on each side, so neither the leaf's last key (its parent's fence) nor its first changes,
    /// and the rebuilt leaf must keep its prefix and fit.
    /// </summary>
    private string? Replacement(PhysicalIndex physical, IndexPosition at, byte[] oldEntry, byte[] newEntry, PrivateOverlay? seen)
    {
        using PinLeaseResult pin = Seen(seen).PinLease(at.Leaf);
        if (!pin.Succeeded)
        {
            return $"leaf {at.Leaf} could not be pinned";
        }
        if (IndexPages.Decode(pin.Bytes, _d, out string? failure) is not { } leaf)
        {
            return $"leaf {at.Leaf}: {failure}";
        }
        byte[][] entries = IndexPages.Entries(leaf);
        int ordinal = Array.FindIndex(entries, e => e.AsSpan().SequenceEqual(oldEntry));
        if (ordinal < 0)
        {
            return $"leaf {at.Leaf} does not hold the row's stored entry";
        }
        if (physical.RootPage != at.Leaf)
        {
            int remainingBefore = entries.Count(e => IndexKeys.Compare(e, newEntry) < 0 && !e.AsSpan().SequenceEqual(oldEntry));
            int remaining = entries.Length - 1;
            if (ordinal == entries.Length - 1 || remainingBefore == 0 || remainingBefore == remaining)
            {
                return $"the new entry leaves leaf {at.Leaf}'s interior: its fence or neighbour leaf changes (W-05/growth-structural-closure)";
            }
        }
        byte[] copy = pin.Bytes.ToArray();
        return IndexEntryReplacement.TryApply(copy, oldEntry, newEntry, _d, out failure) ? null : $"leaf {at.Leaf}: {failure} (ACE's prefix rule is not known; W-05/growth-structural-closure)";
    }

    /// <summary>
    /// The variable-width Edit of an ordinary row (W-05/growth-structural-closure; II-04 §§2, 4.2, 7, 8; R-FMT-2
    /// "LV form selection and Overflow / deletion", <c>evidence/r-q19-growth-open/lv-op-*</c>,
    /// <c>evidence/r-q22-lv-open/lv-inline-*</c>, <c>lv-free-timing-*</c>): the whole row is encoded again by the one
    /// <see cref="RowEncoder"/>, each unchanged field from its stored bytes (a long-value definition and its opaque
    /// stamp word are kept as they are, II-04 §7.1) and each changed field from its new value, and replaces the slot's
    /// body in place when the page has room, a shorter body too (<see cref="DataPages.TryReplaceRow"/>); a row that no
    /// longer fits its page overflows (<see cref="OverflowedRow"/>) unless it is replacing a stored long value (Open).
    /// When replacing a stored long value, the new value is placed before the old long value is removed so LVAL pages
    /// and newly allocated chain pages match <c>lv-op-single-larger</c>, <c>lv-op-single-smaller</c>,
    /// <c>lv-op-chain-larger</c>, <c>lv-op-chain-smaller</c>, <c>lv-op-chain-to-single</c>, <c>lv-op-chain-null</c>, and
    /// <c>lv-free-timing-update-chain-*</c> byte for byte. When the UPDATE frees a chained long value, the old chain's
    /// pages are cleared from the LV owned map and marked free in page 1 immediately during the statement, and the
    /// session's 4-byte (32-page) page-1 allocation extent is reserved during the statement and its unused tail is
    /// returned in <paramref name="releasedAtClose"/> for Database.Close (<see cref="PageAllocator.TryReserveExtent"/>).
    /// A changed &lt;= 64-byte long value spills to a single LVAL row when inlining it would make the row exceed 4,060
    /// Refused by name: an overflow row, a row recorded before a column was added (row growth past C), freeing a chained
    /// long value through recordset Edit/Update (outside a SQL statement; R-FMT-2 Open, r-fmt-2b/mm-many-pages-* hashes
    /// differ from SQL UPDATE), inside an explicit transaction (BeginTrans), after an earlier allocation/free/reservation
    /// in the same session or statement, for a Long Binary (OLE) column, in a multi-LV-column UPDATE, replacing a chained
    /// long value by an inline (&lt;= 64-byte) value or by a single-row value that allocates a new LVAL page, spilling an
    /// unchanged inline long value or choosing spill order across two or more &lt;= 64-byte long-value columns, and
    /// replacing a stored long value when the rewritten row overflows its data page.
    /// </summary>
    private List<PageEdit>? RewrittenRow(RowView row, RowEnvelope envelope, IReadOnlyList<NativeValue> values, NativeValue[] stored, PageAllocator allocator, PrivateOverlay? seen, bool inStatement, bool inExplicitTransaction, bool hasPriorGlobalMapActivity, bool hasUnpublishedGlobalMapActivity, ref List<uint>? releasedAtClose, out ChainExtentReserveCapture? chainExtentCapture, out string? failure)
    {
        failure = null;
        chainExtentCapture = null;
        List<PageEdit> longValueEdits = [];
        List<(ColumnDescriptor Column, byte[] StoredField)> oldLongValues = [];
        List<(int ColumnIndex, ColumnDescriptor Column, PreparedLongValue LongValue)> newLongValues = [];
        List<int> inlineCandidates = [];
        HashSet<uint> clearedFreeLvalPages = [];
        int oldChainCount = 0;
        int oldChainColIndex = -1;
        HashSet<int>? oldChainColIndices = null;
        if (row.Data != row.Root)
        {
            failure = $"row {row.Root} is an overflow row: rewriting its target is not written (W-05/growth-structural-closure)";
            return null;
        }
        if (envelope.ColumnCount > _table.MaxColumns)
        {
            failure = $"row {row.Root} records {envelope.ColumnCount} of {_table.MaxColumns} columns: shrinking a row past C is not recorded";
            return null;
        }
        IReadOnlyList<ColumnDescriptor> columns = _table.Columns;
        bool hasUnchangedInlineLongValue = false;
        ReadOnlySpan<byte> body = row.Body;
        int knownFixedEnd = _table.KnownFixedEnd(envelope.ColumnCount, _d);
        var fields = new EncodedField[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDescriptor c = columns[i];
            NativeValue v = values[i];
            if (c.PhysicalNumber >= envelope.ColumnCount && NativeValue.SameStored(stored[i], v))
            {
                fields[i] = c.IsMaskBoolean ? EncodedField.OfBoolean(false) : EncodedField.Null;
                continue;
            }
            if (NativeValue.SameStored(stored[i], v))
            {
                FieldRead read = envelope.ReadField(c, knownFixedEnd);
                if (read.Outcome == FieldOutcome.Malformed)
                {
                    failure = $"field {c.Name} of row {row.Root}: {read.Failure}";
                    return null;
                }
                if (read.Outcome == FieldOutcome.Null)
                {
                    if (c.IsFixed && !c.IsMaskBoolean)
                    {
                        if (!TryPreservedFixedNull(c, body, out EncodedField preserved, out failure))
                        {
                            failure = $"field {c.Name} of row {row.Root}: {failure}";
                            return null;
                        }
                        fields[i] = preserved;
                    }
                    else
                    {
                        fields[i] = EncodedField.Null;
                    }
                }
                else if (read.Outcome == FieldOutcome.Boolean)
                {
                    fields[i] = EncodedField.OfBoolean(read.Value);
                }
                else
                {
                    fields[i] = EncodedField.OfBytes(body[read.Start..read.End].ToArray());
                }
                if (c.UsesLongValueStorage && read.Outcome == FieldOutcome.Bytes
                    && LongValuePlan.Inspect(body[read.Start..read.End], out _) is { Form: LongValueForm.Inline })
                {
                    hasUnchangedInlineLongValue = true;
                }
                continue;
            }
            if (c.UsesLongValueStorage && stored[i].Kind != NativeKind.Null)
            {
                FieldRead oldRead = envelope.ReadField(c, knownFixedEnd);
                if (oldRead.Outcome != FieldOutcome.Bytes)
                {
                    failure = $"field {c.Name} of row {row.Root}: {oldRead.Failure ?? $"unexpected stored long-value outcome {oldRead.Outcome}"}";
                    return null;
                }
                byte[] oldBytes = body[oldRead.Start..oldRead.End].ToArray();
                if (LongValuePlan.Inspect(oldBytes, out failure) is not { } oldPlan)
                {
                    failure = $"field {c.Name} of row {row.Root}: {failure}";
                    return null;
                }
                if (oldPlan.Form == LongValueForm.Chain)
                {
                    if (c.TypeCode is not (NativeTypes.Memo or NativeTypes.Ole) && !IsCalculatedMemo(c))
                    {
                        failure = $"field {c.Name} of row {row.Root}: freeing a chained long value on column type 0x{c.TypeCode:X2} is not recorded";
                        return null;
                    }
                    if (inExplicitTransaction)
                    {
                        failure = $"field {c.Name} of row {row.Root}: freeing a chained long value inside an explicit transaction (BeginTrans) is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                        return null;
                    }
                    if (inStatement && hasUnpublishedGlobalMapActivity)
                    {
                        failure = $"field {c.Name} of row {row.Root}: freeing a chained long value after an earlier allocation, free, or page-1 reservation in the same session or statement is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                        return null;
                    }
                    oldChainCount++;
                    oldChainColIndex = i;
                    (oldChainColIndices ??= []).Add(i);
                }
                oldLongValues.Add((c, oldBytes));
            }
            if (ScalarCodecs.IsCalculated(c, _d.Payload) && !IsCalculatedMemo(c))
            {
                if (c.IsFixed)
                {
                    failure = $"field {c.Name}: fixed calculated-column rewrite is not written";
                    return null;
                }
                if (!FieldEncoder.TryEncodeCalculated(v, c, _d, out fields[i], out failure))
                {
                    failure = $"field {c.Name}: {failure}";
                    return null;
                }
            }
            else if (c.IsMaskBoolean)
            {
                fields[i] = EncodedField.OfBoolean(v.Boolean);
            }
            else if (v.Kind == NativeKind.Null && !IsCalculatedMemo(c))
            {
                if (c.IsFixed)
                {
                    // R-FMT-2 r-q36 (nullfix-*): a fixed field set to Null clears its mask bit and keeps its old
                    // fixed-area bytes in every rewrite (grow, shrink, overflow move).
                    if (!TryPreservedFixedNull(c, body, out EncodedField preserved, out failure))
                    {
                        failure = $"field {c.Name} of row {row.Root}: {failure}";
                        return null;
                    }
                    fields[i] = preserved;
                }
                else
                {
                    fields[i] = EncodedField.Null;
                }
            }
            else if (c.IsFixed)
            {
                byte[] bytes = new byte[NativeTypes.FixedWidth(c.TypeCode) ?? c.Length];
                if (!FieldEncoder.TryEncodeFixed(v, c, _d, bytes, out failure))
                {
                    failure = $"field {c.Name}: {failure}";
                    return null;
                }
                fields[i] = EncodedField.OfBytes(bytes);
            }
            else if (c.UsesLongValueStorage)
            {
                if (PrepareLongValuePayload(c, v, seen, out failure) is not { } prepared)
                {
                    failure = $"field {c.Name}: {failure}";
                    return null;
                }
                int lvIndex = newLongValues.Count;
                newLongValues.Add((i, c, prepared));
                if (prepared.IsInlineCandidate)
                {
                    inlineCandidates.Add(lvIndex);
                    fields[i] = EncodedField.OfBytes(LongValuePlan.EncodeInline(prepared.Payload));
                }
                else
                {
                    fields[i] = EncodedField.OfBytes(new byte[LongValuePlan.DefinitionBytes]);
                }
            }
            else
            {
                if (!FieldEncoder.TryEncodeVariable(v, c, _d, out byte[]? bytes, out failure))
                {
                    failure = $"field {c.Name}: {failure}";
                    return null;
                }
                fields[i] = EncodedField.OfBytes(bytes!);
            }
        }
        int spilledInlineIndex = -1;
        if ((inlineCandidates.Count > 0 || hasUnchangedInlineLongValue)
            && MeasureEncodedRowBytes(fields) is { } tentativeBytes
            && tentativeBytes > RowEncoder.MaxOrdinaryRowBytes)
        {
            if (hasUnchangedInlineLongValue)
            {
                failure = $"row {row.Root}: the {tentativeBytes}-byte rewritten row exceeds {RowEncoder.MaxOrdinaryRowBytes} bytes while an unchanged inline long value is present: whether UPDATE spills an unchanged inline long value is not recorded (R-FMT-2 LV form selection Open)";
                return null;
            }
            if (inlineCandidates.Count > 1)
            {
                failure = $"row {row.Root}: the {tentativeBytes}-byte rewritten row with {inlineCandidates.Count} <= {LongValuePlan.InlinePayloadMax}-byte long-value columns exceeds {RowEncoder.MaxOrdinaryRowBytes} bytes: spill order when two or more inline-sized long-value columns push the row past {RowEncoder.MaxOrdinaryRowBytes} bytes is not recorded (R-FMT-2 LV form selection Open)";
                return null;
            }
            spilledInlineIndex = inlineCandidates[0];
        }
        if (oldChainCount > 0)
        {
            // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1
            // hla0->hla1, hla2->hla3, hlm0->hlm1, hlm2->hlm3): updating multiple LV columns (M and B) in one UPDATE
            // is recorded when every replaced LV column frees a chain and every newly written LV column is one of those
            // chain columns; mixed chain+single or cross-column chain-free + fresh-column LV write stays refused by name.
            if (oldLongValues.Count > oldChainCount
                || newLongValues.Any(n => oldChainColIndices is null || !oldChainColIndices.Contains(n.ColumnIndex)))
            {
                failure = $"row {row.Root}: updating multiple long-value columns in one UPDATE that frees a chained long value is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                return null;
            }
            if (inStatement)
            {
                for (int lvIndex = 0; lvIndex < newLongValues.Count; lvIndex++)
                {
                    (int _, ColumnDescriptor newCol, PreparedLongValue prepared) = newLongValues[lvIndex];
                    if (prepared.IsInlineCandidate && lvIndex != spilledInlineIndex)
                    {
                        failure = $"field {newCol.Name} of row {row.Root}: replacing a chained long value by an inline (<= {LongValuePlan.InlinePayloadMax}-byte) long value on UPDATE is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                        return null;
                    }
                }
                bool isChainReplacement = oldChainCount == 1
                    && newLongValues.Count == 1
                    && !newLongValues[0].LongValue.IsInlineCandidate
                    && ExternalLongValuePayload(newLongValues[0].Column, newLongValues[0].LongValue, spilled: false).Length > LongValuePlan.SingleRowPayloadMax;
                if (allocator.HadSessionReservedPages)
                {
                    // evidence/r-enc-link/update-pwd-accdb (a5b498d7f4.a1) & evidence/r-enc-link/update-pwd-mdb
                    // (7675cf8363.a1) calls 48-50: subsequent chain-to-chain SQL UPDATEs in a session that already
                    // holds a reusable 32-page page-1 reservation consume from the reserved extent and free the old
                    // chain immediately; chain-to-single or chain-to-null under an active reservation stay refused.
                    if (!isChainReplacement)
                    {
                        failure = $"field {columns[oldChainColIndex].Name} of row {row.Root}: freeing a chained long value without replacing it by a new chain after an earlier allocation, free, or page-1 reservation in the same session is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                        return null;
                    }
                }
                else if (hasPriorGlobalMapActivity)
                {
                    // evidence/r-q114-engine-edges/global-map-multiblock-promotion-accdb (d1e84b9e43.a1 calls 14..17):
                    // in an ACCDB session with prior global-map activity, single-column Memo chain-to-chain SQL UPDATE
                    // allocates the new chain and frees the old chain immediately; non-chain replacements, non-Memo
                    // columns, and Jet 4 MDB stay refused by name.
                    bool admittedAccdbMemoChainReplacement = isChainReplacement
                        && IsAccdb(seen)
                        && columns[oldChainColIndex].TypeCode == NativeTypes.Memo
                        && !ScalarCodecs.IsCalculated(columns[oldChainColIndex], _d.Payload);
                    if (!admittedAccdbMemoChainReplacement)
                    {
                        failure = $"field {columns[oldChainColIndex].Name} of row {row.Root}: freeing a chained long value after an earlier allocation, free, or page-1 reservation in the same session or statement is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                        return null;
                    }
                }
            }
        }
        uint firstFreeBefore = 0;
        byte[]? globalMapBefore = null;
        ulong extentBefore = ExtentOf(seen);
        bool captureChainExtent = oldChainCount > 0 && inStatement && !allocator.HadSessionReservedPages && !hasPriorGlobalMapActivity;
        if (captureChainExtent && !allocator.TryCaptureGlobalFreeMap(seen, out firstFreeBefore, out globalMapBefore, out failure, allowFreeInsideExtent: true))
        {
            failure = $"row {row.Root}: {failure}";
            return null;
        }
        // Place the new long value before removing any old long value (evidence/r-fmt-2b/mm-null-to-1page,
        // evidence/r-q19-growth-open/lv-op-single-larger, lv-op-single-smaller, lv-op-chain-larger, lv-op-chain-smaller,
        // lv-op-chain-to-single; evidence/r-q22-lv-open/lv-free-timing-update-chain-*;
        // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb f242ae3412.a1).
        HashSet<int>? newChainPhysicalCols = null;
        for (int lvIndex = 0; lvIndex < newLongValues.Count; lvIndex++)
        {
            (int colIndex, ColumnDescriptor c, PreparedLongValue prepared) = newLongValues[lvIndex];
            if (prepared.IsInlineCandidate && lvIndex != spilledInlineIndex)
            {
                continue;
            }
            bool spilled = lvIndex == spilledInlineIndex;
            ReadOnlySpan<byte> externalPayload = ExternalLongValuePayload(c, in prepared, spilled);
            if (externalPayload.Length > LongValuePlan.SingleRowPayloadMax)
            {
                (newChainPhysicalCols ??= []).Add(c.PhysicalNumber);
            }
            int allocatedBefore = allocator.AllocatedCount;
            bool hadExistingFreeLvalBefore = oldChainCount > 0
                && inStatement
                && externalPayload.Length <= LongValuePlan.SingleRowPayloadMax
                && _table.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == c.PhysicalNumber) is { } lvMapsBefore
                && UsageMaps.Pages(Seen(seen), _d, UsageMapRelocator.ResolveEffectiveMapLocator(_table, lvMapsBefore.FreeMap, _cache, _d, seen, longValueEdits), ExtentOf(seen), out _) is { Count: > 0 };
            if (PlaceExternalLongValue(c, externalPayload, allocator, seen, longValueEdits, out failure, clearedFreeLvalPages, spilled) is not { } reference)
            {
                failure = $"field {c.Name}: {failure}";
                return null;
            }
            // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1
            // hla0->hla1, hlm0->hlm1): allocating the table's first single-row LVAL page when its LV FreeMap is empty
            // during a chain-freeing SQL UPDATE is recorded; spilling past an existing LV free page to allocate a new
            // LVAL page remains refused by name.
            if (hadExistingFreeLvalBefore && allocator.AllocatedCount > allocatedBefore)
            {
                failure = $"field {c.Name} of row {row.Root}: replacing a chained long value by a single-row long value that allocates a new LVAL page is not recorded (only landing on an existing LV free page is recorded: evidence/r-q22-lv-open/lv-free-timing-update-chain-to-single; allocating into an empty LV free map is recorded: evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb)";
                return null;
            }
            fields[colIndex] = EncodedField.OfBytes(reference);
        }
        if (!RowEncoder.TryEncode(_table, fields, _d, out byte[]? rowBytes, out failure, allowDroppedColumns: true))
        {
            failure = $"row {row.Root}: {failure}";
            return null;
        }
        using PinLeaseResult pin = Seen(seen).PinLease(row.Root.Page);
        if (!pin.Succeeded)
        {
            failure = $"data page {row.Root.Page} could not be pinned";
            return null;
        }
        byte[] copy = pin.Bytes.ToArray();
        int growth = rowBytes!.Length - row.Slot.Length;
        bool overflows = growth > (int)_d.DataPage.FreeCount.Read(copy);
        if (overflows && oldLongValues.Count > 0)
        {
            failure = $"row {row.Root}: replacing a stored long value that overflows its data page is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
            return null;
        }
        if (captureChainExtent && firstFreeBefore < extentBefore && allocator.AllocatedCount > 0)
        {
            failure = $"row {row.Root}: allocating {allocator.AllocatedCount} page(s) during a chain-freeing SQL UPDATE while interior free page {firstFreeBefore} exists (< extent {extentBefore}) is not recorded (evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb records 0-allocation chain-freeing over interior free pages only)";
            return null;
        }
        foreach ((ColumnDescriptor oldColumn, byte[] oldField) in oldLongValues)
        {
            releasedAtClose ??= [];
            bool replacedByChain = newChainPhysicalCols is not null && newChainPhysicalCols.Contains(oldColumn.PhysicalNumber);
            if (!RemoveLongValue(oldColumn, oldField, allocator, seen, longValueEdits, clearedFreeLvalPages, out failure, releasedAtClose: releasedAtClose, allowEmptyUpdateSingleLvalReleaseAtClose: inStatement && !inExplicitTransaction && replacedByChain, allowChainedOleFree: true, allowMdbFullMemoFreeMapReturn: inStatement && replacedByChain))
            {
                failure = $"field {oldColumn.Name} of row {row.Root}: {failure}";
                return null;
            }
        }
        // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1 hla2->hla3, hlm2->hlm3):
        // when a 0-allocation chain-freeing UPDATE runs over interior free pages (firstFreeBefore < extentBefore),
        // freeing the old chains writes only page 1/map/data without taking a past-extent reservation block.
        if (captureChainExtent && firstFreeBefore >= extentBefore)
        {
            chainExtentCapture = new ChainExtentReserveCapture(firstFreeBefore, globalMapBefore!);
        }
        if (overflows)
        {
            return OverflowedRow(row.Root, rowBytes, copy, allocator, seen, longValueEdits, out failure);
        }
        if (!DataPages.TryReplaceRow(copy, row.Root.Row, rowBytes, _d, out failure))
        {
            failure = $"row {row.Root}: {failure} (W-05/growth-structural-closure)";
            return null;
        }
        return [.. longValueEdits, new PageEdit(row.Root.Page, new DataPageReplaceRowDelta(row.Root.Row, rowBytes, _d), PageRole.Data)];
    }

    /// <summary>
    /// A row that no longer fits its page (II-04 §8, W-05/growth-structural-closure; R-FMT-2 "Overflow / deletion, Map
    /// ownership and growth", evidence/r-q16-overflow): the whole grown row goes where <see cref="PlaceRow"/> puts it, as
    /// a slot marked an overflow target, and the root keeps its page and slot as a 4-byte locator of it
    /// (<see cref="DataPages.TryMakeOverflowRoot"/>). Every r-q16 question's kept pages and r-fmt-2b's pg-grow after-hashes
    /// are reproduced (AceImageHashTests). Recorded for DAO Database.Execute UPDATE; an Edit/Update reaches the same
    /// compiler.
    /// </summary>
    private List<PageEdit>? OverflowedRow(RowId root, byte[] rowBytes, byte[] rootPage, PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> edits, out string? failure)
    {
        RowLocator effectiveFree = UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.FreeMap, _cache, _d, seen, edits);
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(Seen(seen), _d, effectiveFree, ExtentOf(seen), out TraversalFailure? freeFailure);
        if (freePages is null)
        {
            failure = $"FreeMap cannot be read: {freeFailure?.Predicate}";
            return null;
        }
        if (PlaceRow(rowBytes, freePages, overflowTarget: true, allocator, seen, edits, out failure) is not { } target)
        {
            failure = $"row {root} grows past its page: {failure}";
            return null;
        }
        if (!DataPages.TryMakeOverflowRoot(rootPage, root.Row, target, _d, out failure))
        {
            failure = $"row {root}: {failure}";
            return null;
        }
        edits.Add(new PageEdit(root.Page, new OverflowRootDelta(root.Row, target, _d), PageRole.Data));
        return edits;
    }

    /// <summary>
    /// Monotonically synced page-image and relocated-map-locator cache over a growing <c>pendingEdits</c> list
    /// (Wave 6: FMT-07; Wave 6 × D-LARGE-5 M8), keeping chained LVAL writes O(K) instead of O(K^2).
    /// </summary>
    private sealed class EffectivePageCache
    {
        public readonly Dictionary<uint, byte[]> Pages = [];
        public readonly Dictionary<RowLocator, RowLocator> MapLocators = [];
        public int SyncedCount;

        public void Sync(IReadOnlyList<PageEdit>? pendingEdits)
        {
            if (pendingEdits is null)
            {
                return;
            }
            if (pendingEdits.Count < SyncedCount)
            {
                Pages.Clear();
                MapLocators.Clear();
                SyncedCount = 0;
            }
            for (int i = SyncedCount; i < pendingEdits.Count; i++)
            {
                PageEdit e = pendingEdits[i];
                if (e.Role == PageRole.Catalog)
                {
                    MapLocators.Clear();
                }
                if (Pages.TryGetValue(e.Page, out byte[]? img))
                {
                    if (e.Delta is WholePage whole)
                    {
                        Pages[e.Page] = whole.Bytes.ToArray();
                    }
                    else
                    {
                        e.Delta.Apply(img);
                    }
                }
            }
            SyncedCount = pendingEdits.Count;
        }
    }

    private byte[]? ReadEffectivePage(uint page, PrivateOverlay? seen, IReadOnlyList<PageEdit>? pendingEdits, EffectivePageCache? cache = null)
    {
        if (cache is not null)
        {
            cache.Sync(pendingEdits);
            if (cache.Pages.TryGetValue(page, out byte[]? cached))
            {
                return cached;
            }
        }
        byte[]? bytes = null;
        if (pendingEdits is not null)
        {
            for (int i = 0; i < pendingEdits.Count; i++)
            {
                PageEdit e = pendingEdits[i];
                if (e.Page != page)
                {
                    continue;
                }
                if (e.Delta is WholePage whole)
                {
                    bytes = whole.Bytes.ToArray();
                    continue;
                }
                if (bytes is null)
                {
                    using PinLeaseResult pin = Seen(seen).PinLease(page);
                    if (!pin.Succeeded)
                    {
                        return null;
                    }
                    bytes = pin.Bytes.ToArray();
                }
                e.Delta.Apply(bytes);
            }
        }
        if (bytes is null)
        {
            using PinLeaseResult basePin = Seen(seen).PinLease(page);
            bytes = basePin.Succeeded ? basePin.Bytes.ToArray() : null;
        }
        if (bytes is not null && cache is not null)
        {
            cache.Pages[page] = bytes;
        }
        return bytes;
    }

    /// <summary>
    /// Set or clear <paramref name="page"/>'s membership bit in the usage map at <paramref name="map"/> (II-04 §9.1–9.2),
    /// emitting a single <see cref="BitDelta"/> when it fits in the existing inline or <c>0x05</c> bitmap page, rebasing
    /// the inline window when all members fit in 512 pages, or promoting/extending to <c>0x01</c> + <c>0x05</c> bitmap
    /// pages via <paramref name="allocator"/> when pages span beyond 512.
    /// </summary>
    private CompiledChange NotWrittenOrSizeLimit(PageAllocator? allocator, string detail) =>
        allocator is { HitDatabaseSizeLimit: true }
            ? new CompiledChange(null, detail, new MutationError(MutationError.DatabaseSizeLimit, MutationErrorSource.Database))
            : NotWritten(detail);

    private bool TryApplyMapBit(
        RowLocator map,
        uint page,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        PageAllocator? allocator,
        out string? failure,
        bool member = true,
        EffectivePageCache? effectiveCache = null)
    {
        if (effectiveCache is not null)
        {
            effectiveCache.Sync(edits);
            if (!effectiveCache.MapLocators.TryGetValue(map, out RowLocator resolvedMap))
            {
                resolvedMap = UsageMapRelocator.ResolveEffectiveMapLocator(_table, map, _cache, _d, seen, edits);
                effectiveCache.MapLocators[map] = resolvedMap;
            }
            map = resolvedMap;
        }
        else
        {
            map = UsageMapRelocator.ResolveEffectiveMapLocator(_table, map, _cache, _d, seen, edits);
        }
        byte[]? mapBytes = ReadEffectivePage(map.Page, seen, edits, effectiveCache);
        if (mapBytes is null)
        {
            failure = $"map page {map.Page} could not be pinned";
            return false;
        }
        if (DataPages.CheckedSlot(mapBytes, map.Row, _d, out failure) is not { } slotView)
        {
            return false;
        }
        MapDeclaration? decl = MapDeclaration.Decode(mapBytes.AsSpan(slotView.Start, slotView.Length), _d, out failure);
        if (decl is null)
        {
            return false;
        }
        if (decl.IsInline)
        {
            int bitCapacity = decl.InlineBitmap.Length * 8;
            if (page >= decl.InlineBase && page - decl.InlineBase < (uint)bitCapacity)
            {
                if (!MapPages.TryInlineBit(mapBytes, map.Row, page, _d, out int offset, out byte mask, out failure))
                {
                    return false;
                }
                if (((mapBytes[offset] & mask) != 0) == member)
                {
                    failure = $"page {page} is {(member ? "already" : "not")} a member of the map at {map}";
                    return false;
                }
                edits.Add(new PageEdit(map.Page, member ? new BitDelta(offset, mask, 0) : new BitDelta(offset, 0, mask), PageRole.Map));
                failure = null;
                return true;
            }
            if (!member)
            {
                failure = $"page {page} is not a member of the map at {map}";
                return false;
            }
            List<uint> members = [];
            for (int b = 0; b < bitCapacity; b++)
            {
                if ((decl.InlineBitmap[b / 8] & (1 << (b % 8))) != 0)
                {
                    members.Add(decl.InlineBase + (uint)b);
                }
            }
            members.Add(page);
            members.Sort();
            uint minPage = members[0];
            uint maxPage = members[^1];
            uint rebased = minPage & ~7u;
            if (maxPage - rebased < (uint)bitCapacity)
            {
                byte[] rebasedDecl = MapDeclaration.EncodeInline(rebased, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(members), _d, decl.InlineBitmap.Length);
                if (!DataPages.TryReplaceRow(mapBytes.ToArray(), map.Row, rebasedDecl, _d, out failure))
                {
                    return false;
                }
                edits.Add(new PageEdit(map.Page, new DataPageReplaceRowDelta(map.Row, rebasedDecl, _d), PageRole.Map));
                failure = null;
                return true;
            }
            if (allocator is null)
            {
                failure = $"promoting map {map} to reference form requires a page allocator";
                return false;
            }
            return TryPromoteObjectMapToReference(map, mapBytes, members, seen, edits, allocator, out failure);
        }

        long perBitmap = (long)(_d.PageSize - _d.Map.BitmapPageBodyOffset) * 8;
        int block = (int)(page / perBitmap);
        long within = page % perBitmap;
        int bmpOffset = _d.Map.BitmapPageBodyOffset + (int)(within / 8);
        byte bmpMask = (byte)(1 << (int)(within % 8));
        if (block < decl.BitmapPages.Count && decl.BitmapPages[block] != 0)
        {
            uint bmpPage = decl.BitmapPages[block];
            byte[]? bmpBytes = ReadEffectivePage(bmpPage, seen, edits, effectiveCache);
            if (bmpBytes is null)
            {
                failure = $"bitmap page {bmpPage} could not be pinned";
                return false;
            }
            if (((bmpBytes[bmpOffset] & bmpMask) != 0) == member)
            {
                failure = $"page {page} is {(member ? "already" : "not")} a member of the map at {map}";
                return false;
            }
            edits.Add(new PageEdit(bmpPage, member ? new BitDelta(bmpOffset, bmpMask, 0) : new BitDelta(bmpOffset, 0, bmpMask), PageRole.Map));
            failure = null;
            return true;
        }
        if (!member)
        {
            failure = $"page {page} is not a member of the map at {map}";
            return false;
        }
        if (allocator is null)
        {
            failure = $"extending reference map {map} requires a page allocator";
            return false;
        }
        int pointerCount = Math.Max(Math.Max(LargeFileMode.StandardMaxReferenceMapPointers, decl.BitmapPages.Count), block + 1);
        if (pointerCount > allocator.MaxReferenceMapPointers)
        {
            allocator.MarkDatabaseSizeLimit();
            failure = $"extending reference map {map} to {pointerCount} pointers exceeds ceiling of {allocator.MaxReferenceMapPointers} pointers";
            return false;
        }
        byte[] refDecl = new byte[_d.Map.ReferencePointersOffset + (pointerCount * _d.Map.ReferencePointerBytes)];
        _d.Map.Type.Write(refDecl, 1);
        for (int b = 0; b < decl.BitmapPages.Count; b++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(_d.Map.ReferencePointersOffset + (b * 4), 4), decl.BitmapPages[b]);
        }
        // Dry-run replacement on map.Page before allocating a bitmap page; if full, dry-run D-LARGE-5 relocation.
        bool fitsInPlace = DataPages.TryReplaceRow(mapBytes.ToArray(), map.Row, refDecl, _d, out failure);
        if (!fitsInPlace)
        {
            if (!allocator.AllowsUsageMapRelocation)
            {
                return false;
            }
            if (!UsageMapRelocator.TryOpenEffectiveTableDefView(_table.FirstPage, _cache, _d, seen, edits, out TableDefSegmentView? tdefView, out failure)
                || tdefView is null
                || !TableDefUsageMapLocator.TryFindLocatorOffset(tdefView, map, _d, out _, out failure)
                || !DataPages.TryDeleteSlot(mapBytes.ToArray(), map.Row, _d, out failure))
            {
                return false;
            }
        }
        if (!AllocatePageList(allocator, seen, edits, out uint newBmpPage, out failure))
        {
            return false;
        }
        byte[] newBmpBytes = new byte[_d.PageSize];
        newBmpBytes[0] = 0x05;
        newBmpBytes[1] = 0x01;
        newBmpBytes[bmpOffset] |= bmpMask;
        edits.Add(new PageEdit(newBmpPage, new WholePage(newBmpBytes), PageRole.Map));

        BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(_d.Map.ReferencePointersOffset + (block * 4), 4), newBmpPage);
        if (fitsInPlace)
        {
            edits.Add(new PageEdit(map.Page, new DataPageReplaceRowDelta(map.Row, refDecl, _d), PageRole.Map));
            failure = null;
            return true;
        }
        return UsageMapRelocator.RelocateUsageMapIfNeeded(_table.FirstPage, map, refDecl, _cache, _d, allocator, seen, edits, out _, out _, out failure, allowRelocation: true);
    }

    private bool TryPromoteObjectMapToReference(
        RowLocator map,
        byte[] mapBytes,
        IReadOnlyList<uint> members,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        PageAllocator allocator,
        out string? failure)
    {
        MapRules m = _d.Map;
        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        var byBlock = new SortedDictionary<int, byte[]>();
        int maxBlock = 0;
        for (int i = 0; i < members.Count; i++)
        {
            uint p = members[i];
            int block = (int)(p / perBitmap);
            if (block > maxBlock)
            {
                maxBlock = block;
            }
            if (!byBlock.TryGetValue(block, out byte[]? bmpBytes))
            {
                bmpBytes = new byte[_d.PageSize];
                bmpBytes[0] = 0x05;
                bmpBytes[1] = 0x01;
                byBlock[block] = bmpBytes;
            }
            long within = p % perBitmap;
            bmpBytes[m.BitmapPageBodyOffset + (int)(within / 8)] |= (byte)(1 << (int)(within % 8));
        }
        int pointerCount = Math.Max(LargeFileMode.StandardMaxReferenceMapPointers, maxBlock + 1);
        if (pointerCount > allocator.MaxReferenceMapPointers)
        {
            allocator.MarkDatabaseSizeLimit();
            failure = $"promoting map {map} to {pointerCount} pointers exceeds ceiling of {allocator.MaxReferenceMapPointers} pointers";
            return false;
        }
        byte[] refDecl = new byte[m.ReferencePointersOffset + (pointerCount * m.ReferencePointerBytes)];
        m.Type.Write(refDecl, 1);
        // Dry-run replacement on map.Page before allocating bitmap pages; if full, dry-run D-LARGE-5 relocation.
        bool fitsInPlace = DataPages.TryReplaceRow(mapBytes.ToArray(), map.Row, refDecl, _d, out failure);
        if (!fitsInPlace)
        {
            if (!allocator.AllowsUsageMapRelocation)
            {
                return false;
            }
            if (!UsageMapRelocator.TryOpenEffectiveTableDefView(_table.FirstPage, _cache, _d, seen, edits, out TableDefSegmentView? tdefView, out failure)
                || tdefView is null
                || !TableDefUsageMapLocator.TryFindLocatorOffset(tdefView, map, _d, out _, out failure)
                || !DataPages.TryDeleteSlot(mapBytes.ToArray(), map.Row, _d, out failure))
            {
                return false;
            }
        }
        foreach ((int block, byte[] bmpBytes) in byBlock)
        {
            if (!AllocatePageList(allocator, seen, edits, out uint bmpPage, out failure))
            {
                return false;
            }
            edits.Add(new PageEdit(bmpPage, new WholePage(bmpBytes), PageRole.Map));
            BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(m.ReferencePointersOffset + (block * 4), 4), bmpPage);
        }
        if (fitsInPlace)
        {
            edits.Add(new PageEdit(map.Page, new DataPageReplaceRowDelta(map.Row, refDecl, _d), PageRole.Map));
            failure = null;
            return true;
        }
        return UsageMapRelocator.RelocateUsageMapIfNeeded(_table.FirstPage, map, refDecl, _cache, _d, allocator, seen, edits, out _, out _, out failure, allowRelocation: true);
    }

    /// <summary>The pages as <paramref name="seen"/> shows them: this Workspace's overlay over the committed images (task rf2n).</summary>
    private PageSource Seen(PrivateOverlay? seen) => new(_cache, seen);

    /// <summary>The file's extent as this writer sees it through <paramref name="seen"/>: the extent it was opened with, what published to the cache, or what earlier unpublished pages of <paramref name="seen"/> reached.</summary>
    private ulong ExtentOf(PrivateOverlay? seen) => PageAllocator.ExtentOf(_cache, _pageCount, seen);

    /// <summary>
    /// Where a row goes that its page cannot hold, an inserted one or the body of one that grew (II-04 §9.3 "Add row to
    /// owned page", "Allocate new owner page"; W-05/growth-structural-closure; R-FMT-2 "Overflow / deletion, Map ownership
    /// and growth"): the table's FreeMap is walked in ascending page order, each ordinary data page of the table without
    /// room for the row and its 2-byte slot (<see cref="DataPages.TryAppendRow"/>, 255 slots at most) leaves the FreeMap,
    /// and the first page with room takes the row as a new slot after any deleted ones, no other map changing. With none,
    /// the lowest free page of the global map, inside the file or at its end, from the one <see cref="PageAllocator"/>, is
    /// written whole as a data page of the table (<see cref="DataPages.Initialize"/>) holding the row as slot 0, and joins
    /// the owned map, and the FreeMap when more than 2,040 bytes stay free (<see cref="FreeMapJoinsAbove"/>). An overflow body's slot carries the deleted flag (<see cref="DataPages.MarkOverflowTarget"/>).
    /// Evidence: for a grown row, evidence/r-q16-overflow (room-last and room-middle land on 57 and 56 with the maps kept,
    /// noroom-middle-room-last clears 56 and lands on 57, grow-row2-plus-30 clears 57 and rewrites the freed page 122 with
    /// zero fill, lower-free takes 110 before 122, no-free appends 123); for an insert, r-q9-insert-landing (the first page
    /// with room, in a new slot), evidence/r-q7-index-prefix/long-split (pages 45, 46, 47, 50 and 51 filled in turn to 255
    /// rows, KeptPageReplayTests) and the final maps of r-fmt-2b/create-w-accdb (Pg owns 55 to 57, each with 58 bytes free,
    /// only 57 in its FreeMap; IxM's 71 and 72 at 255 rows, only 73; Nums owns 45, 46, 47, 50 and 51, only 51 in its
    /// FreeMap). That an insert clears the pages it passes over, as
    /// the grown row's walk does, is what those final maps show, not a recorded single step. A page of the FreeMap that
    /// is not an ordinary data page of the table is passed over and kept.
    /// </summary>
    /// <summary>
    /// Largest remaining free-byte count recorded as leaving the long-value free map (R-FMT-2 "LV form selection and
    /// Map ownership": <c>evidence/r-q19-growth-open/lv-fill-2000-1976</c> leaves at 0 free bytes;
    /// <c>evidence/r-q22-lv-open/lv-two-free-lower-looser</c> leaves at 78 free bytes;
    /// <c>lv-two-free-lower-looser-1400</c> leaves at 178 free bytes;
    /// <c>evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb</c> (<c>3ecc609562.a1</c>
    /// <c>after-mvf-qd</c> page 68 <c>0x00e4 = 228</c> free bytes; next 94-byte LVAL goes to new page 76) leaves at
    /// 228 free bytes).
    /// </summary>
    private const int LvalFreeMapLeavesAtOrBelow = 228;

    /// <summary>
    /// Smallest remaining free-byte count recorded as staying in the long-value free map (R-FMT-2 "LV form selection
    /// and Map ownership": <c>evidence/r-q19-growth-open/lv-single-3816</c> and
    /// <c>evidence/r-q22-lv-open/lv-memo-bound-3816</c> keep 264 bytes free in the LV free map; 229..263 free bytes
    /// is Open).
    /// </summary>
    private const int LvalFreeMapStaysAtOrAbove = 264;

    private bool TryPreservedFixedNull(ColumnDescriptor c, ReadOnlySpan<byte> body, out EncodedField field, out string? failure)
    {
        int width = NativeTypes.FixedWidth(c.TypeCode) ?? c.Length;
        int start = _d.Row.FixedBase + c.FixedOffset;
        if (start < 0 || width < 0 || start + width > body.Length)
        {
            field = default;
            failure = $"fixed slot [{start}..{start + width}) exceeds row length {body.Length}";
            return false;
        }
        field = EncodedField.PreservedNull(body.Slice(start, width).ToArray());
        failure = null;
        return true;
    }

    /// <summary>
    /// Measure the encoded ordinary-row byte length of <paramref name="fields"/> using the same layout formula as
    /// <see cref="RowEncoder.TryEncode"/> (without enforcing the 4,060-byte cap), so <see cref="CompileInsert"/> and
    /// <see cref="RewrittenRow"/> can apply the 4,060-byte inline-LV spill bound
    /// (<c>evidence/r-q22-lv-open/lv-inline-tight-3958</c> vs <c>lv-inline-tight-3960</c>; R-FMT-2 r-q36 zero-fixed
    /// padding <c>evidence/r-q36-publication-bytes/zf-*</c>).
    /// </summary>
    private long? MeasureEncodedRowBytes(ReadOnlySpan<EncodedField> fields)
    {
        IReadOnlyList<ColumnDescriptor> columns = _table.Columns;
        int c = _table.MaxColumns;
        if (c <= 0 || columns.Count == 0 || columns.Count > c || fields.Length != columns.Count)
        {
            return null;
        }
        int fixedEnd = _table.KnownFixedEnd(c, _d);
        long variableBytes = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            if (!columns[i].IsFixed && !columns[i].IsMaskBoolean && !fields[i].IsNull)
            {
                variableBytes += fields[i].Bytes?.Length ?? 0;
            }
        }
        int v = _table.VariableColumns;
        int maskBytes = (c + 7) / 8;
        long eod = v == 0 ? Math.Max(fixedEnd, _d.Row.FixedBase + 2) : fixedEnd + variableBytes;
        long trailerBytes = v > 0 ? 4L + (2L * v) : 0L;
        return eod + trailerBytes + maskBytes;
    }

    private long? MeasureEncodedRowBytes(ReadOnlySpan<EncodedFieldInput> fields)
    {
        IReadOnlyList<ColumnDescriptor> columns = _table.Columns;
        int c = _table.MaxColumns;
        if (c <= 0 || columns.Count == 0 || columns.Count > c || fields.Length != columns.Count)
        {
            return null;
        }
        int fixedEnd = _table.KnownFixedEnd(c, _d);
        long variableBytes = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            if (!columns[i].IsFixed && !columns[i].IsMaskBoolean && !fields[i].IsNull)
            {
                variableBytes += fields[i].ByteLength;
            }
        }
        int v = _table.VariableColumns;
        int maskBytes = (c + 7) / 8;
        long eod = v == 0 ? Math.Max(fixedEnd, _d.Row.FixedBase + 2) : fixedEnd + variableBytes;
        long trailerBytes = v > 0 ? 4L + (2L * v) : 0L;
        return eod + trailerBytes + maskBytes;
    }

    private readonly record struct PreparedLongValue(byte[]? Payload, int RawLength, bool IsInlineCandidate, string? TextSource);

    /// <summary>
    /// Encode a non-Null Memo or OLE value into its payload bytes and check preconditions common to inline and
    /// external placement (R-FMT-2 r-q36: <c>evidence/r-q36-publication-bytes/feff-ascii-*</c>, <c>feff-content-*</c>,
    /// <c>feff-memo-lval-*</c>):
    /// <list type="bullet">
    /// <item>Memo form is decided on raw UTF-16LE byte length BEFORE compression: <c>&lt;= 64</c> raw bytes is inline
    /// and compresses on <c>&lt;</c> regardless of <c>ExtendedFlags</c>; <c>65..3,816</c> raw bytes is single-page LVAL
    /// and compresses on <c>&lt;</c> only when <c>(ExtendedFlags &amp; 0x01) != 0</c>; <c>&gt; 3,816</c> raw bytes is
    /// chained LVAL and never compresses. 0-byte Memo is admitted as the 12-byte inline header with length 0 and inline
    /// flag 0x80 (<c>evidence/r-q27-autonumber-txn/memo-zerolength-true-fail</c>).</item>
    /// <item>OLE bytes are stored as given; 0-byte OLE payloads stay refused.</item>
    /// <item>Jet 4 MDB uses identical LVAL page headers, inline up to 64 B, single-row, and chain formats for Memo
    /// and OLE (<c>r-fmt-2b-w-mdb</c>, <c>r-fmt-2-pres-1-world-mdb</c>); compressed single-page MDB Memo stays refused.</item>
    /// </list>
    /// </summary>
    private bool IsCalculatedMemo(ColumnDescriptor column) =>
        ScalarCodecs.IsCalculated(column, _d.Payload)
        && column.TypeCode is NativeTypes.Memo or NativeTypes.Text
        && column.CalculatedResultType == NativeTypes.Memo;

    private PreparedLongValue? PrepareLongValuePayload(ColumnDescriptor c, in NativeValue value, PrivateOverlay? seen, out string? failure)
    {
        byte[]? payload;
        int rawLength;
        bool isInlineCandidate;
        string? textSource = null;
        if (ScalarCodecs.IsCalculated(c, _d.Payload))
        {
            if (c.TypeCode is NativeTypes.Memo or NativeTypes.Text && c.CalculatedResultType == NativeTypes.Memo && value.Kind is NativeKind.Text or NativeKind.Null)
            {
                textSource = value.Kind == NativeKind.Null ? "" : (value.Text ?? "");
                rawLength = textSource.Length * 2;
                byte[]? inner = [];
                if (textSource.Length > 0 && !TextCodec.TryEncode(textSource, TextCompressionPolicy.CompressIfNotLonger, out inner, out failure))
                {
                    return null;
                }
                byte[] wrapped = ScalarCodecs.WrapCalculated(inner!, _d.Payload);
                bool wrappedInline = wrapped.Length <= LongValuePlan.InlinePayloadMax;
                if (wrapped.Length > LongValuePlan.SingleRowPayloadMax)
                {
                    failure = $"calculated Memo payload ({rawLength} raw / {wrapped.Length} wrapped bytes) exceeds single-row LVAL range";
                    return null;
                }
                failure = null;
                return new PreparedLongValue(wrapped, wrapped.Length, wrappedInline, textSource);
            }
            failure = $"calculated column {c.Name} long-value encoding is recorded only for Text/Null-valued Memo";
            return null;
        }
        if (c.TypeCode == NativeTypes.Memo && value.Kind == NativeKind.Text)
        {
            textSource = value.Text ?? "";
            rawLength = textSource.Length * 2;
            isInlineCandidate = rawLength <= LongValuePlan.InlinePayloadMax;
            if (!isInlineCandidate && rawLength > LongValuePlan.SingleRowPayloadMax && BitConverter.IsLittleEndian)
            {
                // Chained Memo (> 3,816 raw bytes) never compresses (R-FMT-2 r-q36) and is copied directly from
                // UTF-16LE string memory into LVAL chain WholePage buffers without an intermediate byte[] clone.
                payload = null;
            }
            else
            {
                TextCompressionPolicy policy = isInlineCandidate
                    ? TextCompressionPolicy.CompressIfShorter
                    : rawLength <= LongValuePlan.SingleRowPayloadMax && (c.ExtendedFlags & 0x01) != 0
                        ? TextCompressionPolicy.CompressIfShorter
                        : TextCompressionPolicy.Uncompressed;
                if (!TextCodec.TryEncode(textSource, policy, out payload, out failure))
                {
                    return null;
                }
            }
        }
        else if (c.TypeCode == NativeTypes.Ole && value.Kind is NativeKind.Binary or NativeKind.LongBinary && value.Bytes is { } bytes)
        {
            payload = bytes;
            rawLength = payload.Length;
            isInlineCandidate = rawLength <= LongValuePlan.InlinePayloadMax;
        }
        else
        {
            failure = $"a {value.Kind} value for the long-value column";
            return null;
        }
        using (PinLeaseResult page0 = Seen(seen).PinLease(0))
        {
            if (page0.Succeeded && !DatabaseHeader.IsAccdb(page0.Bytes, _d))
            {
                // 0-byte inline OLE (00 00 00 80 00 00 00 00 00 00 00 00) is recorded on ACCDB only
                // (evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb ac0e9be10d.a1 page 45);
                // keep Jet 4 MDB refused honestly until probed.
                if (rawLength == 0 && c.TypeCode != NativeTypes.Memo)
                {
                    failure = "an empty (0-byte) OLE long value in an MDB file is not recorded (R-FMT-2 LV form selection)";
                    return null;
                }
                if (!isInlineCandidate && payload is not null && payload.Length < rawLength)
                {
                    failure = "writing a compressed single-page Memo long value in an MDB file is not recorded (R-FMT-2 LV form selection Open)";
                    return null;
                }
            }
        }
        failure = null;
        return new PreparedLongValue(payload, rawLength, isInlineCandidate, textSource);
    }

    /// <summary>
    /// Payload bytes to place on an LVAL page: an inline-sized Memo spilled past the 4,060-byte ordinary-row limit
    /// obeys the column's compression flag as a single-page LVAL (R-FMT-2 r-q36).
    /// </summary>
    private ReadOnlySpan<byte> ExternalLongValuePayload(ColumnDescriptor c, in PreparedLongValue prepared, bool spilled)
    {
        if (ScalarCodecs.IsCalculated(c, _d.Payload))
        {
            return prepared.Payload;
        }
        if (prepared.Payload is null && prepared.TextSource is { } deferredText)
        {
            return System.Runtime.InteropServices.MemoryMarshal.AsBytes(deferredText.AsSpan());
        }
        if (spilled && c.TypeCode == NativeTypes.Memo && (c.ExtendedFlags & 0x01) == 0 && prepared.TextSource is { } text)
        {
            if (BitConverter.IsLittleEndian)
            {
                return System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan());
            }
            TextCodec.TryEncode(text, TextCompressionPolicy.Uncompressed, out byte[]? raw, out _);
            return raw!;
        }
        return prepared.Payload;
    }

    /// <summary>
    /// Place a Memo or OLE payload onto LVAL page(s) and return its 12-byte LVAL row reference (II-04 §§7.1, 9.3;
    /// R-FMT-2 "LV form selection and Map ownership", <c>evidence/r-q17-growth/lval-memo</c>, <c>lval-ole</c>,
    /// <c>evidence/r-q19-growth-open/lv-inline-*</c>, <c>lv-single-*</c>, <c>lv-fill-*</c>,
    /// <c>evidence/r-q22-lv-open/lv-bound-*</c>, <c>lv-memo-bound-*</c>, <c>lv-chain-*</c>, <c>lv-inline-tight-3960</c>,
    /// <c>lv-two-free-*</c>; W-05/growth-structural-closure):
    /// <list type="bullet">
    /// <item>Up to 3,816 bytes (<see cref="LongValuePlan.SingleRowPayloadMax"/>, including a &lt;= 64-byte value
    /// spilled past the 4,060-byte data-row limit): one LVAL row on the sole LV free-map page with room for
    /// <c>payload.Length + 2</c>; if &lt;= 178 bytes stay free (<see cref="LvalFreeMapLeavesAtOrBelow"/>), that page
    /// leaves the LV free map; if &gt;= 264 bytes stay free (<see cref="LvalFreeMapStaysAtOrAbove"/>), it stays;
    /// 179..263 is refused by name. If the sole free-map page has no room, it stays in the LV free map and a new LVAL
    /// page (stamp 0) joins the LV owned and free maps.</item>
    /// <item>3,817 bytes and above (whether or not the column has an LVAL page with room, and for plain Memo and OLE
    /// alike): a chain over newly taken pages in ascending order, each holding one row of 4-byte next locator plus up
    /// to 4,072 bytes (<see cref="LongValuePlan.ChainChunkPayloadMax"/>), the last locator zero; only the first page
    /// carries the tick stamp (<see cref="TableFootprints.LongValueTicks"/>), the rest 0. Chain pages join the LV
    /// owned map only, never the LV free map (<c>lv-single-3817</c>..4074, <c>lv-chain-3-pages</c>,
    /// <c>lv-chain-4-pages</c>, <c>lv-bound-room*</c>, <c>lv-memo-bound-3818</c>).</item>
    /// </list>
    /// Refused by name (the notes' Open items): two or more LV free-map pages both having room
    /// (<c>lv-two-free-lower-looser-*</c> disproves both first-fit and best-fit), walking past a full first LV
    /// free-map page, a single-row page left with 179..263 free bytes, and a column without long-value maps.
    /// On Jet 4 MDB, an uncompressed single-row Memo onto an empty LV free map
    /// (<c>evidence/r-q36-publication-bytes/feff-content-mdb-dao</c>) or appending onto the sole LV free-map page
    /// (<c>evidence/r-q44-ddl-alter-types/ixtype-memo-rows-mdb-dao</c>) leaving &gt;= 264 free bytes is recorded; all
    /// other external MDB LVAL writes are refused by name.
    /// </summary>
    private byte[]? PlaceExternalLongValue(
        ColumnDescriptor c,
        ReadOnlySpan<byte> payload,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out string? failure,
        HashSet<uint>? clearedFreeLvalPages = null,
        bool spilled = false,
        bool allowInteriorNextExtent = false)
    {
        if (_table.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == c.PhysicalNumber) is not { } maps)
        {
            failure = "the TableDef names no long-value maps for the column";
            return null;
        }
        bool isAccdb = IsAccdb(seen);
        if (!isAccdb && spilled)
        {
            failure = "spilling an inline Memo long value onto an LVAL page in an MDB file is not recorded (R-FMT-2 LV form selection Open)";
            return null;
        }
        if (payload.Length <= LongValuePlan.SingleRowPayloadMax)
        {
            RowLocator effLvFree = UsageMapRelocator.ResolveEffectiveMapLocator(_table, maps.FreeMap, _cache, _d, seen, edits);
            IReadOnlyList<uint>? free = UsageMaps.Pages(Seen(seen), _d, effLvFree, ExtentOf(seen), out TraversalFailure? freeFailure);
            if (free is null)
            {
                failure = $"the long-value free map cannot be read: {freeFailure?.Predicate}";
                return null;
            }
            int needed = payload.Length + _d.DataPage.SlotEntryBytes;
            List<uint> lvalFree = [];
            List<(uint Page, int FreeBytes)> withRoom = [];
            foreach (uint candidate in free)
            {
                using PinLeaseResult pin = Seen(seen).PinLease(candidate);
                if (pin.Succeeded && DataPages.IsLvalPage(pin.Bytes, _d))
                {
                    lvalFree.Add(candidate);
                    int freeBytes = (int)_d.DataPage.FreeCount.Read(pin.Bytes);
                    int rowCount = (int)_d.DataPage.RowCount.Read(pin.Bytes);
                    if (freeBytes >= needed && rowCount < _d.DataPage.ReaderSlotCapacity)
                    {
                        withRoom.Add((candidate, freeBytes));
                    }
                }
            }
            if (withRoom.Count >= 2)
            {
                failure = $"{withRoom.Count} long-value free-map pages have room ({string.Join(", ", withRoom.Select(p => $"page {p.Page}: {p.FreeBytes}B"))}): the multi-page LV free-map choice rule is not established (evidence/r-q22-lv-open/lv-two-free-lower-looser-* disproves both first-fit and best-fit; R-FMT-2 LV form selection and Map ownership Open)";
                return null;
            }
            if (withRoom.Count == 1)
            {
                // Multi-page LV free-map walk (R-FMT-2; r-sort-3b/create-memo 75c5396af6bc pages 43, 46, 47):
                // non-fitting earlier free-map pages stay in FreeMap untouched and the sole page with room takes the row.
                uint candidate = withRoom[0].Page;
                using PinLeaseResult pin = Seen(seen).PinLease(candidate);
                if (!pin.Succeeded)
                {
                    failure = $"LVAL page {candidate} could not be pinned";
                    return null;
                }
                byte[] copy = pin.Bytes.ToArray();
                if (!DataPages.TryAppendRow(copy, payload, _d, out byte slot, out string? appendFailure, lval: true))
                {
                    failure = $"LVAL page {candidate}: {appendFailure}";
                    return null;
                }
                int remainingFree = (int)_d.DataPage.FreeCount.Read(copy);
                if (remainingFree <= LvalFreeMapLeavesAtOrBelow)
                {
                    if (!TryApplyMapBit(maps.FreeMap, candidate, seen, edits, allocator: null, out failure, member: false))
                    {
                        failure = $"the long-value free map: {failure}";
                        return null;
                    }
                    clearedFreeLvalPages?.Add(candidate);
                }
                else if (remainingFree < LvalFreeMapStaysAtOrAbove)
                {
                    failure = $"LVAL page {candidate} would keep {remainingFree} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): whether it leaves the long-value free map is not recorded (R-FMT-2 LV form selection and Map ownership Open; seen: <= {LvalFreeMapLeavesAtOrBelow} leaves, >= {LvalFreeMapStaysAtOrAbove} stays)";
                    return null;
                }
                edits.Add(new PageEdit(candidate, new LvalAppendDelta(payload.ToArray(), slot, _d), PageRole.Data));
                failure = null;
                return LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)payload.Length, new RowLocator(candidate, slot), 0);
            }
            // Empty LV free map, or existing LV free-map page(s) lack room: leave them in the LV free map and take a
            // new LVAL page (evidence/r-q19-growth-open/lv-fill-2000-1978, lv-fill-2000-2000,
            // evidence/r-q22-lv-open/lv-bound-room2000-2500, r-sort-3b/create-memo).
            if (NewLvalPage(maps, joinsFree: true, 0, payload, allocator, seen, edits, out failure, allowInteriorNextExtent: allowInteriorNextExtent) is not { } page)
            {
                return null;
            }
            return LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)payload.Length, new RowLocator(page, 0), 0);
        }
        int chunkMax = LongValuePlan.ChainChunkPayloadMax;
        int count = (payload.Length + chunkMax - 1) / chunkMax;
        uint[] pages = new uint[count];
        List<PageEdit> globalEdits = new(count);
        for (int i = 0; i < count; i++)
        {
            if (!AllocatePageList(allocator, seen, globalEdits, out uint taken, out failure, allowInteriorNextExtent: allowInteriorNextExtent))
            {
                failure = $"a chain page: {failure}";
                return null;
            }
            pages[i] = taken;
        }
        edits.EnsureCapacity(edits.Count + globalEdits.Count + (count * 2));
        edits.AddRange(globalEdits);
        uint stamp = _ticks();
        Span<byte> nextLocator = stackalloc byte[4];
        var effectiveCache = new EffectivePageCache();
        for (int i = 0; i < count; i++)
        {
            int start = i * chunkMax;
            int length = Math.Min(chunkMax, payload.Length - start);
            if (i + 1 < count)
            {
                new RowLocator(pages[i + 1], 0).Encode(nextLocator);
            }
            else
            {
                nextLocator.Clear();
            }
            byte[] bytesOfPage = new byte[_d.PageSize];
            DataPages.InitializeLval(bytesOfPage, i == 0 ? stamp : 0, _d);
            if (!DataPages.TryAppendPrefixedRow(bytesOfPage, nextLocator, payload.Slice(start, length), _d, out _, out failure, lval: true))
            {
                return null;
            }
            edits.Add(new PageEdit(pages[i], new WholePage(bytesOfPage), PageRole.Data));
            if (!TryApplyMapBit(maps.OwnedMap, pages[i], seen, edits, allocator, out failure, effectiveCache: effectiveCache))
            {
                failure = $"the long-value owned map: {failure}";
                return null;
            }
        }
        failure = null;
        return LongValuePlan.EncodeReference(LongValueForm.Chain, (uint)payload.Length, new RowLocator(pages[0], 0), stamp);
    }

    /// <summary>
    /// Remove a previously stored long value on UPDATE or DELETE (R-FMT-2 "LV form selection and Overflow / deletion",
    /// <c>evidence/r-q19-growth-open/lv-op-*</c>, <c>evidence/r-q22-lv-open/lv-free-timing-*</c>):
    /// <list type="bullet">
    /// <item>Inline: nothing on LVAL pages to remove (after refusing MDB files, as <see cref="PrepareLongValuePayload"/>
    /// does).</item>
    /// <item>Single row: deletes the slot in place on its LVAL page (<see cref="LvalDeleteDelta"/>, leaving vacated
    /// bytes untouched). Any pending <paramref name="edits"/> targeting the same LVAL page are replayed onto the check
    /// image first so append-then-delete matches <c>lv-op-single-larger</c> and <c>lv-op-single-smaller</c>.</item>
    /// <item>Chain: walks the exclusive chain pages (<see cref="LongValueReader.ChainPages"/>), clears each from the
    /// LV owned map and marks it free in page 1 immediately during the statement without modifying the chain pages'
    /// bytes (DELETE: <c>lv-free-timing-delete-chain</c>, <c>lv-op-delete-row-chain</c>, page 0 +1 and Close writes
    /// nothing; UPDATE: <c>lv-free-timing-update-chain-*</c>, <c>lv-op-chain-*</c>, where <see cref="RewrittenRow"/>
    /// also takes the 4-byte page-1 reservation returned at Close).</item>
    /// </list>
    /// Refused by name (the notes' Open items): MDB non-Memo non-top single LVAL row deletion, MDB non-top single LVAL
    /// row deletion from a full (!inFreeMap) page, emptying a full (!inFreeMap) LVAL page, removing a single LVAL row
    /// from a page not in the LV free map outside recorded ACCDB (<c>evidence/r-q75-lab-ready-gate/mdb-readonly-rollback-large-dynaset-and-lval-accdb</c>)
    /// and Jet 4 MDB chain-replacing SQL UPDATE top-slot Memo (<c>evidence/r-q112-ready-gate/mdb-lv-replace-full-page-committed-mdb</c>)
    /// cases, and chain pages that are shared, not in the LV owned map, or in the LV free map.
    /// </summary>
    private bool RemoveLongValue(
        ColumnDescriptor c,
        ReadOnlySpan<byte> storedField,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        HashSet<uint>? clearedFreeLvalPages,
        out string? failure,
        bool catalogDelete = false,
        List<uint>? releasedAtClose = null,
        bool allowChainedCatalogOleReleaseAtClose = false,
        bool allowEmptySingleLvalReleaseAtClose = false,
        bool allowEmptyMemoSingleLvalReleaseAtClose = false,
        bool allowEmptyUpdateSingleLvalReleaseAtClose = false,
        bool allowChainedOleFree = false,
        bool allowMdbFullMemoFreeMapReturn = false)
    {
        if (LongValuePlan.Inspect(storedField, out failure) is not { } plan)
        {
            return false;
        }
        if (plan.Form == LongValueForm.Inline)
        {
            failure = null;
            return true;
        }
        if (_table.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == c.PhysicalNumber) is not { } maps)
        {
            failure = "the TableDef names no long-value maps for the column";
            return false;
        }
        if (plan.Form == LongValueForm.SingleRow)
        {
            RowLocator loc = plan.First;
            bool isAccdb = IsAccdb(seen);
            RowLocator effLvFree = UsageMapRelocator.ResolveEffectiveMapLocator(_table, maps.FreeMap, _cache, _d, seen, edits);
            IReadOnlyList<uint>? free = UsageMaps.Pages(Seen(seen), _d, effLvFree, ExtentOf(seen), out TraversalFailure? freeFailure);
            if (free is null)
            {
                failure = $"the long-value free map cannot be read: {freeFailure?.Predicate}";
                return false;
            }
            bool clearedInSameOp = clearedFreeLvalPages is not null && clearedFreeLvalPages.Contains(loc.Page);
            bool inFreeMap = free.Contains(loc.Page) && !clearedInSameOp;
            if (!inFreeMap && (catalogDelete || clearedInSameOp || (!isAccdb && (!allowMdbFullMemoFreeMapReturn || c.TypeCode != NativeTypes.Memo || c.CalculatedResultType is not null))))
            {
                failure = $"single-row LVAL page {loc.Page} is not in the long-value free map: whether removing a row returns it to the free map is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                return false;
            }
            using PinLeaseResult lvalPin = Seen(seen).PinLease(loc.Page);
            if (!lvalPin.Succeeded)
            {
                failure = $"LVAL page {loc.Page} could not be pinned";
                return false;
            }
            byte[] copy = lvalPin.Bytes.ToArray();
            foreach (PageEdit e in edits)
            {
                if (e.Page == loc.Page)
                {
                    e.Delta.Apply(copy);
                }
            }
            if (DataPages.CheckedSlot(copy, loc.Row, _d, out failure) is not { } target)
            {
                return false;
            }
            if (!catalogDelete && !isAccdb && !inFreeMap && target.End != _d.PageSize)
            {
                failure = $"single-row LVAL slot {loc.Row} on full page {loc.Page} is not the top row (end {target.End} != {_d.PageSize}): deleting a non-top single LVAL row from a full Jet 4 MDB page outside the long-value free map is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                return false;
            }
            // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 h64_0 -> h64_1
            // page 30 slot 1): Jet 4 MDB Memo UPDATE/DELETE deletes a non-top single-row LVAL slot in-place via
            // DataPages.TryDeleteSlot;
            // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1
            // hlm1 -> hlm2 page 80 slot 1): Jet 4 MDB LongBinary chain-replacing SQL UPDATE deletes the final non-top
            // single-row LVAL slot only when it empties and retires the FreeMap LVAL page (surviving-page non-top MDB
            // LongBinary deletion stays refused by name).
            bool nonTopMdbOle = !catalogDelete && !isAccdb && c.TypeCode == NativeTypes.Ole && target.End != _d.PageSize;
            if (!catalogDelete && !isAccdb && c.TypeCode is not (NativeTypes.Memo or NativeTypes.Ole) && target.End != _d.PageSize)
            {
                failure = $"single-row LVAL slot {loc.Row} on page {loc.Page} is not the top row (end {target.End} != {_d.PageSize}): deleting a non-top single LVAL row is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                return false;
            }
            if (!DataPages.TryDeleteSlot(copy, loc.Row, _d, out failure, lval: true))
            {
                return false;
            }
            bool emptiedAfterDelete = DataPages.IsEmpty(copy, _d, lval: true);
            if (nonTopMdbOle && !(emptiedAfterDelete && allowEmptyUpdateSingleLvalReleaseAtClose && inFreeMap))
            {
                failure = $"single-row LVAL slot {loc.Row} on page {loc.Page} is not the top row (end {target.End} != {_d.PageSize}): deleting a non-top single LVAL row is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                return false;
            }
            if (emptiedAfterDelete)
            {
                // R-CAT-1 CAT-Q r-q39 (evidence/r-q39-querydef-bytes/delete-querydef-accdb, evidence/r-q39-querydef-bytes/delete-querydef-mdb),
                // R-COMPLEX-1 / R-SQL-2 (evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb c83dc94e25.a1
                // page 53/60/1 after-dao-delete), and R-FMT-2 (evidence/r-q51-codecs-props-compact/create-compact-src-accdb
                // 936a1e9989.a1 page 52, evidence/r-q51-codecs-props-compact/create-compact-src-mdb 5705989a63.a1 page 29):
                // an emptied catalog LVAL page, ACCDB complex attachment LVAL page, or ACCDB/Jet 4 MDB SQL DELETE Memo
                // single-row LVAL page with a lower LV free-map page (q < loc.Page) becomes kind 0x09 (slots 0xD000),
                // leaves its owned and free maps immediately, and returns its bit in page 1 at Database.Close.
                // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1
                // hla1 -> hla2 pages 102, 103; hlm1 -> hlm2 pages 79, 80):
                // replacing a single-row Memo/LongBinary LVAL on UPDATE (ACCDB & Jet 4 MDB) that empties a FreeMap LVAL
                // page retires it (kind 0x09, cleared from OwnedMap & FreeMap, freed on page 1 at Database.Close).
                bool allowMemoRelease = allowEmptyMemoSingleLvalReleaseAtClose
                    && c.TypeCode == NativeTypes.Memo
                    && inFreeMap
                    && free.Any(q => q < loc.Page);
                bool allowUpdateLvalRelease = allowEmptyUpdateSingleLvalReleaseAtClose
                    && c.TypeCode is NativeTypes.Memo or NativeTypes.Ole
                    && inFreeMap;
                if (releasedAtClose is null || !(catalogDelete || (allowEmptySingleLvalReleaseAtClose && isAccdb) || allowMemoRelease || allowUpdateLvalRelease))
                {
                    failure = $"removing single-row LVAL slot {loc.Row} empties LVAL page {loc.Page}: retiring an emptied LVAL page is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                    return false;
                }
                if (!catalogDelete && !inFreeMap)
                {
                    failure = $"removing single-row LVAL slot {loc.Row} empties full LVAL page {loc.Page} outside the long-value free map: retiring an emptied non-free LVAL page is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open)";
                    return false;
                }
                if (!allocator.CanFree(seen, loc.Page, out failure))
                {
                    return false;
                }
                if (!TryApplyMapBit(maps.OwnedMap, loc.Page, seen, edits, allocator: null, out failure, member: false)
                    || !TryApplyMapBit(maps.FreeMap, loc.Page, seen, edits, allocator: null, out failure, member: false))
                {
                    return false;
                }
                edits.Add(new PageEdit(loc.Page, new LvalDeleteDelta(loc.Row, _d, release: true), PageRole.Data));
                releasedAtClose.Add(loc.Page);
                failure = null;
                return true;
            }
            if (!catalogDelete && !inFreeMap)
            {
                int remainingFree = (int)_d.DataPage.FreeCount.Read(copy);
                if (remainingFree >= LvalFreeMapStaysAtOrAbove)
                {
                    // evidence/r-q75-lab-ready-gate/mdb-readonly-rollback-large-dynaset-and-lval-accdb (1ca78a405e.a1 pa2 page 43/46)
                    // and evidence/r-q112-ready-gate/mdb-lv-replace-full-page-committed-mdb (r-q112-mdb-lv-replace.a1.json
                    // after-close / commit-after-close page 20 offset 3758 00->80, page 23 free 74->1074):
                    // deleting a non-emptying single-row LVAL slot from a full ACCDB LVAL page or a full Jet 4 MDB Memo
                    // LVAL page returns the page to the LV free map once >= 264B are free.
                    if (!TryApplyMapBit(maps.FreeMap, loc.Page, seen, edits, allocator: null, out failure, member: true))
                    {
                        failure = $"the long-value free map: {failure}";
                        return false;
                    }
                }
                else if (!isAccdb)
                {
                    failure = $"LVAL page {loc.Page} after slot deletion would keep {remainingFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): whether a full Jet 4 MDB Memo LVAL page with fewer than {LvalFreeMapStaysAtOrAbove} free bytes rejoins or stays out of the long-value free map is not recorded (R-FMT-2 LV form selection and Map ownership Open)";
                    return false;
                }
                else if (remainingFree > LvalFreeMapLeavesAtOrBelow)
                {
                    failure = $"LVAL page {loc.Page} after slot deletion would keep {remainingFree} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): whether it rejoins the long-value free map is not recorded (R-FMT-2 LV form selection and Map ownership Open)";
                    return false;
                }
            }
            edits.Add(new PageEdit(loc.Page, new LvalDeleteDelta(loc.Row, _d), PageRole.Data));
            failure = null;
            return true;
        }
        if (plan.Form == LongValueForm.Chain)
        {
            // R-LINK-1 / R-FMT-2 (evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages 0509ce8de5.a1):
            // RefreshLink on an attached linked table with a chained MSysObjects.Lv OLE value clears the chain pages
            // from MSysObjects.Lv's owned map immediately (page 6 offset 3486: 3c -> 0c) and releases them in page 1
            // at Database.Close (page 1 offset 4038: c0 -> f0). Non-RefreshLink OLE chain deletes stay refused by name.
            bool isRecordedCatalogOleChainRelease = catalogDelete
                && allowChainedCatalogOleReleaseAtClose
                && releasedAtClose is not null
                && c.TypeCode == NativeTypes.Ole
                && IsAccdb(seen);
            bool isRecordedOleChainFree = c.TypeCode == NativeTypes.Ole && allowChainedOleFree;
            if (c.TypeCode != NativeTypes.Memo && c.CalculatedResultType != NativeTypes.Memo && !isRecordedCatalogOleChainRelease && !isRecordedOleChainFree)
            {
                failure = "freeing a chained Long Binary (OLE) long value is not recorded (R-FMT-2 LV form selection and Overflow / deletion Open; DELETE of chained OLE is not recorded)";
                return false;
            }
            List<uint>? chainPages = LongValueReader.ChainPages(plan, Seen(seen), _d, out TraversalFailure? chainFailure);
            if (chainPages is null)
            {
                failure = chainFailure?.Predicate ?? "chained long value could not be walked";
                return false;
            }
            RowLocator effLvOwned = UsageMapRelocator.ResolveEffectiveMapLocator(_table, maps.OwnedMap, _cache, _d, seen, edits);
            RowLocator effLvFree = UsageMapRelocator.ResolveEffectiveMapLocator(_table, maps.FreeMap, _cache, _d, seen, edits);
            IReadOnlyList<uint>? owned = UsageMaps.Pages(Seen(seen), _d, effLvOwned, ExtentOf(seen), out TraversalFailure? ownedFailure);
            if (owned is null)
            {
                failure = $"the long-value owned map cannot be read: {ownedFailure?.Predicate}";
                return false;
            }
            IReadOnlyList<uint>? free = UsageMaps.Pages(Seen(seen), _d, effLvFree, ExtentOf(seen), out TraversalFailure? freeFailure);
            if (free is null)
            {
                failure = $"the long-value free map cannot be read: {freeFailure?.Predicate}";
                return false;
            }
            foreach (uint chainPage in chainPages)
            {
                if (!owned.Contains(chainPage))
                {
                    failure = $"chained LVAL page {chainPage} is not in the long-value owned map";
                    return false;
                }
                if (free.Contains(chainPage))
                {
                    failure = $"chained LVAL page {chainPage} is in the long-value free map: freeing a chain page in the free map is not recorded";
                    return false;
                }
                if (!TryApplyMapBit(maps.OwnedMap, chainPage, seen, edits, allocator: null, out failure, member: false))
                {
                    failure = $"the long-value owned map: {failure}";
                    return false;
                }
                if (isRecordedCatalogOleChainRelease)
                {
                    if (!allocator.CanFree(seen, chainPage, out failure))
                    {
                        failure = $"freeing chained LVAL page {chainPage} in page 1: {failure}";
                        return false;
                    }
                    releasedAtClose!.Add(chainPage);
                }
                else
                {
                    if (allocator.Free(seen, chainPage, out failure) is not { } freeGlobal)
                    {
                        failure = $"freeing chained LVAL page {chainPage} in page 1: {failure}";
                        return false;
                    }
                    edits.Add(freeGlobal);
                }
            }
            failure = null;
            return true;
        }
        failure = $"long-value form {plan.Form} is not recognized";
        return false;
    }

    private static bool AllocatePageList(PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> globalEdits, out uint page, out string? failure, bool allowInteriorNextExtent = false)
    {
        if (allocator.HasSessionReservedPages)
        {
            if (!allocator.TryAllocateFromReserved(seen, out page, out failure))
            {
                return false;
            }
            return true;
        }
        if (allocator.HadSessionReservedPages)
        {
            if (!allocator.TryAllocateNextExtent(seen, globalEdits, out page, out failure, allowFreeInsideExtent: allowInteriorNextExtent))
            {
                return false;
            }
            return true;
        }
        return allocator.TryAllocate(seen, globalEdits, out page, out failure);
    }

    private static uint? AllocatePage(PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> globalEdits, out string? failure, bool allowInteriorNextExtent = false) =>
        AllocatePageList(allocator, seen, globalEdits, out uint page, out failure, allowInteriorNextExtent: allowInteriorNextExtent) ? page : null;

    /// <summary>A new LVAL page holding <paramref name="row"/> as slot 0, in the column's owned map and, when asked, its free map.</summary>
    private uint? NewLvalPage(LvalColumnMapSpec maps, bool joinsFree, uint stamp, ReadOnlySpan<byte> row, PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> edits, out string? failure, bool allowInteriorNextExtent = false)
    {
        List<PageEdit> globalEdits = [];
        if (AllocatePage(allocator, seen, globalEdits, out failure, allowInteriorNextExtent: allowInteriorNextExtent) is not { } page)
        {
            failure = $"an LVAL page: {failure}";
            return null;
        }
        byte[] bytes = new byte[_d.PageSize];
        DataPages.InitializeLval(bytes, stamp, _d);
        if (!DataPages.TryAppendRow(bytes, row, _d, out _, out failure, lval: true))
        {
            return null;
        }
        edits.Add(new PageEdit(page, new WholePage(bytes), PageRole.Data));
        edits.AddRange(globalEdits);
        if (!TryApplyMapBit(maps.OwnedMap, page, seen, edits, allocator, out failure))
        {
            failure = $"the long-value owned map: {failure}";
            return null;
        }
        if (joinsFree)
        {
            if (!TryApplyMapBit(maps.FreeMap, page, seen, edits, allocator, out failure))
            {
                failure = $"the long-value free map: {failure}";
                return null;
            }
        }
        return page;
    }

    /// <summary>
    /// A new data page holding one row joins the table's FreeMap exactly when its free space exceeds 2,040 bytes
    /// (R-FMT-2 Overflow "Checked further", evidence/r-q17-growth/freemap-free-*: the overflow target 122 joins at 2,042 and
    /// every larger free space asked, and stays out at 2,040 and every smaller one; r-cplx-rebuild/create-rb-rich-accdb W's
    /// page 54, 1,057 free, is out; r-q19-growth-open/insert-free-*: an INSERT leaving 2,042 or 3,080 free joins, 2,040 or
    /// 1,080 stays out; r-q22-lv-open/lv-inline-tight-3958/-3960: 20 and 78 free stay out).
    /// </summary>
    private const int FreeMapJoinsAbove = 2040;

    [InlineArray(32)]
    private struct InlineEncodedFieldInputs32
    {
        private EncodedFieldInput _element0;
    }

    private readonly struct LazyAllocatorSpec(
        PageCache cache,
        FormatDescriptor d,
        ulong extent,
        IReadOnlyList<uint>? sessionReservedPages,
        bool allowNonContiguousReserved,
        bool reusableExtentSession,
        bool allowInteriorReserved,
        bool allowPastExtentGap,
        IReadOnlyCollection<uint>? allowedInteriorFreePages)
    {
        public PageAllocator GetOrCreate(ref PageAllocator? allocator) =>
            allocator ??= new PageAllocator(
                cache,
                d,
                extent,
                sessionReservedPages,
                allowNonContiguousReserved: allowNonContiguousReserved,
                reusableExtentSession: reusableExtentSession,
                allowInteriorReserved: allowInteriorReserved,
                allowPastExtentGap: allowPastExtentGap,
                allowedInteriorFreePages: allowedInteriorFreePages);
    }

    private RowLocator? PlaceRowFromFreeMap(
        byte[] rowBytes,
        ulong extent,
        bool overflowTarget,
        ref PageAllocator? allocator,
        in LazyAllocatorSpec allocatorSpec,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out string? failure)
    {
        failure = null;
        PageSource source = Seen(seen);
        RowLocator map = UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.FreeMap, _cache, _d, seen, edits);
        bool HasPendingEditForPage(uint pageNum)
        {
            for (int i = 0; i < edits.Count; i++)
            {
                if (edits[i].Page == pageNum)
                {
                    return true;
                }
            }
            return false;
        }
        Span<byte> declStack = stackalloc byte[256];
        byte[]? rentedDecl = null;
        int declLen;
        try
        {
            if (HasPendingEditForPage(map.Page))
            {
                byte[]? effectiveMapBytes = ReadEffectivePage(map.Page, seen, edits);
                if (effectiveMapBytes is null)
                {
                    failure = $"FreeMap cannot be read: map page {map.Page} could not be pinned";
                    return null;
                }
                SlotView? slot = DataPages.CheckedSlot(effectiveMapBytes, map.Row, _d, out string? slotFailure);
                if (slot is not { } s)
                {
                    failure = $"FreeMap cannot be read: map declaration: {slotFailure}";
                    return null;
                }
                declLen = s.Length;
                if (declLen > declStack.Length)
                {
                    rentedDecl = ArrayPool<byte>.Shared.Rent(declLen);
                }
                Span<byte> dst = rentedDecl is null ? declStack[..declLen] : rentedDecl.AsSpan(0, declLen);
                effectiveMapBytes.AsSpan(s.Start, declLen).CopyTo(dst);
            }
            else
            {
                using PinLeaseResult pin = source.PinLease(map.Page);
                if (!pin.Succeeded)
                {
                    failure = $"FreeMap cannot be read: map page {map.Page} could not be pinned";
                    return null;
                }
                SlotView? slot = DataPages.CheckedSlot(pin.Bytes, map.Row, _d, out string? slotFailure);
                if (slot is not { } s)
                {
                    failure = $"FreeMap cannot be read: map declaration: {slotFailure}";
                    return null;
                }
                declLen = s.Length;
                if (declLen > declStack.Length)
                {
                    rentedDecl = ArrayPool<byte>.Shared.Rent(declLen);
                }
                Span<byte> dst = rentedDecl is null ? declStack[..declLen] : rentedDecl.AsSpan(0, declLen);
                pin.Bytes.Slice(s.Start, declLen).CopyTo(dst);
            }
            ReadOnlySpan<byte> decl = rentedDecl is null ? declStack[..declLen] : rentedDecl.AsSpan(0, declLen);
            MapRules m = _d.Map;
            if (decl.Length >= 1)
            {
                byte type = (byte)m.Type.Read(decl);
                if (type == 0 && decl.Length >= m.InlineBitmapOffset)
                {
                    long basePage = (uint)m.InlineBase.Read(decl);
                    if (TryPlaceFromBitmapSpan(decl[m.InlineBitmapOffset..], basePage, extent, rowBytes, overflowTarget, seen, edits, out RowLocator? placedInline, out bool inlineFailed, out string? inlineFail))
                    {
                        return placedInline;
                    }
                    if (inlineFailed)
                    {
                        failure = $"the {rowBytes.Length}-byte row: {inlineFail}";
                        return null;
                    }
                    return AllocateAndInitializeDataPage(rowBytes, overflowTarget, allocatorSpec.GetOrCreate(ref allocator), seen, edits, out failure);
                }
                if (type == 1
                    && m.ReferencePointerBytes == 4
                    && decl.Length >= m.ReferencePointersOffset + m.ReferencePointerBytes
                    && (decl.Length - m.ReferencePointersOffset) % m.ReferencePointerBytes == 0)
                {
                    int pointerCount = (decl.Length - m.ReferencePointersOffset) / m.ReferencePointerBytes;
                    if (pointerCount > MapDeclaration.MaxReferencePointers(_d))
                    {
                        failure = $"FreeMap cannot be read: reference map has {pointerCount} pointers, exceeding ceiling {MapDeclaration.MaxReferencePointers(_d)}";
                        return null;
                    }
                    long perBitmap = MapDeclaration.PerBitmapCapacity(_d);
                    var seenBitmaps = new VisitedSet<uint>(stackalloc uint[16], pointerCount);
                    for (int blk = 0; blk < pointerCount; blk++)
                    {
                        uint ptr = BinaryPrimitives.ReadUInt32LittleEndian(decl.Slice(m.ReferencePointersOffset + (blk * 4), 4));
                        if (ptr == 0)
                        {
                            continue;
                        }
                        if (ptr == map.Page)
                        {
                            failure = $"FreeMap cannot be read: usage map references its own map page {ptr} as a bitmap page";
                            return null;
                        }
                        if (!seenBitmaps.Add(ptr))
                        {
                            failure = $"FreeMap cannot be read: usage map references duplicate bitmap page {ptr}";
                            return null;
                        }
                        if (ptr >= extent)
                        {
                            failure = $"FreeMap cannot be read: bitmap page {ptr} is beyond the file";
                            return null;
                        }
                    }

                    byte[] bitmapCopy = ArrayPool<byte>.Shared.Rent(_d.PageSize);
                    try
                    {
                        for (int blk = 0; blk < pointerCount; blk++)
                        {
                            uint bitmapPage = BinaryPrimitives.ReadUInt32LittleEndian(decl.Slice(m.ReferencePointersOffset + (blk * 4), 4));
                            if (bitmapPage == 0)
                            {
                                continue;
                            }
                            int bmpLen;
                            if (HasPendingEditForPage(bitmapPage))
                            {
                                byte[]? effectiveBmp = ReadEffectivePage(bitmapPage, seen, edits);
                                if (effectiveBmp is null)
                                {
                                    failure = $"FreeMap cannot be read: bitmap page {bitmapPage} could not be pinned";
                                    return null;
                                }
                                bmpLen = effectiveBmp.Length;
                                if (bmpLen < _d.Map.BitmapPageBodyOffset
                                    || bmpLen > _d.PageSize
                                    || effectiveBmp[_d.DataPage.Kind.Offset] != 0x05
                                    || effectiveBmp[_d.DataPage.Kind.Offset + 1] != 0x01)
                                {
                                    failure = $"FreeMap cannot be read: bitmap page {bitmapPage} does not carry a valid 0x05/0x01 usage-map bitmap header";
                                    return null;
                                }
                                effectiveBmp.AsSpan(0, bmpLen).CopyTo(bitmapCopy.AsSpan(0, bmpLen));
                            }
                            else
                            {
                                using PinLeaseResult bmpPin = source.PinLease(bitmapPage);
                                if (!bmpPin.Succeeded)
                                {
                                    failure = $"FreeMap cannot be read: bitmap page {bitmapPage} could not be pinned";
                                    return null;
                                }
                                bmpLen = bmpPin.Bytes.Length;
                                if (bmpLen < _d.Map.BitmapPageBodyOffset
                                    || bmpLen > _d.PageSize
                                    || bmpPin.Bytes[_d.DataPage.Kind.Offset] != 0x05
                                    || bmpPin.Bytes[_d.DataPage.Kind.Offset + 1] != 0x01)
                                {
                                    failure = $"FreeMap cannot be read: bitmap page {bitmapPage} does not carry a valid 0x05/0x01 usage-map bitmap header";
                                    return null;
                                }
                                bmpPin.Bytes.CopyTo(bitmapCopy.AsSpan(0, bmpLen));
                            }
                            ReadOnlySpan<byte> body = bitmapCopy.AsSpan(_d.Map.BitmapPageBodyOffset, bmpLen - _d.Map.BitmapPageBodyOffset);
                            if (TryPlaceFromBitmapSpan(body, blk * perBitmap, extent, rowBytes, overflowTarget, seen, edits, out RowLocator? placedRef, out bool refFailed, out string? refFail))
                            {
                                return placedRef;
                            }
                            if (refFailed)
                            {
                                failure = $"the {rowBytes.Length}-byte row: {refFail}";
                                return null;
                            }
                        }
                        return AllocateAndInitializeDataPage(rowBytes, overflowTarget, allocatorSpec.GetOrCreate(ref allocator), seen, edits, out failure);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(bitmapCopy);
                    }
                }
            }
        }
        finally
        {
            if (rentedDecl is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedDecl);
            }
        }
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, map, extent, out TraversalFailure? freeFailure);
        if (freePages is null)
        {
            failure = $"FreeMap cannot be read: {freeFailure?.Predicate}";
            return null;
        }
        RowLocator? fallback = PlaceRow(rowBytes, freePages, overflowTarget, allocatorSpec.GetOrCreate(ref allocator), seen, edits, out string? placeFailure);
        if (fallback is null)
        {
            failure = $"the {rowBytes.Length}-byte row: {placeFailure}";
        }
        return fallback;
    }

    private bool TryPlaceFromBitmapSpan(
        ReadOnlySpan<byte> bitmap,
        long basePage,
        ulong extent,
        byte[] rowBytes,
        bool overflowTarget,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out RowLocator? placed,
        out bool failed,
        out string? failure)
    {
        placed = null;
        failed = false;
        failure = null;
        if (basePage < 0 || (ulong)basePage >= extent)
        {
            return false;
        }
        long maxBits = bitmap.Length * 8L;
        ulong available = extent - (ulong)basePage;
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
                    if ((ulong)page >= extent)
                    {
                        return false;
                    }
                    if (TryPlaceOnCandidatePage((uint)page, rowBytes, overflowTarget, seen, edits, out placed, out failed, out failure))
                    {
                        return true;
                    }
                    if (failed)
                    {
                        return false;
                    }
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
                    if ((ulong)page >= extent)
                    {
                        return false;
                    }
                    if (TryPlaceOnCandidatePage((uint)page, rowBytes, overflowTarget, seen, edits, out placed, out failed, out failure))
                    {
                        return true;
                    }
                    if (failed)
                    {
                        return false;
                    }
                    b &= b - 1;
                }
            }
        }
        return false;
    }

    private bool TryPlaceOnCandidatePage(
        uint candidate,
        byte[] rowBytes,
        bool overflowTarget,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out RowLocator? placed,
        out bool failed,
        out string? failure)
    {
        placed = null;
        failed = false;
        failure = null;
        using (PinLeaseResult pin = Seen(seen).PinLease(candidate))
        {
            if (!pin.Succeeded || pin.Bytes.Length != _d.PageSize || pin.Bytes[_d.DataPage.Kind.Offset] != 0x01
                || DataPages.IsLvalPage(pin.Bytes, _d) || _d.DataPage.Owner.Read(pin.Bytes) != _table.FirstPage)
            {
                return false;
            }
            if (DataPageAppendDelta.CanAppendRow(pin.Bytes, rowBytes, _d, out byte slot))
            {
                edits.Add(new PageEdit(candidate, new DataPageAppendDelta(rowBytes, slot, _d, overflowTarget), PageRole.Data));
                placed = new RowLocator(candidate, slot);
                return true;
            }
        }
        if (!TryApplyMapBit(_table.FreeMap, candidate, seen, edits, allocator: null, out failure, member: false))
        {
            failure = $"the FreeMap: {failure}";
            failed = true;
            return false;
        }
        return false;
    }

    private RowLocator? AllocateAndInitializeDataPage(
        byte[] rowBytes,
        bool overflowTarget,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out string? failure)
    {
        List<PageEdit> globalEdits = [];
        if (AllocatePage(allocator, seen, globalEdits, out failure, allowInteriorNextExtent: !overflowTarget && allocator.AllowInteriorReserved) is not { } page)
        {
            failure = $"the {rowBytes.Length}-byte row: no FreeMap page has room and no page can be allocated: {failure}";
            return null;
        }
        byte[] bytes = new byte[_d.PageSize];
        DataPages.Initialize(bytes, _table.FirstPage, _d);
        if (!DataPages.TryAppendRow(bytes, rowBytes, _d, out byte first, out failure))
        {
            failure = $"the {rowBytes.Length}-byte row: the row does not fit a new data page: {failure}";
            return null;
        }
        if (overflowTarget)
        {
            DataPages.MarkOverflowTarget(bytes, first, _d);
        }
        int left = (int)_d.DataPage.FreeCount.Read(bytes);
        bool joins = left > FreeMapJoinsAbove;
        edits.Add(new PageEdit(page, new WholePage(bytes), PageRole.Data));
        edits.AddRange(globalEdits);
        if (!TryApplyMapBit(_table.OwnedMap, page, seen, edits, allocator, out failure))
        {
            failure = $"the {rowBytes.Length}-byte row: the table's owned map: {failure}";
            return null;
        }
        if (joins)
        {
            if (!TryApplyMapBit(_table.FreeMap, page, seen, edits, allocator, out failure))
            {
                failure = $"the {rowBytes.Length}-byte row: the table's FreeMap: {failure}";
                return null;
            }
        }
        return new RowLocator(page, first);
    }

    private RowLocator? PlaceRow(byte[] rowBytes, IReadOnlyList<uint> freePages, bool overflowTarget, PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> edits, out string? failure)
    {
        failure = null;
        foreach (uint candidate in freePages)
        {
            if (TryPlaceOnCandidatePage(candidate, rowBytes, overflowTarget, seen, edits, out RowLocator? placed, out bool failed, out failure))
            {
                return placed;
            }
            if (failed)
            {
                return null;
            }
        }
        List<PageEdit> globalEdits = [];
        if (AllocatePage(allocator, seen, globalEdits, out failure, allowInteriorNextExtent: !overflowTarget && allocator.AllowInteriorReserved) is not { } page)
        {
            failure = $"no FreeMap page has room and no page can be allocated: {failure}";
            return null;
        }
        byte[] bytes = new byte[_d.PageSize];
        DataPages.Initialize(bytes, _table.FirstPage, _d);
        if (!DataPages.TryAppendRow(bytes, rowBytes, _d, out byte first, out failure))
        {
            failure = $"the row does not fit a new data page: {failure}";
            return null;
        }
        if (overflowTarget)
        {
            DataPages.MarkOverflowTarget(bytes, first, _d);
        }
        int left = (int)_d.DataPage.FreeCount.Read(bytes);
        bool joins = left > FreeMapJoinsAbove;
        edits.Add(new PageEdit(page, new WholePage(bytes), PageRole.Data));
        edits.AddRange(globalEdits);
        if (!TryApplyMapBit(_table.OwnedMap, page, seen, edits, allocator, out failure))
        {
            failure = $"the table's owned map: {failure}";
            return null;
        }
        if (joins)
        {
            if (!TryApplyMapBit(_table.FreeMap, page, seen, edits, allocator, out failure))
            {
                failure = $"the table's FreeMap: {failure}";
                return null;
            }
        }
        return new RowLocator(page, first);
    }

    /// <summary>
    /// The tree changes for an entry its target leaf cannot take (II-05 §9; W-05/growth-structural-closure; R-FMT-2 gqv4
    /// as rewritten from evidence/r-q17-growth), each new leaf from the one <see cref="PageAllocator"/> and in the index's
    /// owned map:
    /// <list type="bullet">
    /// <item><b>An append past the rightmost leaf's last entry</b> (evidence/r-q7-index-prefix/long-split, text-split,
    /// long-split-insert-wider): a new rightmost leaf holds the one entry under prefix 0. A full root leaf keeps all its
    /// entries, on a new left leaf under its stored prefix, and becomes a level-1 intermediate page whose one entry is
    /// the left leaf's last and whose tail child is the new leaf; a non-root rightmost leaf is linked before the new
    /// leaf, which becomes the root's tail child, and the root gains the old leaf's last entry for it.</item>
    /// <item><b>Any other entry: the halving split</b> (r-q17-growth split-ix-mid-insert-302, split-inner-below,
    /// split-inner-middle, split-long-descending-sync). The leaf's n entries are halved, n/2 each, and the new entry
    /// joins the half its key falls in (the lower half when it is below that half's last entry). Each half keeps the
    /// full leaf's stored prefix, except that the lower half stores 0 when the new entry is below every key of the tree
    /// (its leaf is leftmost and the entry goes before its first). A root split keeps the root as the level-1
    /// intermediate page and puts the halves on two newly taken pages, the lower half on the lower page; a leaf split
    /// keeps the lower half on the leaf, links a new page for the upper half after it, and the level-1 root gains an
    /// entry for the lower half (its last entry), the old leaf's entry or tail now naming the new page.</item>
    /// </list>
    /// Refused by name (gqv4 Open): an odd n, a half whose stored prefix the new entry does not share, a leaf under an
    /// intermediate page that is not the root (a second level), and a root that no longer fits its entries.
    /// </summary>
    private bool GrownTree(
        PhysicalIndex physical,
        uint leafPage,
        IndexPage leaf,
        byte[][] entries,
        byte[] newEntry,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out string? failure,
        bool allowUncoveredRecompress = false,
        IReadOnlyList<uint>? descentPath = null)
    {
        if (entries.Length == 0)
        {
            failure = "an empty leaf that cannot take one entry";
            return false;
        }
        bool covered = leaf.PrefixLength == 0 || newEntry.AsSpan().StartsWith(entries[0].AsSpan(0, leaf.PrefixLength));
        if (leaf.NextPeer == 0 && IndexKeys.Compare(newEntry, entries[^1]) > 0)
        {
            if (leafPage == physical.RootPage && !covered && !allowUncoveredRecompress)
            {
                failure = "an append past a root leaf whose stored prefix does not cover the entry is not recorded";
                return false;
            }
            return leafPage == physical.RootPage
                ? SplitRoot(physical, leaf, [.. entries], leaf.PrefixLength, [newEntry], 0, allocator, seen, edits, out failure)
                : NewRightmostLeaf(physical, leafPage, leaf, entries, newEntry, allocator, seen, edits, descentPath, out failure);
        }
        if (!covered && !allowUncoveredRecompress)
        {
            failure = $"the entry does not share the leaf's {leaf.PrefixLength}-byte stored prefix: an uncovered entry inside a leaf is not recorded (gqv4 Open)";
            return false;
        }
        int n = entries.Length;
        bool halvingEligible = (n % 2 == 0 && covered) || (allowUncoveredRecompress && !covered && n >= 2);
        if (halvingEligible)
        {
            List<byte[]> lower = [.. entries[..(n / 2)]];
            List<byte[]> upper = [.. entries[(n / 2)..]];
            bool joinsLower = IndexKeys.Compare(newEntry, lower[^1]) < 0;
            List<byte[]> side = joinsLower ? lower : upper;
            int at = side.FindIndex(e => IndexKeys.Compare(e, newEntry) > 0);
            side.Insert(at < 0 ? side.Count : at, newEntry);
            bool lowestOfTree = leaf.PreviousPeer == 0 && IndexKeys.Compare(newEntry, entries[0]) < 0;
            bool lowerUncovered = !covered && joinsLower && ReferenceEquals(lower[0], newEntry);
            bool upperUncovered = !covered && !joinsLower;
            int lowerPrefix = lowerUncovered || (joinsLower && lowestOfTree) ? 0 : leaf.PrefixLength;
            int upperPrefix = upperUncovered ? 0 : leaf.PrefixLength;
            int area = _d.IndexPage.EntryAreaBytes;
            if (IndexEntryPayloadBytes(lower, lowerPrefix) <= area && IndexEntryPayloadBytes(upper, upperPrefix) <= area)
            {
                return leafPage == physical.RootPage
                    ? SplitRoot(physical, leaf, lower, lowerPrefix, upper, upperPrefix, allocator, seen, edits, out failure, copyLower: true, copyUpper: joinsLower)
                    : SplitLeaf(physical, leafPage, leaf, lower, lowerPrefix, upper, upperPrefix, newEntry, allocator, seen, edits, descentPath, out failure);
            }
        }
        // R-FMT-2 gqv4 (evidence/r-q130-gqv4-prefix-leaf-split/gqv4-date-prefix-leaf-split-start-accdb,
        // gqv4-date-prefix-leaf-split-start-mdb, gqv4-date-prefix-leaf-split-middle-accdb,
        // gqv4-date-prefix-leaf-split-middle-mdb, gqv4-date-prefix-leaf-split-nonfull-600-accdb):
        // when an uncovered key inserts before entries[0] on a prefix-compressed leaf and the halving lower half
        // overflows prefix=0 page capacity (e.g. 902 or 301 13-byte entries > 278), ACE 16 always splits into 2 leaves:
        // lower gets prefix=0 capped at the maximum entries fitting in EntryAreaBytes (278 entries, free=2), and upper
        // keeps the remaining entries under the leaf's existing stored prefix (prefix=11, free=555 / 2,959).
        if (allowUncoveredRecompress && !covered && leaf.PrefixLength > 0 && IndexKeys.Compare(newEntry, entries[0]) < 0)
        {
            int area = _d.IndexPage.EntryAreaBytes;
            int lowerUsed = newEntry.Length;
            int oldInLower = 0;
            while (oldInLower < entries.Length - 1 && lowerUsed + entries[oldInLower].Length <= area)
            {
                lowerUsed += entries[oldInLower].Length;
                oldInLower++;
            }
            if (lowerUsed <= area && oldInLower < entries.Length)
            {
                List<byte[]> capLower = new(1 + oldInLower);
                capLower.Add(newEntry);
                for (int i = 0; i < oldInLower; i++)
                {
                    capLower.Add(entries[i]);
                }
                List<byte[]> capUpper = [.. entries[oldInLower..]];
                int capUpperPrefix = capUpper.Count > 1 ? leaf.PrefixLength : 0;
                if (IndexEntryPayloadBytes(capUpper, capUpperPrefix) <= area)
                {
                    return leafPage == physical.RootPage
                        ? SplitRoot(physical, leaf, capLower, 0, capUpper, capUpperPrefix, allocator, seen, edits, out failure, copyLower: true, copyUpper: true)
                        : SplitLeaf(physical, leafPage, leaf, capLower, 0, capUpper, capUpperPrefix, newEntry, allocator, seen, edits, descentPath, out failure);
                }
            }
        }
        List<byte[]> all = [.. entries];
        int insertAt = all.FindIndex(e => IndexKeys.Compare(e, newEntry) > 0);
        all.Insert(insertAt < 0 ? all.Count : insertAt, newEntry);
        int entryAreaBytes = _d.IndexPage.EntryAreaBytes;
        int rowIdBytes = _d.IndexPage.LeafTrailerBytes;
        if (TryPickLeafSplit(all, entryAreaBytes, rowIdBytes, out int splitAt, out int genLowerPrefix, out int genUpperPrefix))
        {
            List<byte[]> genLower = all.GetRange(0, splitAt);
            List<byte[]> genUpper = all.GetRange(splitAt, all.Count - splitAt);
            bool genJoinsLower = insertAt >= 0 && insertAt < splitAt;
            return leafPage == physical.RootPage
                ? SplitRoot(physical, leaf, genLower, genLowerPrefix, genUpper, genUpperPrefix, allocator, seen, edits, out failure, copyLower: true, copyUpper: genJoinsLower)
                : SplitLeaf(physical, leafPage, leaf, genLower, genLowerPrefix, genUpper, genUpperPrefix, newEntry, allocator, seen, edits, descentPath, out failure);
        }
        if (!TryPartitionLeafEntries(all, entryAreaBytes, rowIdBytes, out List<LeafPartition> parts))
        {
            failure = $"the {all.Count} entries on leaf {leafPage} cannot fit into split leaves";
            return false;
        }
        return leafPage == physical.RootPage
            ? SplitRootMulti(physical, leaf, all, parts, allocator, seen, edits, out failure)
            : SplitLeafMulti(physical, leafPage, leaf, all, parts, allocator, seen, edits, descentPath, out failure);
    }

    internal readonly record struct LeafPartition(int Start, int Count, int PrefixLength);

    private static int IndexEntryPayloadBytes(IReadOnlyList<byte[]> entries, int prefixLength)
    {
        int used = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            used += i == 0 ? entries[i].Length : entries[i].Length - prefixLength;
        }
        return used;
    }

    internal static bool TryPickLeafSplit(
        IReadOnlyList<byte[]> sortedEntries,
        int entryAreaBytes,
        int rowIdBytes,
        out int splitAt,
        out int lowerPrefix,
        out int upperPrefix)
    {
        // Two-tier prefix policy (II-05 §9; W-05/growth-structural-closure; gqv4):
        // 1. Prefer the key-only prefix cap (entry.Length - rowIdBytes, excluding the 4-byte [u24BE page, u8 slot]
        //    RowId trailer in both standard ACCDB and 64 GiB Large-File Mode per A-04 §§1.2, 4.1) so duplicate-key
        //    inserts across data pages keep sharing the stored prefix whenever a 2-way split fits.
        // 2. If no 2-way split fits under the key-only cap (e.g., tightly compressed 1,802-entry Date leaves whose
        //    stored prefix overlaps high RowId bytes), fall back to full CommonPrefixLength (up to min(len) - 1).
        if (TryPickLeafSplitRange(sortedEntries, 0, sortedEntries.Count, entryAreaBytes, rowIdBytes, out splitAt, out lowerPrefix, out upperPrefix))
        {
            return true;
        }
        return rowIdBytes > 1
            && TryPickLeafSplitRange(sortedEntries, 0, sortedEntries.Count, entryAreaBytes, suffixReserveBytes: 1, out splitAt, out lowerPrefix, out upperPrefix);
    }

    private static bool TryPickLeafSplitRange(
        IReadOnlyList<byte[]> sortedEntries,
        int rangeStart,
        int rangeCount,
        int entryAreaBytes,
        int suffixReserveBytes,
        out int splitAt,
        out int lowerPrefix,
        out int upperPrefix)
    {
        splitAt = 0;
        lowerPrefix = 0;
        upperPrefix = 0;
        if (rangeCount < 2)
        {
            return false;
        }
        int reserve = Math.Max(1, suffixReserveBytes);
        int[] prefLen = new int[rangeCount];
        byte[] first = sortedEntries[rangeStart];
        int p = Math.Max(0, first.Length - reserve);
        prefLen[0] = p;
        for (int i = 1; i < rangeCount; i++)
        {
            byte[] entry = sortedEntries[rangeStart + i];
            int cap = Math.Max(0, entry.Length - reserve);
            p = Math.Min(p, Math.Min(cap, first.AsSpan(0, p).CommonPrefixLength(entry)));
            prefLen[i] = p;
        }
        int[] sufLen = new int[rangeCount];
        byte[] last = sortedEntries[rangeStart + rangeCount - 1];
        p = Math.Max(0, last.Length - reserve);
        sufLen[rangeCount - 1] = p;
        for (int i = rangeCount - 2; i >= 0; i--)
        {
            byte[] entry = sortedEntries[rangeStart + i];
            int cap = Math.Max(0, entry.Length - reserve);
            p = Math.Min(p, Math.Min(cap, last.AsSpan(0, p).CommonPrefixLength(entry)));
            sufLen[i] = p;
        }
        int[] sumLen = new int[rangeCount + 1];
        for (int i = 0; i < rangeCount; i++)
        {
            sumLen[i + 1] = sumLen[i] + sortedEntries[rangeStart + i].Length;
        }
        int bestDiff = int.MaxValue;
        int bestMidDist = int.MaxValue;
        int midTarget = rangeCount / 2;
        bool found = false;
        for (int s = 1; s < rangeCount; s++)
        {
            int lp = s == 1 ? 0 : prefLen[s - 1];
            int up = (rangeCount - s) == 1 ? 0 : sufLen[s];
            int lowerUsed = sumLen[s] - ((s - 1) * lp);
            int upperUsed = (sumLen[rangeCount] - sumLen[s]) - ((rangeCount - s - 1) * up);
            if (lowerUsed > entryAreaBytes || upperUsed > entryAreaBytes)
            {
                continue;
            }
            int diff = Math.Abs(lowerUsed - upperUsed);
            int midDist = Math.Abs(s - midTarget);
            if (!found || diff < bestDiff || (diff == bestDiff && midDist < bestMidDist))
            {
                found = true;
                bestDiff = diff;
                bestMidDist = midDist;
                splitAt = s;
                lowerPrefix = lp;
                upperPrefix = up;
            }
        }
        return found;
    }

    internal static bool TryPartitionLeafEntries(
        IReadOnlyList<byte[]> sortedEntries,
        int entryAreaBytes,
        int rowIdBytes,
        out List<LeafPartition> partitions)
    {
        partitions = [];
        int m = sortedEntries.Count;
        if (m < 2)
        {
            return false;
        }
        for (int i = 0; i < m; i++)
        {
            if (sortedEntries[i].Length == 0 || sortedEntries[i].Length > entryAreaBytes)
            {
                return false;
            }
        }
        if (!TryGreedyPartitionLeafEntries(sortedEntries, entryAreaBytes, suffixReserveBytes: 1, out List<LeafPartition> fullParts))
        {
            return false;
        }
        List<LeafPartition>? keyParts = null;
        bool useKeyOnlyTier = rowIdBytes > 1
            && TryGreedyPartitionLeafEntries(sortedEntries, entryAreaBytes, suffixReserveBytes: rowIdBytes, out keyParts)
            && keyParts.Count <= fullParts.Count;
        List<LeafPartition> chosen = useKeyOnlyTier ? keyParts! : fullParts;
        if (chosen.Count < 2)
        {
            if (!TryPickLeafSplit(sortedEntries, entryAreaBytes, rowIdBytes, out int splitAt, out int lp, out int up))
            {
                return false;
            }
            partitions =
            [
                new LeafPartition(0, splitAt, lp),
                new LeafPartition(splitAt, m - splitAt, up),
            ];
            return true;
        }
        int reserveForRebalance = useKeyOnlyTier ? rowIdBytes : 1;
        for (int i = chosen.Count - 2; i >= 0; i--)
        {
            LeafPartition left = chosen[i];
            LeafPartition right = chosen[i + 1];
            int combinedStart = left.Start;
            int combinedCount = left.Count + right.Count;
            bool rebalanced = TryPickLeafSplitRange(
                sortedEntries,
                combinedStart,
                combinedCount,
                entryAreaBytes,
                rowIdBytes,
                out int splitAt,
                out int lp,
                out int up);
            if (!rebalanced && reserveForRebalance == 1)
            {
                rebalanced = TryPickLeafSplitRange(
                    sortedEntries,
                    combinedStart,
                    combinedCount,
                    entryAreaBytes,
                    suffixReserveBytes: 1,
                    out splitAt,
                    out lp,
                    out up);
            }
            if (rebalanced)
            {
                chosen[i] = new LeafPartition(combinedStart, splitAt, lp);
                chosen[i + 1] = new LeafPartition(combinedStart + splitAt, combinedCount - splitAt, up);
            }
        }
        if (!useKeyOnlyTier && rowIdBytes > 1)
        {
            for (int i = 0; i < chosen.Count; i++)
            {
                LeafPartition part = chosen[i];
                if (part.Count <= 1)
                {
                    if (part.PrefixLength != 0)
                    {
                        chosen[i] = part with { PrefixLength = 0 };
                    }
                    continue;
                }
                int keyPrefix = ComputeRangePrefix(sortedEntries, part.Start, part.Count, rowIdBytes);
                if (keyPrefix < part.PrefixLength && ComputeRangePayloadBytes(sortedEntries, part.Start, part.Count, keyPrefix) <= entryAreaBytes)
                {
                    chosen[i] = part with { PrefixLength = keyPrefix };
                }
            }
        }
        partitions = chosen;
        return true;
    }

    private static bool TryGreedyPartitionLeafEntries(
        IReadOnlyList<byte[]> sortedEntries,
        int entryAreaBytes,
        int suffixReserveBytes,
        out List<LeafPartition> partitions)
    {
        partitions = [];
        int m = sortedEntries.Count;
        int reserve = Math.Max(1, suffixReserveBytes);
        int start = 0;
        while (start < m)
        {
            byte[] first = sortedEntries[start];
            if (first.Length > entryAreaBytes)
            {
                partitions.Clear();
                return false;
            }
            int sumLen = first.Length;
            int prefix = Math.Max(0, first.Length - reserve);
            int bestCount = 1;
            int bestPrefix = 0;
            for (int end = start + 1; end < m; end++)
            {
                byte[] entry = sortedEntries[end];
                int cap = Math.Max(0, entry.Length - reserve);
                int nextPrefix = Math.Min(prefix, Math.Min(cap, first.AsSpan(0, prefix).CommonPrefixLength(entry)));
                int nextSumLen = sumLen + entry.Length;
                int count = end - start + 1;
                int used = nextSumLen - ((count - 1) * nextPrefix);
                if (used > entryAreaBytes)
                {
                    break;
                }
                prefix = nextPrefix;
                sumLen = nextSumLen;
                bestCount = count;
                bestPrefix = nextPrefix;
            }
            partitions.Add(new LeafPartition(start, bestCount, bestCount == 1 ? 0 : bestPrefix));
            start += bestCount;
        }
        return partitions.Count > 0;
    }

    private static int ComputeRangePrefix(IReadOnlyList<byte[]> sortedEntries, int start, int count, int suffixReserveBytes)
    {
        if (count <= 1)
        {
            return 0;
        }
        int reserve = Math.Max(1, suffixReserveBytes);
        byte[] first = sortedEntries[start];
        int p = Math.Max(0, first.Length - reserve);
        for (int i = 1; i < count; i++)
        {
            byte[] entry = sortedEntries[start + i];
            int cap = Math.Max(0, entry.Length - reserve);
            p = Math.Min(p, Math.Min(cap, first.AsSpan(0, p).CommonPrefixLength(entry)));
        }
        return p;
    }

    private static int ComputeRangePayloadBytes(IReadOnlyList<byte[]> sortedEntries, int start, int count, int prefixLength)
    {
        int used = 0;
        for (int i = 0; i < count; i++)
        {
            used += i == 0 ? sortedEntries[start + i].Length : sortedEntries[start + i].Length - prefixLength;
        }
        return used;
    }

    private static bool TryPickInteriorSplit(
        IReadOnlyList<byte[]> entries,
        int entryAreaBytes,
        int parentPrefix,
        int uncoveredAt,
        out int mid,
        out int leftPrefix,
        out int rightPrefix)
    {
        int m = entries.Count;
        mid = 0;
        leftPrefix = 0;
        rightPrefix = 0;
        if (m < 2)
        {
            return false;
        }
        int[] sumLen = new int[m + 1];
        for (int i = 0; i < m; i++)
        {
            sumLen[i + 1] = sumLen[i] + entries[i].Length;
        }
        int bestDiff = int.MaxValue;
        int bestMidDist = int.MaxValue;
        int midTarget = m / 2;
        bool found = false;
        int start = m >= 3 ? 1 : 0;
        int end = m >= 3 ? m - 1 : m;
        for (int s = start; s < end; s++)
        {
            int rightCount = m - (s + 1);
            int lp = parentPrefix > 0
                && s > 0
                && (uncoveredAt < 0 || uncoveredAt >= s)
                && AllShareInteriorPrefix(entries, 0, s, parentPrefix)
                ? parentPrefix
                : 0;
            int rp = parentPrefix > 0
                && rightCount > 0
                && (uncoveredAt < 0 || uncoveredAt <= s)
                && AllShareInteriorPrefix(entries, s + 1, rightCount, parentPrefix)
                ? parentPrefix
                : 0;
            int leftBytes = s == 0 ? 0 : sumLen[s] - ((s - 1) * lp);
            int rightBytes = rightCount == 0 ? 0 : (sumLen[m] - sumLen[s + 1]) - ((rightCount - 1) * rp);
            if (leftBytes > entryAreaBytes || rightBytes > entryAreaBytes)
            {
                continue;
            }
            int diff = Math.Abs(leftBytes - rightBytes);
            int midDist = Math.Abs(s - midTarget);
            if (!found || diff < bestDiff || (diff == bestDiff && midDist < bestMidDist))
            {
                found = true;
                bestDiff = diff;
                bestMidDist = midDist;
                mid = s;
                leftPrefix = lp;
                rightPrefix = rp;
            }
        }
        return found;
    }

    /// <summary>
    /// The bytes a new leaf of a split starts from. In a halving split the new page of the half without the new entry is a
    /// copy of the full leaf's entry area, so past its payload it keeps the full leaf's entry bytes at their old offsets
    /// (evidence/r-q17-growth/split-long-descending-sync page 49, keys 900..1200 past its 301 entries; split-ix-mid-insert-302
    /// page 122, the lower half, against page 123, the half holding key 302, zero past its payload); the half with the new
    /// entry, and an append's new rightmost leaf (evidence/r-q7-index-prefix/long-split page 49), start blank. Then the
    /// leaf header: kind, peers, no tail child, level 0.
    /// </summary>
    private byte[] NewLeafBytes(ReadOnlySpan<byte> full, uint owner, bool copy)
    {
        byte[] bytes = new byte[_d.PageSize];
        IndexPages.InitializeLeaf(bytes, owner, _d);
        if (copy)
        {
            IndexPageRules r = _d.IndexPage;
            full.Slice(r.EntryAreaOffset, r.EntryAreaBytes).CopyTo(bytes.AsSpan(r.EntryAreaOffset, r.EntryAreaBytes));
        }
        return bytes;
    }

    /// <summary>A root leaf split: the halves on two newly taken pages, the lower on the lower page, and the root above them.</summary>
    private bool SplitRoot(PhysicalIndex physical, IndexPage root, List<byte[]> lower, int lowerPrefix, List<byte[]> upper, int upperPrefix, PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> edits, out string? failure, bool copyLower = false, bool copyUpper = false)
    {
        byte[]? fullRaw = ReadEffectivePage(physical.RootPage, seen, edits);
        if (fullRaw is null)
        {
            failure = $"root {physical.RootPage} could not be pinned";
            return false;
        }
        if (NewLeaf(physical, allocator, seen, edits, out failure) is not { } left || NewLeaf(physical, allocator, seen, edits, out failure) is not { } right)
        {
            return false;
        }
        byte[] leftBytes = NewLeafBytes(fullRaw, root.Owner, copyLower);
        IndexPages.SetPeers(leftBytes, 0, right, _d);
        byte[] rightBytes = NewLeafBytes(fullRaw, root.Owner, copyUpper);
        IndexPages.SetPeers(rightBytes, left, 0, _d);
        if (!IndexPages.TryWriteEntries(leftBytes, lower, lowerPrefix, _d, out failure) || !IndexPages.TryWriteEntries(rightBytes, upper, upperPrefix, _d, out failure))
        {
            failure = $"the split leaves: {failure}";
            return false;
        }
        byte[] rootBytes = fullRaw.ToArray();
        if (!IndexPages.TryMakeInterior(rootBytes, [IndexPages.InteriorEntry(lower[^1], left)], right, 1, _d, out failure))
        {
            failure = $"the root: {failure}";
            return false;
        }
        edits.Add(new PageEdit(left, new WholePage(leftBytes), PageRole.Index));
        edits.Add(new PageEdit(right, new WholePage(rightBytes), PageRole.Index));
        edits.Add(new PageEdit(physical.RootPage, new WholePage(rootBytes), PageRole.Index));
        return true;
    }

    /// <summary>
    /// A leaf split under its parent interior node (and splitting ancestor interior nodes recursively up to the root):
    /// the lower half stays on the leaf, the upper half goes to a new page linked after it, and the parent names both.
    /// </summary>
    private bool SplitLeaf(PhysicalIndex physical, uint leafPage, IndexPage leaf, List<byte[]> lower, int lowerPrefix, List<byte[]> upper, int upperPrefix, byte[] newEntry, PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> edits, IReadOnlyList<uint>? descentPath, out string? failure)
    {
        IReadOnlyList<uint>? path = descentPath;
        if (path is null || path.Count < 2 || path[^1] != leafPage)
        {
            byte[]? hint = lower.Count > 0 ? lower[0] : (upper.Count > 0 ? upper[0] : null);
            if (!FindPathToIndexPage(physical, leafPage, hint, seen, edits, out List<uint> foundPath, out failure) || foundPath.Count < 2)
            {
                failure ??= $"parent of leaf {leafPage} could not be located";
                return false;
            }
            path = foundPath;
        }
        byte[]? leafRaw = ReadEffectivePage(leafPage, seen, edits);
        if (leafRaw is null)
        {
            failure = $"leaf {leafPage} could not be pinned";
            return false;
        }
        if (NewLeaf(physical, allocator, seen, edits, out failure) is not { } added)
        {
            return false;
        }
        byte[] kept = leafRaw.ToArray();
        IndexPages.SetPeers(kept, leaf.PreviousPeer, added, _d);
        byte[] addedBytes = NewLeafBytes(leafRaw, leaf.Owner, copy: !upper.Contains(newEntry));
        IndexPages.SetPeers(addedBytes, leafPage, leaf.NextPeer, _d);
        if (!IndexPages.TryWriteEntries(kept, lower, lowerPrefix, _d, out failure) || !IndexPages.TryWriteEntries(addedBytes, upper, upperPrefix, _d, out failure))
        {
            failure = $"the split leaves: {failure}";
            return false;
        }
        edits.Add(new PageEdit(leafPage, new WholePage(kept), PageRole.Index));
        edits.Add(new PageEdit(added, new WholePage(addedBytes), PageRole.Index));
        if (leaf.NextPeer != 0)
        {
            edits.Add(new PageEdit(leaf.NextPeer, new BytePatch(_d.IndexPage.PreviousPeer.Offset, LittleEndian(added, _d.IndexPage.PreviousPeer.Width)), PageRole.Index));
        }
        byte[] lowerFence = IndexPages.InteriorEntry(lower[^1], leafPage);
        return InsertIntoInterior(physical, path, path.Count - 2, leafPage, lowerFence, added, allocator, seen, edits, out failure);
    }

    /// <summary>
    /// General <c>K &gt;= 2</c> root-leaf split (W-05/growth-structural-closure; gqv4): allocates <c>K</c> new leaf
    /// pages linked in peer order and rewrites <see cref="PhysicalIndex.RootPage"/> as a level-1 interior page holding
    /// the <c>K - 1</c> separators (cascading via <see cref="InsertIntoInterior"/> if the separators exceed one page).
    /// </summary>
    internal bool SplitRootMulti(
        PhysicalIndex physical,
        IndexPage root,
        List<byte[]> all,
        IReadOnlyList<LeafPartition> parts,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out string? failure)
    {
        failure = null;
        byte[]? fullRaw = ReadEffectivePage(physical.RootPage, seen, edits);
        if (fullRaw is null)
        {
            failure = $"root {physical.RootPage} could not be pinned";
            return false;
        }
        int k = parts.Count;
        if (k < 2)
        {
            failure = $"root split requires at least 2 partitions, got {k}";
            return false;
        }
        uint[] leafPages = new uint[k];
        for (int i = 0; i < k; i++)
        {
            if (NewLeaf(physical, allocator, seen, edits, out failure) is not { } page)
            {
                return false;
            }
            leafPages[i] = page;
        }
        for (int i = 0; i < k; i++)
        {
            LeafPartition part = parts[i];
            List<byte[]> partEntries = all.GetRange(part.Start, part.Count);
            byte[] leafBytes = NewLeafBytes(fullRaw, root.Owner, copy: false);
            IndexPages.SetPeers(leafBytes, i == 0 ? 0u : leafPages[i - 1], i == k - 1 ? 0u : leafPages[i + 1], _d);
            if (!IndexPages.TryWriteEntries(leafBytes, partEntries, part.PrefixLength, _d, out failure))
            {
                failure = $"the split leaf {i}: {failure}";
                return false;
            }
            edits.Add(new PageEdit(leafPages[i], new WholePage(leafBytes), PageRole.Index));
        }
        List<byte[]> separators = new(k - 1);
        for (int i = 0; i < k - 1; i++)
        {
            LeafPartition part = parts[i];
            byte[] lastEntry = all[part.Start + part.Count - 1];
            separators.Add(IndexPages.InteriorEntry(lastEntry, leafPages[i]));
        }
        byte[] rootBytes = fullRaw.ToArray();
        if (IndexPages.TryMakeInterior(rootBytes, separators, leafPages[k - 1], 1, _d, out failure))
        {
            edits.Add(new PageEdit(physical.RootPage, new WholePage(rootBytes), PageRole.Index));
            return true;
        }
        // Fallback when K - 1 separators exceed one interior page: seed with the first separator and cascade the rest.
        rootBytes = fullRaw.ToArray();
        if (!IndexPages.TryMakeInterior(rootBytes, [separators[0]], leafPages[1], 1, _d, out failure))
        {
            failure = $"the root: {failure}";
            return false;
        }
        edits.Add(new PageEdit(physical.RootPage, new WholePage(rootBytes), PageRole.Index));
        for (int i = 1; i < k - 1; i++)
        {
            byte[] hintEntry = all[parts[i].Start];
            if (!FindPathToIndexPage(physical, leafPages[i], hintEntry, seen, edits, out List<uint> stepPath, out failure) || stepPath.Count < 2)
            {
                failure ??= $"parent of split leaf {leafPages[i]} could not be located";
                return false;
            }
            if (!InsertIntoInterior(physical, stepPath, stepPath.Count - 2, leafPages[i], separators[i], leafPages[i + 1], allocator, seen, edits, out failure))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// General <c>K &gt;= 2</c> non-root leaf split (W-05/growth-structural-closure; gqv4): keeps partition 0 on
    /// <paramref name="leafPage"/>, allocates <c>K - 1</c> new leaves linked in peer order (updating the old
    /// <see cref="IndexPage.NextPeer"/>'s <c>PreviousPeer</c> to the last new leaf), and inserts each of the
    /// <c>K - 1</c> separators sequentially into the parent interior chain (re-resolving the live ancestor path after
    /// each step so mid-split parent or root interior splits are tracked cleanly).
    /// </summary>
    internal bool SplitLeafMulti(
        PhysicalIndex physical,
        uint leafPage,
        IndexPage leaf,
        List<byte[]> all,
        IReadOnlyList<LeafPartition> parts,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        IReadOnlyList<uint>? descentPath,
        out string? failure)
    {
        failure = null;
        int k = parts.Count;
        if (k < 2)
        {
            failure = $"leaf split requires at least 2 partitions, got {k}";
            return false;
        }
        IReadOnlyList<uint>? initialPath = descentPath;
        if (initialPath is null || initialPath.Count < 2 || initialPath[^1] != leafPage)
        {
            byte[]? hint = all.Count > 0 ? all[0] : null;
            if (!FindPathToIndexPage(physical, leafPage, hint, seen, edits, out List<uint> foundPath, out failure) || foundPath.Count < 2)
            {
                failure ??= $"parent of leaf {leafPage} could not be located";
                return false;
            }
            initialPath = foundPath;
        }
        byte[]? leafRaw = ReadEffectivePage(leafPage, seen, edits);
        if (leafRaw is null)
        {
            failure = $"leaf {leafPage} could not be pinned";
            return false;
        }
        uint[] leafPages = new uint[k];
        leafPages[0] = leafPage;
        for (int i = 1; i < k; i++)
        {
            if (NewLeaf(physical, allocator, seen, edits, out failure) is not { } added)
            {
                return false;
            }
            leafPages[i] = added;
        }
        for (int i = 0; i < k; i++)
        {
            LeafPartition part = parts[i];
            List<byte[]> partEntries = all.GetRange(part.Start, part.Count);
            byte[] pageBytes = i == 0 ? leafRaw.ToArray() : NewLeafBytes(leafRaw, leaf.Owner, copy: false);
            uint prevPeer = i == 0 ? leaf.PreviousPeer : leafPages[i - 1];
            uint nextPeer = i == k - 1 ? leaf.NextPeer : leafPages[i + 1];
            IndexPages.SetPeers(pageBytes, prevPeer, nextPeer, _d);
            if (!IndexPages.TryWriteEntries(pageBytes, partEntries, part.PrefixLength, _d, out failure))
            {
                failure = $"the split leaf {i}: {failure}";
                return false;
            }
            edits.Add(new PageEdit(leafPages[i], new WholePage(pageBytes), PageRole.Index));
        }
        if (leaf.NextPeer != 0)
        {
            edits.Add(new PageEdit(leaf.NextPeer, new BytePatch(_d.IndexPage.PreviousPeer.Offset, LittleEndian(leafPages[k - 1], _d.IndexPage.PreviousPeer.Width)), PageRole.Index));
        }
        for (int i = 0; i < k - 1; i++)
        {
            IReadOnlyList<uint> stepPath;
            if (i == 0)
            {
                stepPath = initialPath;
            }
            else
            {
                byte[] hintEntry = all[parts[i].Start];
                if (!FindPathToIndexPage(physical, leafPages[i], hintEntry, seen, edits, out List<uint> refreshedPath, out failure) || refreshedPath.Count < 2)
                {
                    failure ??= $"parent of split leaf {leafPages[i]} could not be located";
                    return false;
                }
                stepPath = refreshedPath;
            }
            LeafPartition part = parts[i];
            byte[] separator = IndexPages.InteriorEntry(all[part.Start + part.Count - 1], leafPages[i]);
            if (!InsertIntoInterior(physical, stepPath, stepPath.Count - 2, leafPages[i], separator, leafPages[i + 1], allocator, seen, edits, out failure))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Zero-allocation span-based B-tree descent + leaf delete analysis for <see cref="CompileDelete"/>
    /// (W-01/perf Wave 13B, Wave 19B): descends using <see cref="PinLeaseResult"/> and stack-allocated boundary arrays,
    /// validates TableDef ownership and physical index OwnedMap membership, confirms binary-search membership, and
    /// reuses the scanned boundary array directly in <see cref="IndexEntryDelete.TryValidateDeleteFromBoundaries"/>
    /// for shared first-match and strict surviving-entry validation. Returns <see langword="false"/> to fall back to
    /// <see cref="IndexNavigator.FindEntry"/> whenever the direct landing misses (e.g. duplicate-spanning leaves) or
    /// encounters any structural anomaly so exact error strings are preserved.
    /// </summary>
    [SkipLocalsInit]
    private bool TryFindAndAnalyzeDeleteLeafFast(
        PhysicalIndex physical,
        ReadOnlySpan<byte> oldKey,
        ReadOnlySpan<byte> oldEntry,
        PrivateOverlay? seen,
        out uint leafPage,
        out int leafEntryCount,
        out IndexPage? emptyLeafDecoded)
    {
        leafPage = 0;
        leafEntryCount = 0;
        emptyLeafDecoded = null;
        PageSource source = Seen(seen);
        IndexPageRules r = _d.IndexPage;
        RowLocator effectiveOwned = physical.OwnedMap.Page != 0
            ? UsageMapRelocator.ResolveEffectiveIndexOwnedMap(_table.FirstPage, physical.Number, physical.OwnedMap, source, _d)
            : default;
        Span<int> ends = stackalloc int[4096];
        var visited = new VisitedSet<uint>(stackalloc uint[64]);
        uint page = physical.RootPage;
        while (true)
        {
            if (!visited.Add(page))
            {
                return false;
            }
            if (page != physical.RootPage && effectiveOwned.Page != 0)
            {
                if (!UsageMaps.ContainsPage(source, _d, effectiveOwned, page, out _, out TraversalFailure? ownFail) || ownFail is not null)
                {
                    return false;
                }
            }
            using PinLeaseResult pin = source.PinLease(page);
            if (!pin.Succeeded || pin.Bytes.Length != _d.PageSize)
            {
                return false;
            }
            if (!IndexEntryInsert.TryScanBoundaries(pin.Bytes, _d, ends, out int count, out int prefixLength, out bool isLeaf, out _))
            {
                return false;
            }
            if ((uint)r.Owner.Read(pin.Bytes) != _table.FirstPage)
            {
                return false;
            }
            ReadOnlySpan<byte> area = pin.Bytes.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
            if (isLeaf)
            {
                // Require binary search to land directly on oldEntry (matching IndexNavigator.FindEntry) so an
                // out-of-order damaged leaf cannot silently succeed via TryAnalyzeLeafDelete's linear scan (Astra M2).
                int leafLow = 0, leafHigh = count;
                while (leafLow < leafHigh)
                {
                    int mid = leafLow + ((leafHigh - leafLow) / 2);
                    if (IndexEntryInsert.CompareEntryWithoutTrailer(area, ends, prefixLength, mid, 0, oldEntry) >= 0)
                    {
                        leafHigh = mid;
                    }
                    else
                    {
                        leafLow = mid + 1;
                    }
                }
                if (count == 0 || oldEntry.Length == 0 || leafLow >= count || IndexEntryInsert.CompareEntryWithoutTrailer(area, ends, prefixLength, leafLow, 0, oldEntry) != 0)
                {
                    return false;
                }
                // Reuse the already-scanned boundary array ends[0..count) via the shared post-boundary-scan validator
                // (Wave 19B), preserving exact first-match membership and strict surviving-entry ordering semantics.
                if (!IndexEntryDelete.TryValidateDeleteFromBoundaries(pin.Bytes, ends, count, prefixLength, oldEntry, _d, out _, out _, out _))
                {
                    return false;
                }
                leafEntryCount = count;
                if (page != physical.RootPage && leafEntryCount <= 1)
                {
                    emptyLeafDecoded = IndexPages.Decode(pin.Bytes, _d, out _);
                    if (emptyLeafDecoded is null || !emptyLeafDecoded.IsLeaf)
                    {
                        return false;
                    }
                }
                leafPage = page;
                return true;
            }
            int low = 0, high = count;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                int cmp = IndexEntryInsert.CompareEntryWithoutTrailer(area, ends, prefixLength, mid, 4, oldEntry);
                if (cmp < 0
                    && IndexEntryInsert.ReadBigEndianBytesBeforeTrailerUInt32(area, ends, prefixLength, mid, 8) == 0
                    && IndexEntryInsert.CompareEntryWithoutTrailer(area, ends, prefixLength, mid, 8, oldKey) == 0)
                {
                    cmp = 0;
                }
                if (cmp >= 0)
                {
                    high = mid;
                }
                else
                {
                    low = mid + 1;
                }
            }
            uint next;
            if (low < count)
            {
                next = IndexEntryInsert.ReadBigEndianTrailerUInt32(area, ends, prefixLength, low);
            }
            else
            {
                uint tail = (uint)r.TailChild.Read(pin.Bytes);
                next = tail != 0 ? tail : (count > 0 ? IndexEntryInsert.ReadBigEndianTrailerUInt32(area, ends, prefixLength, count - 1) : 0);
            }
            if (next == 0)
            {
                return false;
            }
            page = next;
        }
    }

    [SkipLocalsInit]
    private uint? LeafForInsert(PhysicalIndex physical, byte[] newEntry, PrivateOverlay? seen, out string? failure)
    {
        uint page = physical.RootPage;
        IndexPageRules r = _d.IndexPage;
        Span<int> ends = stackalloc int[4096];
        PageSource source = Seen(seen);
        for (int depth = 0; depth < 16; depth++)
        {
            using PinLeaseResult pin = source.PinLease(page);
            if (!pin.Succeeded || pin.Bytes.Length != _d.PageSize)
            {
                failure = $"index page {page} cannot be read";
                return null;
            }
            byte kind = pin.Bytes[_d.DataPage.Kind.Offset];
            if (kind == r.LeafKind)
            {
                failure = null;
                return page;
            }
            if (kind != r.InteriorKind
                || !IndexEntryInsert.TryScanBoundaries(pin.Bytes, _d, ends, out int count, out int prefixLength, out _, out _))
            {
                failure = $"index page {page} cannot be read";
                return null;
            }
            ReadOnlySpan<byte> area = pin.Bytes.Slice(r.EntryAreaOffset, r.EntryAreaBytes);
            int low = 0, high = count;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                if (IndexEntryInsert.CompareEntryWithoutTrailer(area, ends, prefixLength, mid, 4, newEntry) >= 0)
                {
                    high = mid;
                }
                else
                {
                    low = mid + 1;
                }
            }
            uint next;
            if (low < count)
            {
                next = IndexEntryInsert.ReadBigEndianTrailerUInt32(area, ends, prefixLength, low);
            }
            else
            {
                uint tail = (uint)r.TailChild.Read(pin.Bytes);
                next = tail != 0 ? tail : (count > 0 ? IndexEntryInsert.ReadBigEndianTrailerUInt32(area, ends, prefixLength, count - 1) : 0);
            }
            page = next;
        }
        failure = $"the index tree under {physical.RootPage} is deeper than sixteen levels";
        return null;
    }

    [SkipLocalsInit]
    private uint? LeafForInsert(PhysicalIndex physical, byte[] newEntry, PrivateOverlay? seen, List<PageEdit>? pendingEdits, out List<uint> path, out string? failure)
    {
        path = [];
        uint page = physical.RootPage;
        IndexPageRules r = _d.IndexPage;
        Span<int> ends = stackalloc int[4096];
        for (int depth = 0; depth < 16; depth++)
        {
            path.Add(page);
            byte[]? raw = ReadEffectivePage(page, seen, pendingEdits);
            if (raw is null || !IndexEntryInsert.TryScanBoundaries(raw, _d, ends, out int count, out int prefixLength, out bool isLeaf, out _))
            {
                failure = $"index page {page} cannot be read";
                return null;
            }
            if (isLeaf)
            {
                failure = null;
                return page;
            }
            ReadOnlySpan<byte> area = raw.AsSpan(r.EntryAreaOffset, r.EntryAreaBytes);
            int low = 0, high = count;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                if (IndexEntryInsert.CompareEntryWithoutTrailer(area, ends, prefixLength, mid, 4, newEntry) >= 0)
                {
                    high = mid;
                }
                else
                {
                    low = mid + 1;
                }
            }
            uint next;
            if (low < count)
            {
                next = IndexEntryInsert.ReadBigEndianTrailerUInt32(area, ends, prefixLength, low);
            }
            else
            {
                uint tail = (uint)r.TailChild.Read(raw);
                next = tail != 0 ? tail : (count > 0 ? IndexEntryInsert.ReadBigEndianTrailerUInt32(area, ends, prefixLength, count - 1) : 0);
            }
            page = next;
        }
        failure = $"the index tree under {physical.RootPage} is deeper than sixteen levels";
        return null;
    }

    /// <summary>The child page an intermediate entry names: its last four bytes, big-endian (II-05 §3.1).</summary>
    private static uint ChildOf(byte[] interiorEntry) =>
        (uint)((interiorEntry[^4] << 24) | (interiorEntry[^3] << 16) | (interiorEntry[^2] << 8) | interiorEntry[^1]);

    private bool NewRightmostLeaf(PhysicalIndex physical, uint leafPage, IndexPage leaf, byte[][] entries, byte[] newEntry, PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> edits, IReadOnlyList<uint>? descentPath, out string? failure)
    {
        IReadOnlyList<uint>? path = descentPath;
        if (path is null || path.Count < 2 || path[^1] != leafPage)
        {
            if (!FindPathToIndexPage(physical, leafPage, entries[0], seen, edits, out List<uint> foundPath, out failure) || foundPath.Count < 2)
            {
                failure ??= $"parent of leaf {leafPage} could not be located";
                return false;
            }
            path = foundPath;
        }
        if (NewLeaf(physical, allocator, seen, edits, out failure) is not { } added)
        {
            return false;
        }
        byte[] addedBytes = new byte[_d.PageSize];
        IndexPages.InitializeLeaf(addedBytes, leaf.Owner, _d);
        IndexPages.SetPeers(addedBytes, leafPage, 0, _d);
        if (!IndexPages.TryWriteEntries(addedBytes, [newEntry], 0, _d, out failure))
        {
            return false;
        }
        edits.Add(new PageEdit(added, new WholePage(addedBytes), PageRole.Index));
        edits.Add(new PageEdit(leafPage, new BytePatch(_d.IndexPage.NextPeer.Offset, LittleEndian(added, _d.IndexPage.NextPeer.Width)), PageRole.Index));
        byte[] lowerFence = IndexPages.InteriorEntry(entries[^1], leafPage);
        return InsertIntoInterior(physical, path, path.Count - 2, leafPage, lowerFence, added, allocator, seen, edits, out failure);
    }

    private bool InsertIntoInterior(
        PhysicalIndex physical,
        IReadOnlyList<uint> ancestorPath,
        int parentIndex,
        uint existingChild,
        byte[] lowerFence,
        uint newRightChild,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out string? failure)
    {
        uint parentPage = ancestorPath[parentIndex];
        byte[]? parentRaw = ReadEffectivePage(parentPage, seen, edits);
        if (parentRaw is null || IndexPages.Decode(parentRaw, _d, out failure) is not { } parent || parent.IsLeaf)
        {
            failure = $"interior page {parentPage} cannot be read";
            return false;
        }
        List<byte[]> parentEntries = [.. IndexPages.Entries(parent)];
        int parentPrefix = parent.PrefixLength;
        bool covered = parentPrefix == 0
            || parentEntries.Count == 0
            || lowerFence.AsSpan().StartsWith(parentEntries[0].AsSpan(0, parentPrefix));
        uint tail = parent.TailChild;
        int named = parentEntries.FindIndex(e => ChildOf(e) == existingChild);
        bool appendedToTail = false;
        int insertedAt;
        if (named >= 0)
        {
            // The old fence keeps its key, even one a delete left stale, and names the new page (split-inner-below).
            byte[] moved = [.. parentEntries[named]];
            moved[^4] = (byte)(newRightChild >> 24);
            moved[^3] = (byte)(newRightChild >> 16);
            moved[^2] = (byte)(newRightChild >> 8);
            moved[^1] = (byte)newRightChild;
            parentEntries[named] = moved;
            parentEntries.Insert(named, lowerFence);
            insertedAt = named;
        }
        else if (tail == existingChild)
        {
            insertedAt = parentEntries.Count;
            parentEntries.Add(lowerFence);
            tail = newRightChild;
            appendedToTail = true;
        }
        else
        {
            failure = $"interior page {parentPage} does not name child {existingChild}";
            return false;
        }

        byte[] updated = parentRaw.ToArray();
        uint prevPeer = parent.PreviousPeer;
        uint nextPeer = parent.NextPeer;
        if (covered && IndexPages.TryMakeInterior(updated, parentEntries, tail, parent.Level, _d, out failure, parentPrefix))
        {
            if (parentPage != physical.RootPage)
            {
                IndexPages.SetPeers(updated, prevPeer, nextPeer, _d);
            }
            edits.Add(new PageEdit(parentPage, new WholePage(updated), PageRole.Index));
            return true;
        }

        // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 s1/s2/s3):
        // - Covered overflow (s2 p123 -> p123 + p188): both halves keep parentPrefix.
        // - Uncovered append past rightmost non-root interior tail (s3 p188 -> p188 + p203): keep the covered left
        //   entries on parentPage (prefix = parentPrefix), promote the last covered fence, and start the new rightmost
        //   interior page at prefix 0 with the uncovered tail entry.
        // - Uncovered interior insert (s1 p122 -> p122 + p145): split immediately; the half receiving lowerFence drops
        //   its prefix to 0 while the other half keeps parentPrefix, with exact per-candidate byte budgets verified in TryPickInteriorSplit.
        int mid;
        int leftPrefix;
        int rightPrefix;
        if (!covered && appendedToTail && nextPeer == 0 && parentPage != physical.RootPage && parentEntries.Count >= 3
            && AllShareInteriorPrefix(parentEntries, 0, parentEntries.Count - 2, parentPrefix))
        {
            mid = parentEntries.Count - 2;
            leftPrefix = parentPrefix;
            rightPrefix = 0;
        }
        else
        {
            int uncoveredAt = covered ? -1 : insertedAt;
            if (!TryPickInteriorSplit(parentEntries, _d.IndexPage.EntryAreaBytes, parentPrefix, uncoveredAt, out mid, out leftPrefix, out rightPrefix)
                && (parentPrefix == 0 || !TryPickInteriorSplit(parentEntries, _d.IndexPage.EntryAreaBytes, 0, -1, out mid, out leftPrefix, out rightPrefix)))
            {
                failure = $"interior page {parentPage} with {parentEntries.Count} entries cannot be split";
                return false;
            }
        }

        List<byte[]> leftEntries = [.. parentEntries.Take(mid)];
        uint leftTail = ChildOf(parentEntries[mid]);
        byte[] promotedSeparator = parentEntries[mid][..^4];
        List<byte[]> rightEntries = [.. parentEntries.Skip(mid + 1)];
        uint rightTail = tail;

        if (parentPage == physical.RootPage)
        {
            if (NewLeaf(physical, allocator, seen, edits, out failure) is not { } leftChild
                || NewLeaf(physical, allocator, seen, edits, out failure) is not { } rightChild)
            {
                return false;
            }
            byte[] leftBytes = new byte[_d.PageSize];
            IndexPages.InitializeLeaf(leftBytes, parent.Owner, _d);
            if (!IndexPages.TryMakeInterior(leftBytes, leftEntries, leftTail, parent.Level, _d, out failure, leftPrefix))
            {
                failure = $"the split left interior: {failure}";
                return false;
            }
            IndexPages.SetPeers(leftBytes, 0, rightChild, _d);

            byte[] rightBytes = new byte[_d.PageSize];
            IndexPages.InitializeLeaf(rightBytes, parent.Owner, _d);
            if (!IndexPages.TryMakeInterior(rightBytes, rightEntries, rightTail, parent.Level, _d, out failure, rightPrefix))
            {
                failure = $"the split right interior: {failure}";
                return false;
            }
            IndexPages.SetPeers(rightBytes, leftChild, 0, _d);

            byte[] newRootBytes = parentRaw.ToArray();
            if (!IndexPages.TryMakeInterior(newRootBytes, [IndexPages.InteriorEntry(promotedSeparator, leftChild)], rightChild, parent.Level + 1, _d, out failure))
            {
                failure = $"the promoted root: {failure}";
                return false;
            }
            edits.Add(new PageEdit(leftChild, new WholePage(leftBytes), PageRole.Index));
            edits.Add(new PageEdit(rightChild, new WholePage(rightBytes), PageRole.Index));
            edits.Add(new PageEdit(physical.RootPage, new WholePage(newRootBytes), PageRole.Index));
            return true;
        }

        if (parentIndex <= 0)
        {
            failure = $"non-root interior page {parentPage} has no parent in path";
            return false;
        }
        if (NewLeaf(physical, allocator, seen, edits, out failure) is not { } addedInterior)
        {
            return false;
        }
        byte[] keptBytes = parentRaw.ToArray();
        if (!IndexPages.TryMakeInterior(keptBytes, leftEntries, leftTail, parent.Level, _d, out failure, leftPrefix))
        {
            failure = $"the split kept interior: {failure}";
            return false;
        }
        IndexPages.SetPeers(keptBytes, prevPeer, addedInterior, _d);

        byte[] addedBytes = new byte[_d.PageSize];
        IndexPages.InitializeLeaf(addedBytes, parent.Owner, _d);
        if (!IndexPages.TryMakeInterior(addedBytes, rightEntries, rightTail, parent.Level, _d, out failure, rightPrefix))
        {
            failure = $"the split added interior: {failure}";
            return false;
        }
        IndexPages.SetPeers(addedBytes, parentPage, nextPeer, _d);

        edits.Add(new PageEdit(parentPage, new WholePage(keptBytes), PageRole.Index));
        edits.Add(new PageEdit(addedInterior, new WholePage(addedBytes), PageRole.Index));
        if (nextPeer != 0)
        {
            edits.Add(new PageEdit(nextPeer, new BytePatch(_d.IndexPage.PreviousPeer.Offset, LittleEndian(addedInterior, _d.IndexPage.PreviousPeer.Width)), PageRole.Index));
        }
        return InsertIntoInterior(
            physical,
            ancestorPath,
            parentIndex - 1,
            parentPage,
            IndexPages.InteriorEntry(promotedSeparator, parentPage),
            addedInterior,
            allocator,
            seen,
            edits,
            out failure);
    }

    private bool TryClearMapBitsBulk(
        RowLocator map,
        IReadOnlyList<uint> pages,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out string? failure)
    {
        failure = null;
        if (pages.Count == 0)
        {
            return true;
        }
        if (pages.Count == 1)
        {
            return TryApplyMapBit(map, pages[0], seen, edits, allocator: null, out failure, member: false);
        }
        RowLocator effectiveMap = UsageMapRelocator.ResolveEffectiveMapLocator(_table, map, _cache, _d, seen, edits);
        byte[]? mapBytes = ReadEffectivePage(effectiveMap.Page, seen, edits);
        if (mapBytes is null)
        {
            failure = $"map page {effectiveMap.Page} could not be read";
            return false;
        }
        if (DataPages.CheckedSlot(mapBytes, effectiveMap.Row, _d, out failure) is not { } slot)
        {
            return false;
        }
        MapDeclaration? decl = MapDeclaration.Decode(mapBytes.AsSpan(slot.Start, slot.Length), _d, out failure);
        if (decl is null)
        {
            return false;
        }
        MapRules m = _d.Map;
        if (decl.IsInline)
        {
            byte[] clearMasks = new byte[_d.PageSize];
            int minOff = int.MaxValue;
            int maxOff = -1;
            foreach (uint page in pages)
            {
                if (!MapPages.TryInlineBit(mapBytes, effectiveMap.Row, page, _d, out int off, out byte mask, out failure))
                {
                    return false;
                }
                clearMasks[off] |= mask;
                if (off < minOff) minOff = off;
                if (off > maxOff) maxOff = off;
            }
            if (maxOff >= minOff)
            {
                if (minOff == maxOff)
                {
                    edits.Add(new PageEdit(effectiveMap.Page, new BitDelta(minOff, 0, clearMasks[minOff]), PageRole.Map));
                }
                else
                {
                    int len = maxOff - minOff + 1;
                    byte[] emptySet = new byte[len];
                    byte[] clearSlice = new byte[len];
                    clearMasks.AsSpan(minOff, len).CopyTo(clearSlice);
                    edits.Add(new PageEdit(effectiveMap.Page, new BulkBitDelta(minOff, emptySet, clearSlice), PageRole.Map));
                }
            }
            return true;
        }

        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        int blockCount = decl.BitmapPages.Count;
        var byBlock = new List<uint>?[blockCount];
        foreach (uint page in pages)
        {
            long block64 = page / perBitmap;
            if (block64 < 0 || block64 >= blockCount || decl.BitmapPages[(int)block64] == 0)
            {
                continue;
            }
            int b = (int)block64;
            (byBlock[b] ??= []).Add(page);
        }
        byte[] blockClear = new byte[_d.PageSize];
        for (int b = 0; b < blockCount; b++)
        {
            List<uint>? bucket = byBlock[b];
            if (bucket is null || bucket.Count == 0)
            {
                continue;
            }
            uint bmpPage = decl.BitmapPages[b];
            int minOff = int.MaxValue;
            int maxOff = -1;
            long blockBase = b * perBitmap;
            foreach (uint page in bucket)
            {
                long within = page - blockBase;
                int off = m.BitmapPageBodyOffset + (int)(within / 8);
                byte mask = (byte)(1 << (int)(within % 8));
                blockClear[off] |= mask;
                if (off < minOff) minOff = off;
                if (off > maxOff) maxOff = off;
            }
            if (maxOff >= minOff)
            {
                if (minOff == maxOff)
                {
                    edits.Add(new PageEdit(bmpPage, new BitDelta(minOff, 0, blockClear[minOff]), PageRole.Map));
                }
                else
                {
                    int len = maxOff - minOff + 1;
                    byte[] emptySet = new byte[len];
                    byte[] clearSlice = new byte[len];
                    blockClear.AsSpan(minOff, len).CopyTo(clearSlice);
                    edits.Add(new PageEdit(bmpPage, new BulkBitDelta(minOff, emptySet, clearSlice), PageRole.Map));
                }
                blockClear.AsSpan(minOff, maxOff - minOff + 1).Clear();
            }
        }
        return true;
    }

    private bool FindPathToIndexPage(
        PhysicalIndex physical,
        uint targetPage,
        byte[]? hintEntry,
        PrivateOverlay? seen,
        List<PageEdit>? pendingEdits,
        out List<uint> path,
        out string? failure)
    {
        if (hintEntry is not null && LeafForInsert(physical, hintEntry, seen, pendingEdits, out List<uint> hintPath, out _) is uint landed)
        {
            if (landed == targetPage)
            {
                path = hintPath;
                failure = null;
                return true;
            }
            // A-04 §6.3 (P4): bounded right-sibling interior walk upward along hintPath before DFS fallback.
            if (hintPath.Count >= 2)
            {
                uint[] resolved = [.. hintPath];
                uint childToLocate = targetPage;
                bool matchedUpward = false;
                for (int parentIdx = resolved.Length - 2; parentIdx >= 0; parentIdx--)
                {
                    if (!TryFindChildInRightSiblingInteriors(resolved[parentIdx], childToLocate, seen, pendingEdits, out uint owningInterior))
                    {
                        break;
                    }
                    resolved[parentIdx + 1] = childToLocate;
                    if (owningInterior == resolved[parentIdx])
                    {
                        matchedUpward = true;
                        break;
                    }
                    childToLocate = owningInterior;
                }
                if (matchedUpward)
                {
                    path = [.. resolved];
                    failure = null;
                    return true;
                }
            }
        }
        path = [];
        failure = null;
        return FindPathDfs(physical.RootPage, targetPage, seen, pendingEdits, path, depth: 0);
    }

    private bool TryFindChildInRightSiblingInteriors(
        uint startInterior,
        uint targetChild,
        PrivateOverlay? seen,
        List<PageEdit>? pendingEdits,
        out uint owningInterior)
    {
        owningInterior = 0;
        uint cur = startInterior;
        for (int hops = 0; hops < 16 && cur != 0; hops++)
        {
            byte[]? raw = ReadEffectivePage(cur, seen, pendingEdits);
            if (raw is null || IndexPages.Decode(raw, _d, out _) is not { } node || node.IsLeaf)
            {
                return false;
            }
            if (node.TailChild == targetChild)
            {
                owningInterior = cur;
                return true;
            }
            foreach (byte[] fence in IndexPages.Entries(node))
            {
                if (ChildOf(fence) == targetChild)
                {
                    owningInterior = cur;
                    return true;
                }
            }
            cur = node.NextPeer;
        }
        return false;
    }

    private bool FindPathDfs(uint page, uint targetPage, PrivateOverlay? seen, List<PageEdit>? pendingEdits, List<uint> path, int depth)
    {
        if (depth >= 16)
        {
            return false;
        }
        path.Add(page);
        if (page == targetPage)
        {
            return true;
        }
        byte[]? raw = ReadEffectivePage(page, seen, pendingEdits);
        if (raw is not null && IndexPages.Decode(raw, _d, out _) is { } node && !node.IsLeaf)
        {
            foreach (byte[] fence in IndexPages.Entries(node))
            {
                uint child = ChildOf(fence);
                if (child == targetPage)
                {
                    path.Add(child);
                    return true;
                }
            }
            if (node.TailChild == targetPage)
            {
                path.Add(node.TailChild);
                return true;
            }
            foreach (byte[] fence in IndexPages.Entries(node))
            {
                if (FindPathDfs(ChildOf(fence), targetPage, seen, pendingEdits, path, depth + 1))
                {
                    return true;
                }
            }
            if (node.TailChild != 0 && FindPathDfs(node.TailChild, targetPage, seen, pendingEdits, path, depth + 1))
            {
                return true;
            }
        }
        path.RemoveAt(path.Count - 1);
        return false;
    }

    private bool UnlinkEmptyIndexLeaf(
        PhysicalIndex physical,
        uint leafPage,
        IndexPage leaf,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        List<uint>? releasedAtCloseList,
        out string? failure,
        byte[]? hintEntry = null)
    {
        int editsStart = edits.Count;
        int releasedStart = releasedAtCloseList?.Count ?? 0;
        void RollbackUnlink()
        {
            if (edits.Count > editsStart)
            {
                edits.RemoveRange(editsStart, edits.Count - editsStart);
            }
            if (releasedAtCloseList is not null && releasedAtCloseList.Count > releasedStart)
            {
                releasedAtCloseList.RemoveRange(releasedStart, releasedAtCloseList.Count - releasedStart);
            }
        }

        byte[]? hintKey = hintEntry;
        if (hintKey is null)
        {
            byte[][] leafEntries = IndexPages.Entries(leaf);
            hintKey = leafEntries.Length > 0 ? leafEntries[0] : null;
        }
        if (!FindPathToIndexPage(physical, leafPage, hintKey, seen, edits, out List<uint> path, out failure) || path.Count < 2)
        {
            failure ??= $"path to index leaf {leafPage} under root {physical.RootPage} was not found";
            return false;
        }
        if (leaf.PreviousPeer != 0)
        {
            edits.Add(new PageEdit(leaf.PreviousPeer, new BytePatch(_d.IndexPage.NextPeer.Offset, LittleEndian(leaf.NextPeer, _d.IndexPage.NextPeer.Width)), PageRole.Index));
        }
        if (leaf.NextPeer != 0)
        {
            edits.Add(new PageEdit(leaf.NextPeer, new BytePatch(_d.IndexPage.PreviousPeer.Offset, LittleEndian(leaf.PreviousPeer, _d.IndexPage.PreviousPeer.Width)), PageRole.Index));
        }
        if (!TryApplyMapBit(physical.OwnedMap, leafPage, seen, edits, allocator: null, out failure, member: false))
        {
            RollbackUnlink();
            return false;
        }
        if (releasedAtCloseList is not null && !releasedAtCloseList.Contains(leafPage))
        {
            releasedAtCloseList.Add(leafPage);
        }

        uint childToRemove = leafPage;
        for (int parentIdx = path.Count - 2; parentIdx >= 0; parentIdx--)
        {
            uint parentPage = path[parentIdx];
            byte[]? parentRaw = ReadEffectivePage(parentPage, seen, edits);
            if (parentRaw is null || IndexPages.Decode(parentRaw, _d, out failure) is not { } parent || parent.IsLeaf)
            {
                failure = $"interior page {parentPage} cannot be read";
                RollbackUnlink();
                return false;
            }
            List<byte[]> pEntries = [.. IndexPages.Entries(parent)];
            uint tail = parent.TailChild;
            if (tail == childToRemove)
            {
                if (pEntries.Count > 0)
                {
                    tail = ChildOf(pEntries[^1]);
                    pEntries.RemoveAt(pEntries.Count - 1);
                }
                else
                {
                    tail = 0;
                }
            }
            else
            {
                int at = pEntries.FindIndex(e => ChildOf(e) == childToRemove);
                if (at < 0)
                {
                    failure = $"interior page {parentPage} does not reference child {childToRemove}";
                    RollbackUnlink();
                    return false;
                }
                pEntries.RemoveAt(at);
            }

            int childCount = pEntries.Count + (tail != 0 ? 1 : 0);
            if (parentPage == physical.RootPage)
            {
                if (childCount == 0)
                {
                    byte[] emptyRoot = new byte[_d.PageSize];
                    IndexPages.InitializeLeaf(emptyRoot, _table.FirstPage, _d);
                    edits.Add(new PageEdit(physical.RootPage, new WholePage(emptyRoot), PageRole.Index));
                    failure = null;
                    return true;
                }
                if (childCount == 1)
                {
                    uint soleChild = tail != 0 ? tail : ChildOf(pEntries[0]);
                    byte[]? collapsedRoot = null;
                    for (int depth = 0; depth < 16; depth++)
                    {
                        byte[]? soleRaw = ReadEffectivePage(soleChild, seen, edits);
                        if (soleRaw is null)
                        {
                            failure = $"sole child page {soleChild} cannot be read";
                            RollbackUnlink();
                            return false;
                        }
                        // BUG-CRB-089: strip any redundant peer BytePatch targeting soleChild emitted by this unlink
                        // before unowning soleChild and collapsing its contents into RootPage.
                        for (int i = edits.Count - 1; i >= editsStart; i--)
                        {
                            if (edits[i].Page == soleChild && edits[i].Role == PageRole.Index && edits[i].Delta is BytePatch)
                            {
                                edits.RemoveAt(i);
                            }
                        }
                        if (!TryApplyMapBit(physical.OwnedMap, soleChild, seen, edits, allocator: null, out failure, member: false))
                        {
                            RollbackUnlink();
                            return false;
                        }
                        if (releasedAtCloseList is not null && !releasedAtCloseList.Contains(soleChild))
                        {
                            releasedAtCloseList.Add(soleChild);
                        }
                        // evidence/r-q114-engine-edges/index-interior-underflow-accdb (f9c896d211.a1.json):
                        // if soleChild is a 0-fence single-child interior page (Count == 0, TailChild != 0),
                        // keep collapsing through it so RootPage never stalls as a single-child interior root.
                        if (IndexPages.Decode(soleRaw, _d, out _) is { } soleDecoded
                            && !soleDecoded.IsLeaf
                            && soleDecoded.Count == 0
                            && soleDecoded.TailChild != 0)
                        {
                            soleChild = soleDecoded.TailChild;
                            continue;
                        }
                        collapsedRoot = soleRaw.ToArray();
                        IndexPages.SetPeers(collapsedRoot, 0, 0, _d);
                        break;
                    }
                    if (collapsedRoot is null)
                    {
                        failure = $"root collapse under {physical.RootPage} exceeded maximum depth";
                        RollbackUnlink();
                        return false;
                    }
                    edits.Add(new PageEdit(physical.RootPage, new WholePage(collapsedRoot), PageRole.Index));
                    failure = null;
                    return true;
                }
                byte[] updatedRoot = parentRaw.ToArray();
                int rootPrefix = pEntries.Count > 1 ? parent.PrefixLength : 0;
                if (!IndexPages.TryMakeInterior(updatedRoot, pEntries, tail, parent.Level, _d, out failure, rootPrefix))
                {
                    RollbackUnlink();
                    return false;
                }
                edits.Add(new PageEdit(physical.RootPage, new WholePage(updatedRoot), PageRole.Index));
                failure = null;
                return true;
            }

            if (childCount == 0)
            {
                if (parent.PreviousPeer != 0)
                {
                    edits.Add(new PageEdit(parent.PreviousPeer, new BytePatch(_d.IndexPage.NextPeer.Offset, LittleEndian(parent.NextPeer, _d.IndexPage.NextPeer.Width)), PageRole.Index));
                }
                if (parent.NextPeer != 0)
                {
                    edits.Add(new PageEdit(parent.NextPeer, new BytePatch(_d.IndexPage.PreviousPeer.Offset, LittleEndian(parent.PreviousPeer, _d.IndexPage.PreviousPeer.Width)), PageRole.Index));
                }
                if (!TryApplyMapBit(physical.OwnedMap, parentPage, seen, edits, allocator: null, out failure, member: false))
                {
                    RollbackUnlink();
                    return false;
                }
                if (releasedAtCloseList is not null && !releasedAtCloseList.Contains(parentPage))
                {
                    releasedAtCloseList.Add(parentPage);
                }
                childToRemove = parentPage;
                continue;
            }

            // evidence/r-q114-engine-edges/index-interior-underflow-accdb (f9c896d211.a1.json):
            // a non-root interior page with childCount == 1 keeps its level and peers as a 0-fence interior page
            // (Count == 0, TailChild == soleChild) until either a child split inserts a fence or its sole child empties
            // and triggers parent unlinking (and root collapse when the root drops to 1 child).
            if (childCount == 1 && tail == 0 && pEntries.Count == 1)
            {
                tail = ChildOf(pEntries[0]);
                pEntries.Clear();
            }

            byte[] updatedInterior = parentRaw.ToArray();
            uint prevPeer = parent.PreviousPeer;
            uint nextPeer = parent.NextPeer;
            int interiorPrefix = pEntries.Count > 1 ? parent.PrefixLength : 0;
            if (!IndexPages.TryMakeInterior(updatedInterior, pEntries, tail, parent.Level, _d, out failure, interiorPrefix))
            {
                RollbackUnlink();
                return false;
            }
            IndexPages.SetPeers(updatedInterior, prevPeer, nextPeer, _d);
            edits.Add(new PageEdit(parentPage, new WholePage(updatedInterior), PageRole.Index));
            failure = null;
            return true;
        }
        failure = null;
        return true;
    }

    private bool UpdateIndexEntryCrossLeaf(
        PhysicalIndex physical,
        IndexPosition at,
        byte[] oldEntry,
        byte[] newEntry,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        List<uint> releasedAtClose,
        out string? failure)
    {
        byte[]? leafRaw = ReadEffectivePage(at.Leaf, seen, edits);
        if (leafRaw is null || IndexPages.Decode(leafRaw, _d, out failure) is not { } leaf || !leaf.IsLeaf)
        {
            failure = $"leaf {at.Leaf} cannot be read";
            return false;
        }
        byte[][] entries = IndexPages.Entries(leaf);
        int oldOrdinal = Array.FindIndex(entries, e => e.AsSpan().SequenceEqual(oldEntry));
        if (oldOrdinal < 0)
        {
            failure = $"leaf {at.Leaf} does not hold the row's stored entry";
            return false;
        }

        if (at.Leaf == physical.RootPage)
        {
            List<byte[]> remaining = [.. entries];
            remaining.RemoveAt(oldOrdinal);
            if (remaining.Count == 0)
            {
                byte[] copy = leafRaw.ToArray();
                if (!IndexPages.TryWriteEntries(copy, [newEntry], 0, _d, out failure))
                {
                    return false;
                }
                edits.Add(new PageEdit(physical.RootPage, new WholePage(copy), PageRole.Index));
                return true;
            }
            List<byte[]> combined = [.. remaining];
            int insertAt = combined.FindIndex(e => IndexKeys.Compare(e, newEntry) > 0);
            combined.Insert(insertAt < 0 ? combined.Count : insertAt, newEntry);
            int common = combined.Count <= 1 ? 0 : IndexPages.CommonPrefix(combined);
            if (IndexEntryPayloadBytes(combined, common) <= _d.IndexPage.EntryAreaBytes)
            {
                byte[] copy = leafRaw.ToArray();
                if (!IndexPages.TryWriteEntries(copy, combined, common, _d, out failure))
                {
                    return false;
                }
                edits.Add(new PageEdit(physical.RootPage, new WholePage(copy), PageRole.Index));
                return true;
            }
            byte[] preSplitCopy = leafRaw.ToArray();
            if (!IndexPages.TryWriteEntries(preSplitCopy, remaining, remaining.Count <= 1 ? 0 : leaf.PrefixLength, _d, out failure))
            {
                return false;
            }
            edits.Add(new PageEdit(physical.RootPage, new WholePage(preSplitCopy), PageRole.Index));
            IndexPage updatedRoot = IndexPages.Decode(preSplitCopy, _d, out _)!;
            return GrownTree(physical, physical.RootPage, updatedRoot, [.. remaining], newEntry, allocator, seen, edits, out failure, allowUncoveredRecompress: true);
        }

        if (entries.Length <= 1)
        {
            if (!UnlinkEmptyIndexLeaf(physical, at.Leaf, leaf, seen, edits, releasedAtClose, out failure, hintEntry: oldEntry))
            {
                return false;
            }
        }
        else
        {
            byte[] deletedLeaf = leafRaw.ToArray();
            if (!IndexEntryDelete.TryApply(deletedLeaf, oldEntry, _d, out failure))
            {
                return false;
            }
            edits.Add(new PageEdit(at.Leaf, new IndexEntryDelete(oldEntry, _d), PageRole.Index));
        }

        if (LeafForInsert(physical, newEntry, seen, edits, out List<uint> path, out failure) is not { } targetLeaf)
        {
            return false;
        }
        byte[]? targetRaw = ReadEffectivePage(targetLeaf, seen, edits);
        if (targetRaw is null || IndexPages.Decode(targetRaw, _d, out failure) is not { } targetNode || !targetNode.IsLeaf)
        {
            failure = $"target leaf {targetLeaf} cannot be read";
            return false;
        }
        byte[] targetCopy = targetRaw.ToArray();
        if (IndexEntryInsert.TryApply(targetCopy, newEntry, _d, out _))
        {
            edits.Add(new PageEdit(targetLeaf, new IndexEntryInsert(newEntry, _d), PageRole.Index));
            return true;
        }

        byte[][] targetEntries = IndexPages.Entries(targetNode);
        List<byte[]> targetCombined = [.. targetEntries];
        int pos = targetCombined.FindIndex(e => IndexKeys.Compare(e, newEntry) > 0);
        targetCombined.Insert(pos < 0 ? targetCombined.Count : pos, newEntry);
        int targetCommon = targetCombined.Count <= 1 ? 0 : IndexPages.CommonPrefix(targetCombined);
        if (IndexEntryPayloadBytes(targetCombined, targetCommon) <= _d.IndexPage.EntryAreaBytes)
        {
            if (!IndexPages.TryWriteEntries(targetCopy, targetCombined, targetCommon, _d, out failure))
            {
                return false;
            }
            edits.Add(new PageEdit(targetLeaf, new WholePage(targetCopy), PageRole.Index));
            return true;
        }

        return GrownTree(physical, targetLeaf, targetNode, targetEntries, newEntry, allocator, seen, edits, out failure, allowUncoveredRecompress: true, descentPath: path);
    }

    /// <summary>One new leaf page: allocated, in the index's owned map; its map edits are appended to <paramref name="edits"/>.</summary>
    private uint? NewLeaf(PhysicalIndex physical, PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> edits, out string? failure)
    {
        if (!AllocatePageList(allocator, seen, edits, out uint page, out failure, allowInteriorNextExtent: allocator.AllowInteriorReserved))
        {
            failure = $"no page can be allocated: {failure}";
            return null;
        }
        if (!TryApplyMapBit(physical.OwnedMap, page, seen, edits, allocator, out failure))
        {
            failure = $"the index's owned map: {failure}";
            return null;
        }
        return page;
    }

    private static byte[] LittleEndian(uint value, int width)
    {
        byte[] bytes = new byte[width];
        for (int i = 0; i < width; i++)
        {
            bytes[i] = (byte)(value >> (8 * i));
        }
        return bytes;
    }

    private static CompiledChange NotWritten(string why) => new(null, why);

    /// <summary>Read the live <c>TableDef.ComplexAutoNumber</c> counter (<c>TDEF+28</c>) as seen through <paramref name="seen"/>.</summary>
    public uint ReadLiveComplexAutoNumber(PrivateOverlay? seen = null)
    {
        using PinLeaseResult tdefPin = Seen(seen).PinLease(_table.FirstPage);
        return tdefPin.Succeeded ? (uint)_d.TableDef.ComplexAutoNumber.Read(tdefPin.Bytes) : _table.ComplexAutoNumber;
    }

    private static bool AllShareInteriorPrefix(IReadOnlyList<byte[]> entries, int start, int count, int prefixLength)
    {
        if (prefixLength <= 0)
        {
            return true;
        }
        if (count <= 0 || entries[start].Length < prefixLength)
        {
            return false;
        }
        ReadOnlySpan<byte> prefix = entries[start].AsSpan(0, prefixLength);
        for (int i = start + 1; i < start + count; i++)
        {
            if (entries[i].Length < prefixLength || !entries[i].AsSpan(0, prefixLength).SequenceEqual(prefix))
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>The key value of a native field value, as the one key codec takes it (II-05 §4); null for a kind no key encodes.</summary>
public static class EntryKeys
{
    public static KeyValue? ValueOf(in NativeValue v) => v.Kind switch
    {
        NativeKind.Null => KeyValue.Null,
        NativeKind.Byte or NativeKind.Integer or NativeKind.Long or NativeKind.BigInt => new KeyValue(KeyValueKind.Integer, Integer: v.Integer),
        NativeKind.Currency => new KeyValue(KeyValueKind.ScaledCurrency, Integer: v.Integer),
        NativeKind.Single or NativeKind.Double or NativeKind.DateTime => new KeyValue(KeyValueKind.FloatBits, Bits: v.Bits),
        NativeKind.Boolean => new KeyValue(KeyValueKind.Boolean, Boolean: v.Boolean),
        NativeKind.Text when v.Text is { } text => KeyValue.OfText(text.AsMemory()),
        NativeKind.Decimal => KeyValue.OfNumeric(v.Decimal),
        NativeKind.Guid or NativeKind.Binary or NativeKind.ExtendedDateTime when v.Bytes is { } bytes => KeyValue.OfBytes(bytes),
        _ => null,
    };
}
