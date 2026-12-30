using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

public sealed partial class SchemaWriter
{
    private byte[]? EffectivePageCopy(TransactionCoordinator workspace, ulong page)
    {
        byte[]? copy = PinCopy(page);
        if (copy is null)
        {
            return null;
        }
        foreach (PageEdit edit in workspace.PeekDeferredCloseEdits(_cache))
        {
            if (edit.Page == page)
            {
                edit.Delta.Apply(copy);
            }
        }
        return copy;
    }

    private void UpsertDeferredCloseEdits(TransactionCoordinator workspace, IReadOnlyList<PageEdit> replacements, bool isOrdinalPosition = false)
    {
        List<PageEdit> merged = [.. workspace.PeekDeferredCloseEdits(_cache)];
        bool allOrdinalPosition = isOrdinalPosition && (merged.Count == 0 || workspace.IsOrdinalPositionDeferredClose(_cache));
        foreach (PageEdit next in replacements)
        {
            if (next.Delta is WholePage)
            {
                merged.RemoveAll(e => e.Page == next.Page);
            }
            else if (next.Delta is DataPageReplaceRowDelta rep)
            {
                merged.RemoveAll(e => e.Page == next.Page && e.Delta is DataPageReplaceRowDelta prev && prev.Slot == rep.Slot);
            }
            merged.Add(next);
        }
        workspace.ClearDeferredCloseEdits(_cache);
        workspace.AppendDeferredCloseEdits(_cache, merged, isOrdinalPosition: allOrdinalPosition);
    }

    private bool HasPendingCatalogCloseEdits(TransactionCoordinator workspace) =>
        workspace.PeekDeferredCloseEdits(_cache).Any(e => e.Delta is WholePage or DataPageReplaceRowDelta);

    private bool HasNonObjectRowCatalogCloseEdits(TransactionCoordinator workspace) =>
        workspace.PeekDeferredCloseEdits(_cache).Any(e => e.Delta is not DataPageReplaceRowDelta || e.Role != PageRole.Data);

    private bool TryBuildObjectRowUpdateEdit(
        CatalogEntry entry,
        byte[]? newLvPropField,
        int? newFlags,
        ulong? dateUpdateBits,
        ReadOnlySpan<byte> pageBytesOverride,
        out PageEdit edit,
        out string? failure,
        int? flagsOrMask = null)
    {
        edit = default;
        failure = null;
        TableDefinition objects = _catalog.ObjectTable;
        ReadOnlySpan<byte> body;
        byte[]? pageCopy = null;
        using RowView? resolved = pageBytesOverride.IsEmpty
            ? RowResolver.Resolve(new PageSource(_cache, _overlay), _d, entry.Root, out TraversalFailure? resolveFail)
            : null;
        RowId targetRow = entry.Root;
        bool isOverflowTarget = false;
        if (pageBytesOverride.IsEmpty)
        {
            if (resolved is not { } row)
            {
                failure = $"MSysObjects row {entry.Root} cannot be read";
                return false;
            }
            if (row.Data != row.Root)
            {
                if (newLvPropField is not null)
                {
                    failure = $"MSysObjects row {entry.Root} is an overflow row: rewriting LvProp via TryBuildObjectRowUpdateEdit is not recorded";
                    return false;
                }
                targetRow = row.Data;
                isOverflowTarget = true;
            }
            body = row.Body;
            pageCopy = PinCopy(targetRow.Page);
            if (pageCopy is null)
            {
                failure = $"MSysObjects data page {targetRow.Page} could not be pinned";
                return false;
            }
        }
        else
        {
            SlotView? slot = DataPages.CheckedSlot(pageBytesOverride, entry.Root.Row, _d, out string? slotFail);
            if (slot is not { } sv || sv.Deleted || sv.Overflow)
            {
                failure = $"MSysObjects row {entry.Root}: {slotFail ?? "deleted or overflow row"}";
                return false;
            }
            body = pageBytesOverride[sv.Start..sv.End];
            pageCopy = pageBytesOverride.ToArray();
        }
        if (!RowEnvelope.TryOpen(body, _d, out RowEnvelope envelope, out string? envFail))
        {
            failure = $"MSysObjects row {entry.Root}: {envFail}";
            return false;
        }
        if (envelope.ColumnCount != objects.MaxColumns)
        {
            failure = $"MSysObjects row {entry.Root} records {envelope.ColumnCount} of {objects.MaxColumns} columns";
            return false;
        }
        int flagsOrd = Ordinal(objects, "Flags");
        int dateUpdateOrd = Ordinal(objects, "DateUpdate");
        int lvPropOrd = Ordinal(objects, "LvProp");
        int knownFixedEnd = objects.KnownFixedEnd(envelope.ColumnCount, _d);
        var encodedFields = new EncodedField[objects.Columns.Count];
        for (int i = 0; i < objects.Columns.Count; i++)
        {
            if (newFlags is { } flagsVal && i == flagsOrd)
            {
                byte[] flagBytes = new byte[4];
                BitConverter.TryWriteBytes(flagBytes, flagsVal);
                encodedFields[i] = EncodedField.OfBytes(flagBytes);
            }
            else if (flagsOrMask is { } maskVal && i == flagsOrd)
            {
                FieldRead currentFlagsRead = envelope.ReadField(objects.Columns[i], knownFixedEnd);
                if (currentFlagsRead.Outcome != FieldOutcome.Bytes || currentFlagsRead.End - currentFlagsRead.Start != 4)
                {
                    failure = $"MSysObjects.Flags of row {entry.Root}: {currentFlagsRead.Failure ?? "missing or invalid Flags"}";
                    return false;
                }
                int currentFlags = BitConverter.ToInt32(body[currentFlagsRead.Start..currentFlagsRead.End]);
                byte[] flagBytes = new byte[4];
                BitConverter.TryWriteBytes(flagBytes, currentFlags | maskVal);
                encodedFields[i] = EncodedField.OfBytes(flagBytes);
            }
            else if (dateUpdateBits is { } dtBits && i == dateUpdateOrd)
            {
                byte[] dateBytes = new byte[8];
                BitConverter.TryWriteBytes(dateBytes, dtBits);
                encodedFields[i] = EncodedField.OfBytes(dateBytes);
            }
            else if (newLvPropField is not null && i == lvPropOrd)
            {
                encodedFields[i] = EncodedField.OfBytes(newLvPropField);
            }
            else
            {
                FieldRead read = envelope.ReadField(objects.Columns[i], knownFixedEnd);
                if (read.Outcome == FieldOutcome.Malformed)
                {
                    failure = $"MSysObjects.{objects.Columns[i].Name} of row {entry.Root}: {read.Failure}";
                    return false;
                }
                encodedFields[i] = read.Outcome switch
                {
                    FieldOutcome.Null => EncodedField.Null,
                    FieldOutcome.Boolean => EncodedField.OfBoolean(read.Value),
                    FieldOutcome.Bytes => EncodedField.OfBytes(body[read.Start..read.End].ToArray()),
                    _ => default,
                };
            }
        }
        if (!RowEncoder.TryEncode(objects, encodedFields, _d, out byte[]? newRowBytes, out string? encodeFailure))
        {
            failure = $"MSysObjects row {entry.Root}: {encodeFailure}";
            return false;
        }
        if (isOverflowTarget)
        {
            if (newRowBytes!.Length != body.Length)
            {
                failure = $"MSysObjects overflow target {targetRow} changed size ({body.Length} -> {newRowBytes.Length}): resizing an overflow target row is not recorded";
                return false;
            }
            if (!TryReplaceSameSizeOverflowTargetRow(pageCopy, targetRow.Row, newRowBytes, _d, out string? ovRepFail))
            {
                failure = $"MSysObjects overflow target {targetRow}: {ovRepFail}";
                return false;
            }
            edit = new PageEdit(targetRow.Page, new SameSizeOverflowTargetReplaceDelta(targetRow.Row, newRowBytes, _d), PageRole.Data);
            return true;
        }
        if (!DataPages.TryReplaceRow(pageCopy, entry.Root.Row, newRowBytes!, _d, out string? replaceFailure))
        {
            failure = $"MSysObjects data page {entry.Root.Page} has no room for the updated row ({newRowBytes!.Length} bytes): {replaceFailure}";
            return false;
        }
        edit = new PageEdit(entry.Root.Page, new DataPageReplaceRowDelta(entry.Root.Row, newRowBytes!, _d), PageRole.Data);
        return true;
    }

    private CompiledChange BuildCompiledChange(
        Work work,
        FileParticipant p,
        PageAllocator allocator,
        List<uint>? releasedAtClose,
        List<uint>? reservedExtentPages,
        out ulong extent,
        bool usePageCountFloorForBaseExtent = true,
        bool isAlterAddColumn = false)
    {
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages ??= [];
            releasedAtClose ??= [];
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        ulong maxExtent = Math.Max(_pageCount, allocator.ExtentPages);
        extent = PageAllocator.ExtentOf(_cache, maxExtent, p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages is { Count: > 0 } || allocator.AllocatedNextExtent,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? (usePageCountFloorForBaseExtent ? maxExtent : extent) : 0,
            allocatedNextExtent: allocator.AllocatedNextExtent,
            isAlterAddColumn: isAlterAddColumn);
    }

    /// <summary>MSysObjects as the change set names the table a catalog change writes (no rules: it has no property blob).</summary>
    private MutationSemantics ObjectSemantics => _objectSemantics ??= MutationSemantics.Compile("MSysObjects", _catalog.ObjectTable, null, NoRules.Instance, _d.IndexDescriptor);

    /// <summary>Reference-identity key comparer for <see cref="TableDefinition"/> + ordinal table name, immune to lazy record field initialization (Wave 23B).</summary>
    private sealed class TableNameSemanticsKeyComparer : IEqualityComparer<(TableDefinition Table, string Name)>
    {
        public static readonly TableNameSemanticsKeyComparer Instance = new();

        public bool Equals((TableDefinition Table, string Name) x, (TableDefinition Table, string Name) y) =>
            ReferenceEquals(x.Table, y.Table) && StringComparer.Ordinal.Equals(x.Name, y.Name);

        public int GetHashCode((TableDefinition Table, string Name) obj) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Table), StringComparer.Ordinal.GetHashCode(obj.Name));
    }

    private static bool Published(AcceptOutcome accepted) => accepted.Accepted && accepted.Error is null && accepted.Open == MutationOpen.None;

    private bool TryFindSharedFreeLvalPage(
        Work work,
        PageSource source,
        PrivateOverlay overlay,
        LvalColumnMapSpec lvMaps,
        byte[] blob,
        int needed,
        uint? maxPageExclusive,
        out uint? reusedLvalPage,
        out byte reusedSlot,
        bool allowSharedLvalSpill = false)
    {
        reusedLvalPage = null;
        reusedSlot = 0;
        if (allowSharedLvalSpill)
        {
            if (!TrySelectSharedSpillTargetPage(work, source, overlay, lvMaps, blob.Length, needed, out uint? selected, out _, oldPage: null))
            {
                return false;
            }
            if (selected is not { } candidate)
            {
                return true;
            }
            using PinLeaseResult pin = source.PinLease(candidate);
            if (!pin.Succeeded)
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate} could not be pinned");
                return false;
            }
            byte[] copy = pin.Bytes.ToArray();
            if (!DataPages.TryAppendRow(copy, blob, _d, out byte appendedSlot, out string? appendFailure, lval: true))
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate}: {appendFailure}");
                return false;
            }
            int remainingFree = (int)_d.DataPage.FreeCount.Read(copy);
            if (remainingFree > LvalFreeMapLeavesAtOrBelow && remainingFree < LvalFreeMapStaysAtOrAbove)
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate} would keep {remainingFree} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): leaving or uncertain MSysObjects.LvProp free map on a shared LVAL page is not recorded");
                return false;
            }
            if (!work.Apply(new PageEdit(candidate, new LvalAppendDelta(blob, appendedSlot, _d), PageRole.Data)))
            {
                return false;
            }
            if (remainingFree <= LvalFreeMapLeavesAtOrBelow
                && !ApplyMapBit(work, overlay, lvMaps.FreeMap, candidate, member: false, out _))
            {
                return false;
            }
            reusedLvalPage = candidate;
            reusedSlot = appendedSlot;
            return true;
        }
        ulong currentExtent = PageAllocator.ExtentOf(_cache, _pageCount, overlay);
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, lvMaps.FreeMap, currentExtent, out TraversalFailure? freeMapFailure);
        if (freePages is null)
        {
            work.Fail($"MSysObjects.LvProp free map cannot be read: {freeMapFailure?.Predicate}");
            return false;
        }
        List<uint> lvalFree = [];
        List<(uint Page, int FreeBytes)> withRoom = [];
        foreach (uint candidate in freePages)
        {
            using PinLeaseResult pin = source.PinLease(candidate);
            if (pin.Succeeded && DataPages.IsLvalPage(pin.Bytes, _d))
            {
                lvalFree.Add(candidate);
                int freeBytes = (int)_d.DataPage.FreeCount.Read(pin.Bytes);
                int rowCount = (int)_d.DataPage.RowCount.Read(pin.Bytes);
                if (freeBytes >= needed && rowCount < _d.DataPage.WriterSlotLimit)
                {
                    withRoom.Add((candidate, freeBytes));
                }
            }
        }
        if (withRoom.Count >= 2)
        {
            // evidence/r-q22-lv-open/lv-two-free-lower-looser-100, lv-two-free-lower-looser-250 & r-q59-ready-gate/create-accdb-properties-lvprop (99B):
            // payloads <= 250B select the lowest, loosest free-map page (withRoom[0]); > 250B remains unrecorded.
            bool lowerIsLooser = withRoom[0].Page == lvalFree[0];
            for (int i = 1; i < withRoom.Count && lowerIsLooser; i++)
            {
                if (withRoom[0].FreeBytes < withRoom[i].FreeBytes)
                {
                    lowerIsLooser = false;
                }
            }
            if (blob.Length > 250 || !lowerIsLooser)
            {
                work.Fail($"{withRoom.Count} MSysObjects.LvProp LVAL free-map pages have room ({string.Join(", ", withRoom.Select(p => $"page {p.Page}: {p.FreeBytes}B"))}): choosing among multiple free MSysObjects.LvProp LVAL pages is not recorded");
                return false;
            }
        }
        if (withRoom.Count >= 1)
        {
            uint candidate = withRoom[0].Page;
            if (candidate != lvalFree[0])
            {
                work.Fail($"MSysObjects.LvProp LVAL page {lvalFree[0]} lacks room and page {candidate} follows: walking past a full MSysObjects.LvProp LVAL page is not recorded");
                return false;
            }
            if (maxPageExclusive is { } limit && candidate >= limit)
            {
                return true;
            }
            using PinLeaseResult pin = source.PinLease(candidate);
            if (!pin.Succeeded)
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate} could not be pinned");
                return false;
            }
            byte[] copy = pin.Bytes.ToArray();
            if (!DataPages.TryAppendRow(copy, blob, _d, out byte appendedSlot, out string? appendFailure, lval: true))
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate}: {appendFailure}");
                return false;
            }
            int remainingFree = (int)_d.DataPage.FreeCount.Read(copy);
            if (remainingFree < LvalFreeMapStaysAtOrAbove)
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate} would keep {remainingFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map on a shared LVAL page is not recorded");
                return false;
            }
            if (!work.Apply(new PageEdit(candidate, new LvalAppendDelta(blob, appendedSlot, _d), PageRole.Data)))
            {
                return false;
            }
            reusedLvalPage = candidate;
            reusedSlot = appendedSlot;
            return true;
        }
        if (lvalFree.Count > 0 && maxPageExclusive is null)
        {
            work.Fail($"MSysObjects.LvProp LVAL free map holds {lvalFree.Count} full page(s): walking past a full MSysObjects.LvProp LVAL page is not recorded");
            return false;
        }
        return true;
    }

    private static bool WalkLvalChainPages(
        PageSource source,
        RowLocator first,
        FormatDescriptor d,
        out List<uint> pages,
        out string? failure)
    {
        pages = [];
        HashSet<uint> seen = [];
        RowLocator cur = first;
        while (cur.Page != 0)
        {
            if (!seen.Add(cur.Page))
            {
                failure = $"MSysObjects.LvProp LVAL chain loops back to page {cur.Page}";
                return false;
            }
            using PinLeaseResult pin = source.PinLease(cur.Page);
            if (!pin.Succeeded || !DataPages.IsLvalPage(pin.Bytes, d))
            {
                failure = $"MSysObjects.LvProp LVAL chain page {cur.Page} is missing or not an LVAL page";
                return false;
            }
            if (DataPages.CheckedSlot(pin.Bytes, cur.Row, d, out string? rowFailure) is not { } slotView)
            {
                failure = $"MSysObjects.LvProp LVAL chain page {cur.Page} slot {cur.Row}: {rowFailure}";
                return false;
            }
            if (slotView.Deleted || slotView.Overflow)
            {
                failure = $"MSysObjects.LvProp LVAL chain page {cur.Page} slot {cur.Row} is deleted or overflow";
                return false;
            }
            if (slotView.End - slotView.Start < 4)
            {
                failure = $"MSysObjects.LvProp LVAL chain page {cur.Page} slot {cur.Row} holds {slotView.End - slotView.Start} bytes (< 4-byte link header)";
                return false;
            }
            pages.Add(cur.Page);
            cur = RowLocator.Decode(pin.Bytes.Slice(slotView.Start, 4));
        }
        failure = null;
        return true;
    }

    private static bool AllocateLvalPages(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        int count,
        bool useSessionExtentReservation,
        List<uint> releasedAtClose,
        List<uint>? reservedExtentPages,
        out uint[] pages,
        bool allowInteriorReserved = false,
        bool allowFreeInsideExtent = false,
        bool allowCrossByteWithinBlock = false,
        bool skipFirstFree = false)
    {
        pages = new uint[count];
        if (allocator.HasSessionReservedPages)
        {
            for (int i = 0; i < count; i++)
            {
                if (work.Allocate(allocator, skipFirstFree && i == 0, allowInteriorReserved, allowFreeInsideExtent) is not { } reservedOrSpilled)
                {
                    return false;
                }
                pages[i] = reservedOrSpilled;
            }
            return true;
        }
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        if (useSessionExtentReservation)
        {
            if (!allocator.TryCaptureGlobalFreeMap(overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent))
            {
                work.Fail(captureFailure!);
                return false;
            }
        }
        for (int i = 0; i < count; i++)
        {
            if (work.Allocate(allocator, skipFirstFree && i == 0, allowInteriorReserved, allowFreeInsideExtent) is not { } allocated)
            {
                return false;
            }
            pages[i] = allocated;
        }
        if (useSessionExtentReservation)
        {
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock))
            {
                work.Fail(reserveFailure!);
                return false;
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return false;
                }
            }
            reservedExtentPages?.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }
        return true;
    }

    private bool ApplyMapBit(Work work, PrivateOverlay overlay, RowLocator map, uint page, bool member, out string? failure)
    {
        using PinLeaseResult pin = new PageSource(_cache, overlay).PinLease(map.Page);
        if (!pin.Succeeded)
        {
            failure = $"map page {map.Page} could not be pinned";
            work.Fail(failure);
            return false;
        }
        if (!MapPages.TryInlineBit(pin.Bytes, map.Row, page, _d, out int offset, out byte mask, out failure))
        {
            work.Fail(failure!);
            return false;
        }
        if (((pin.Bytes[offset] & mask) != 0) == member)
        {
            failure = $"page {page} is {(member ? "already" : "not")} a member of the map at {map}";
            work.Fail(failure);
            return false;
        }
        return work.Apply(new PageEdit(map.Page, member ? new BitDelta(offset, mask, 0) : new BitDelta(offset, 0, mask), PageRole.Map));
    }

    /// <summary>
    /// Re-encode a single-page TableDef and preserve any trailing bytes beyond the new stream terminator
    /// (<c>FF FF</c>) from <paramref name="priorPage"/>, matching ACE's in-place overwrite when a TableDef
    /// shrinks or rewrites over previously vacated tail bytes
    /// (<c>evidence/r-q47-bigint-expr-edges/reldel-plain-*</c>, <c>reldel-cascades-*</c>, <c>rel-multi-parent-*</c>).
    /// </summary>
    private byte[] EncodeTableDefPreservingTail(TableDefSpec spec, ReadOnlySpan<byte> priorPage)
    {
        byte[] page = new byte[_d.PageSize];
        int end = TableDefEncoder.Encode(page, spec, _d);
        // ACE writes a 10-byte LVAL-map terminator (FF FF + 8 zero bytes) at the end of the TableDef stream
        // and leaves prior bytes from (end + 8) onward untouched when a TableDef shrinks in place
        // (evidence/r-q47-bigint-expr-edges/reldel-plain-*, reldel-cascades-*, rel-multi-parent-*).
        int tailStart = end + 8;
        if (tailStart < priorPage.Length)
        {
            priorPage[tailStart..].CopyTo(page.AsSpan(tailStart));
        }
        return page;
    }

    private bool LiveTableDefMatchesStored(ReadOnlySpan<byte> stored, TableDefSpec spec)
    {
        byte[] reenc = new byte[_d.PageSize];
        int end = TableDefEncoder.Encode(reenc, spec, _d);
        return stored.Length == _d.PageSize && stored[..end].SequenceEqual(reenc.AsSpan(0, end));
    }

    private static TableDefSpec BuildMultiPageTableDefSpec(TableDefinition t) => new(
        TableType: t.TableType,
        RowCount: t.RowCount,
        AutoNumber: t.AutoNumber,
        MaxColumns: (ushort)t.MaxColumns,
        VariableColumns: (ushort)t.VariableColumns,
        OwnedMap: t.OwnedMap,
        FreeMap: t.FreeMap,
        Columns: [.. t.Columns.Select(c => new ColumnSpec(c.Name, c.TypeCode, (ushort)c.PhysicalNumber, (ushort)c.VariableIndex, (ushort)c.ColumnId, c.TypeInfo, c.Flags, c.ExtendedFlags, (ushort)c.FixedOffset, (ushort)c.Length))],
        PhysicalIndexes: [.. t.PhysicalIndexes.Select(p => new PhysicalIndexSpec(p.Columns, p.OwnedMap, p.RootPage, p.Flags, p.EntryCount, p.UniqueEntryCount, p.ExtendedFlags))],
        LogicalIndexes: [.. t.LogicalIndexes.Select(l => new LogicalIndexSpec(l.Name, (uint)l.Number, (uint)l.PhysicalNumber, l.IndexType, l.RelatedTableType, l.RelatedIndex, l.RelatedTable, l.UpdateAction, l.DeleteAction))],
        LvalColumnMaps: [.. t.LongValueMaps],
        AutoNumberIncrement: t.AutoNumberIncrement,
        ComplexAutoNumber: t.ComplexAutoNumber);

    private bool LiveMultiPageTableDefMatchesStored(byte[][] storedPages, uint[] segmentNumbers, TableDefSpec spec)
    {
        if (storedPages.Length != segmentNumbers.Length || storedPages.Length < 2)
        {
            return false;
        }
        int totalLen = TableDefEncoder.EncodedLength(spec, _d);
        if (TableDefEncoder.RequiredPageCount(totalLen, _d) != storedPages.Length)
        {
            return false;
        }
        byte[][] reenc = [.. Enumerable.Range(0, storedPages.Length).Select(_ => new byte[_d.PageSize])];
        _ = TableDefEncoder.EncodePages(reenc, segmentNumbers, spec, _d);
        for (int i = 0; i < storedPages.Length; i++)
        {
            if (storedPages[i].Length != _d.PageSize || !storedPages[i].AsSpan().SequenceEqual(reenc[i]))
            {
                return false;
            }
        }
        return true;
    }

    private bool TryEncodeRebasedInlineMap(ReadOnlySpan<uint> pages, out byte[] encoded, out string? failure)
    {
        if (pages.IsEmpty)
        {
            encoded = MapDeclaration.EncodeInline(0, [], _d);
            failure = null;
            return true;
        }
        uint minPage = pages[0];
        uint maxPage = pages[0];
        for (int i = 1; i < pages.Length; i++)
        {
            uint pg = pages[i];
            if (pg < minPage)
            {
                minPage = pg;
            }
            if (pg > maxPage)
            {
                maxPage = pg;
            }
        }
        uint basePage = maxPage < InlineMapPageLimit ? 0u : (minPage & ~7u);
        if (maxPage - basePage >= InlineMapPageLimit)
        {
            encoded = [];
            failure = $"inline usage map span [{minPage}..{maxPage}] exceeds {InlineMapPageLimit} pages";
            return false;
        }
        encoded = MapDeclaration.EncodeInline(basePage, pages, _d);
        failure = null;
        return true;
    }

    private bool TryInitializeMapPage(Span<byte> page, IReadOnlyList<uint[]> slotPages, out string? failure)
    {
        DataPages.Initialize(page, owner: 0, _d);
        for (int i = 0; i < slotPages.Count; i++)
        {
            if (!TryEncodeRebasedInlineMap(slotPages[i], out byte[] decl, out failure))
            {
                return false;
            }
            if (!DataPages.TryAppendRow(page, decl, _d, out _, out failure))
            {
                return false;
            }
        }
        failure = null;
        return true;
    }

    private bool ApplyOwnedMapDeclaration(Work work, PageAllocator allocator, uint mapPage, byte mapSlot, List<uint> ownedPages)
    {
        ownedPages.Sort();
        if (ownedPages.Count == 0)
        {
            return work.Apply(new PageEdit(mapPage, new DataPageAppendDelta(MapDeclaration.EncodeInline(0, [], _d), mapSlot, _d), PageRole.Map));
        }
        uint minPage = ownedPages[0];
        uint maxPage = ownedPages[^1];
        if (maxPage < InlineMapPageLimit)
        {
            return work.Apply(new PageEdit(mapPage, new DataPageAppendDelta(MapDeclaration.EncodeInline(0, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ownedPages), _d), mapSlot, _d), PageRole.Map));
        }
        uint rebased = minPage & ~7u;
        if (maxPage - rebased < InlineMapPageLimit)
        {
            return work.Apply(new PageEdit(mapPage, new DataPageAppendDelta(MapDeclaration.EncodeInline(rebased, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ownedPages), _d), mapSlot, _d), PageRole.Map));
        }
        MapRules m = _d.Map;
        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        var byBlock = new SortedDictionary<int, byte[]>();
        int maxBlock = 0;
        foreach (uint pg in ownedPages)
        {
            int block = (int)(pg / perBitmap);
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
            long within = pg % perBitmap;
            bmpBytes[m.BitmapPageBodyOffset + (int)(within / 8)] |= (byte)(1 << (int)(within % 8));
        }
        int pointerCount = Math.Max(17, maxBlock + 1);
        byte[] refDecl = new byte[m.ReferencePointersOffset + (pointerCount * m.ReferencePointerBytes)];
        m.Type.Write(refDecl, 1);
        foreach ((int block, byte[] bmpBytes) in byBlock)
        {
            if (work.Allocate(allocator) is not { } bmpPage)
            {
                return false;
            }
            if (!work.Apply(new PageEdit(bmpPage, new WholePage(bmpBytes), PageRole.Map)))
            {
                return false;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(m.ReferencePointersOffset + (block * 4), 4), bmpPage);
        }
        return work.Apply(new PageEdit(mapPage, new DataPageAppendDelta(refDecl, mapSlot, _d), PageRole.Map));
    }

    private bool CanReserveWithinBlock(PageAllocator allocator, uint firstFreeBefore, ReadOnlySpan<byte> globalMapBefore)
    {
        if (allocator.PromotedOrExtendedGlobalMap || globalMapBefore.Length != _d.PageSize)
        {
            return false;
        }
        uint blockEnd = ((firstFreeBefore / 8) * 8) + 32;
        if (globalMapBefore[_d.DataPage.Kind.Offset] != 0x05 && blockEnd > InlineMapPageLimit)
        {
            return false;
        }
        foreach (uint pg in allocator.AllocatedPages)
        {
            if (pg >= blockEnd)
            {
                return false;
            }
        }
        return true;
    }

    private int EncodedTableDefLength(TableDefSpec spec)
    {
        TableDefRules t = _d.TableDef;
        int pos = t.RealIndexRecordsOffset
            + (spec.PhysicalIndexes.Count * t.RealIndexRecordBytes)
            + (spec.Columns.Count * _d.Column.BlockBytes)
            + (spec.PhysicalIndexes.Count * _d.IndexDescriptor.PhysicalBlockBytes)
            + (spec.LogicalIndexes.Count * _d.IndexDescriptor.LogicalBlockBytes)
            + (spec.LvalColumnMaps.Count * 10)
            + 2;
        foreach (ColumnSpec col in spec.Columns)
        {
            pos += t.NameLengthBytes + System.Text.Encoding.Unicode.GetByteCount(col.Name);
        }
        foreach (LogicalIndexSpec log in spec.LogicalIndexes)
        {
            pos += t.NameLengthBytes + System.Text.Encoding.Unicode.GetByteCount(log.Name);
        }
        return pos;
    }

    /// <summary>
    /// The new table's TableDef (r-q11 create-one-long and create-two-columns; r-q21-ddl-types col-*;
    /// evidence/r-q26-column-order): type 4E, no rows,
    /// the owned and free maps in rows 0 and 1 of its map page, one column block per field in definition order with its
    /// physical number, column id and variable index (a variable column's ordinal among the variable ones, a fixed column's
    /// count of variable ones before it), fixed offsets in definition order (YesNo stays at FixedOffset 0 and advances by 0),
    /// TypeInfo equal to the database's sort order on SQL/ADO (0 for DAO Long; precision | scale &lt;&lt; 8 for ADO Decimal),
    /// AutoNumber header [0x14..0x17] = seed - increment and [0x18..0x1B] = signed increment for COUNTER/AUTOINCREMENT, and
    /// trailing LVAL map entries (2 empty map rows on the map page + 10B TDEF entry each) for Memo/OLE columns.
    /// </summary>
    private TableDefSpec Spec(CreateTableRequest request, uint mapPage)
    {
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        List<ColumnSpec> columns = [];
        List<LvalColumnMapSpec> lvalMaps = [];
        ushort fixedOffset = 0;
        ushort variables = 0;
        uint autoNumber = 0;
        int autoNumberIncrement = 1;
        bool anyExplicitOrdinal = false;
        short maxExplicitOrdinal = -1;
        for (int i = 0; i < request.Fields.Count; i++)
        {
            if (request.Fields[i].OrdinalPosition is { } explicitOrd)
            {
                anyExplicitOrdinal = true;
                if (explicitOrd > maxExplicitOrdinal)
                {
                    maxExplicitOrdinal = explicitOrd;
                }
            }
        }
        for (int i = 0; i < request.Fields.Count; i++)
        {
            NewField f = request.Fields[i];
            // evidence/r-q46-dao-ddl-multi/cf-*: on the DAO route, ONLY Text writes sortInfo (09 04 00 00);
            // every other non-Decimal type (including Memo!) writes 00 00 00 00.
            uint typeInfo = request.Route == SchemaRoute.Dao
                ? (f.Type == NewFieldType.Text ? sortInfo : 0u)
                : sortInfo;
            // evidence/r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb (pages 45 TOrd, 47 TOrdSame) & -mdb (pages 22, 24):
            // explicit OrdinalPosition sets ColumnId (unset trailing field receives max(explicit) + 1) while PhysicalNumber,
            // VariableIndex, and FixedOffset stay in append order and TDEF column descriptors sort stably by ColumnId.
            ushort colId = anyExplicitOrdinal
                ? (ushort)(f.OrdinalPosition ?? (short)(maxExplicitOrdinal + 1))
                : request.IsMakeTable ? (ushort)(i + 1) : (ushort)i;
            if (f.Expression is not null)
            {
                // r-q59-ready-gate/calc-field-expression-accdb (pg1 page 42): on CreateTable (TableDefs.Append),
                // ACE writes the expression's inferred storage TypeCode (e.g. 0x10 for Decimal '[A] * 100000000000000',
                // whereas integer-typed expressions like '[A] * 2' and '12' on a Decimal calculated field write 0x04
                // Long per evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete 6e2891041b.a1
                // after-accdb-setup-close pages 44 and 49); attached Fields.Append writes 0x03/0x07 (create-cx-calc).
                // Calculated columns always use Flags=0x02 (variable), ExtendedFlags=0xC0, TypeInfo=0, and Length=509 (Text), 0 (Memo), or 39 (fixed/Decimal).
                byte calcTypeCode = CalculatedCreateTableTypeCode(f, request.Fields);
                ushort calcLength = f.Type switch
                {
                    NewFieldType.Text => 509,
                    NewFieldType.Memo => 0,
                    _ => 39,
                };
                columns.Add(new ColumnSpec(f.Name, calcTypeCode, (ushort)i, variables, colId, 0u, VariableColumnFlags, CalculatedColumnExtendedFlags, 0, calcLength));
                variables++;
                if (f.Type == NewFieldType.Memo)
                {
                    byte ownedRow = (byte)(2 + request.AllIndexes.Count + (lvalMaps.Count * 2));
                    byte freeRow = (byte)(ownedRow + 1);
                    lvalMaps.Add(new LvalColumnMapSpec((ushort)i, new RowLocator(mapPage, ownedRow), new RowLocator(mapPage, freeRow)));
                }
                continue;
            }
            switch (f.Type)
            {
                case NewFieldType.YesNo:
                    // Boolean values live in the row's null bitmap: FixedOffset is always 0 and does not advance (r-q21 col-yesno-long, MSysACEs.FInheritable).
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Boolean, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, 0, 1));
                    break;
                case NewFieldType.Byte:
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Byte, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 1));
                    fixedOffset += 1;
                    break;
                case NewFieldType.Short:
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Integer, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 2));
                    fixedOffset += 2;
                    break;
                case NewFieldType.Long:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Long, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 4));
                        variables++;
                    }
                    else
                    {
                        byte longFlags = request.IsAdox && f.Required ? (byte)0x01 : FixedColumnFlags;
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Long, (ushort)i, variables, colId, typeInfo, longFlags, 0x00, fixedOffset, 4));
                        fixedOffset += 4;
                    }
                    break;
                case NewFieldType.Counter:
                    {
                        int seed = f.Seed ?? 1;
                        int inc = f.Increment ?? 1;
                        autoNumber = unchecked((uint)(seed - inc));
                        autoNumberIncrement = inc;
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Long, (ushort)i, variables, colId, typeInfo, AutoNumberColumnFlags, 0x00, fixedOffset, 4));
                        fixedOffset += 4;
                        break;
                    }
                case NewFieldType.Currency:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Currency, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 8));
                        variables++;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Currency, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 8));
                        fixedOffset += 8;
                    }
                    break;
                case NewFieldType.Single:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Single, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 4));
                        variables++;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Single, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 4));
                        fixedOffset += 4;
                    }
                    break;
                case NewFieldType.Double:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Double, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 8));
                        variables++;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Double, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 8));
                        fixedOffset += 8;
                    }
                    break;
                case NewFieldType.DateTime:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.DateTime, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 8));
                        variables++;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.DateTime, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 8));
                        fixedOffset += 8;
                    }
                    break;
                case NewFieldType.Binary:
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Binary, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, (ushort)f.Size));
                    fixedOffset += (ushort)f.Size;
                    break;
                case NewFieldType.VarBinary:
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Binary, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, (ushort)f.Size));
                    variables++;
                    break;
                case NewFieldType.Text:
                    if (f.FixedLayout)
                    {
                        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 pan1 AnsiT1.C_NChar):
                        // NCHAR(n) is fixed-width Text (Flags=0x03, ExtendedFlags=0x00, Length=n*2).
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Text, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, (ushort)(f.Size * 2)));
                        fixedOffset += (ushort)(f.Size * 2);
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Text, (ushort)i, variables, colId, typeInfo, request.IsAdox && f.Required ? (byte)0x00 : VariableColumnFlags, f.UnicodeCompression ? (byte)0x01 : (byte)0x00, 0, (ushort)(f.Size * 2)));
                        variables++;
                    }
                    break;
                case NewFieldType.Ole:
                case NewFieldType.Memo:
                    {
                        byte typeCode = f.Type == NewFieldType.Memo ? NativeTypes.Memo : NativeTypes.Ole;
                        byte extFlags = f.Type == NewFieldType.Memo && f.UnicodeCompression ? (byte)0x01 : (byte)0x00;
                        columns.Add(new ColumnSpec(f.Name, typeCode, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, extFlags, 0, 0));
                        variables++;
                        // Inline constraint index maps take rows 2..2+I-1; LVAL (owned, free) pairs follow (evidence/r-q34-ddl-sweep/lval-pk-*),
                        // except for single-column Memo PK/UNIQUE tables (evidence/r-sort-3b/memo-index-ddl MI3 p53, MI4 p56, MI5 p59)
                        // where ACE places the Memo column's LVAL (owned, free) maps at rows 2..3 before the index map at row 4.
                        byte ownedRow = IsSingleMemoIndexedTable(request)
                            ? (byte)(2 + (lvalMaps.Count * 2))
                            : (byte)(2 + request.AllIndexes.Count + (lvalMaps.Count * 2));
                        byte freeRow = (byte)(ownedRow + 1);
                        lvalMaps.Add(new LvalColumnMapSpec((ushort)i, new RowLocator(mapPage, ownedRow), new RowLocator(mapPage, freeRow)));
                        break;
                    }
                case NewFieldType.Guid:
                    if (request.Route == SchemaRoute.Dao || request.IsAdox)
                    {
                        // evidence/r-q46-dao-ddl-multi/cf-guid-accdb, cf-guid-mdb, cf-multi-mixed-*:
                        // DAO/ADOX Guid is fixed 16B; ADOX AutoGenerate writes Flags=0x43, Required writes 0x01.
                        byte guidFlags = f.AutoGenerateGuid
                            ? (byte)(FixedColumnFlags | 0x40)
                            : (request.IsAdox && f.Required ? (byte)0x01 : FixedColumnFlags);
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Guid, (ushort)i, variables, colId, typeInfo, guidFlags, 0x00, fixedOffset, 16));
                        fixedOffset += 16;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Guid, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 16));
                        variables++;
                    }
                    break;
                case NewFieldType.Decimal:
                    {
                        // ADO DECIMAL(p, s): TypeInfo = precision | (scale << 8), fixed 17 bytes (r-q21 col-decimal-ado*, r-q36 create-nullfix-mdb);
                        // SELECT ... INTO computed Decimal: variable Flags 0x02, Length 13 (0x000D) (r-q52-ddl-make-domain/maketable-expr-agg-dao-accdb page 57 offset 0x87, maketable-expr-agg-dao-mdb page 34 offset 0x87).
                        uint decimalInfo = f.Precision | ((uint)f.Scale << 8);
                        if (f.VariableLayout)
                        {
                            columns.Add(new ColumnSpec(f.Name, NativeTypes.Numeric, (ushort)i, variables, colId, decimalInfo, VariableColumnFlags, 0x00, 0, 13));
                            variables++;
                        }
                        else
                        {
                            columns.Add(new ColumnSpec(f.Name, NativeTypes.Numeric, (ushort)i, variables, colId, decimalInfo, FixedColumnFlags, 0x00, fixedOffset, 17));
                            fixedOffset += 17;
                        }
                        break;
                    }
                case NewFieldType.BigInt:
                    if (request.Route == SchemaRoute.Dao)
                    {
                        // evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb (page 42):
                        // DAO CreateField(..., dbBigInt=16) writes TypeCode 0x13, fixed Flags 0x03, Length 8, TypeInfo 0.
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.BigInt, (ushort)i, variables, colId, 0u, FixedColumnFlags, 0x00, fixedOffset, 8));
                        fixedOffset += 8;
                    }
                    else
                    {
                        // ACCDB BIGINT (SQL/ADO): TypeCode 0x13 (19), variable Flags 0x02, Length 8, TypeInfo = sortInfo
                        // (evidence/r-q44-ddl-alter-types/ext-bigint-create-accdb-*, ext-both-accdb-dao, r-q36 create-nullfix-ext-accdb).
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.BigInt, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 8));
                        variables++;
                    }
                    break;
                case NewFieldType.DateTime2:
                    {
                        // ACCDB DATETIME2: TypeCode 0x14 (20), fixed Flags 0x03, Length 42 (0x2A), TypeInfo 0x00000000 on DAO
                        // (evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb page 42) and 0x00000009 on SQL/ADO
                        // (evidence/r-q44-ddl-alter-types/ext-datetime2-create-accdb-*, ext-both-accdb-dao, r-q36 create-nullfix-ext-accdb).
                        uint dt2TypeInfo = request.Route == SchemaRoute.Dao ? 0u : DateTime2TypeInfo;
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.ExtendedDateTime, (ushort)i, variables, colId, dt2TypeInfo, FixedColumnFlags, 0x00, fixedOffset, 42));
                        fixedOffset += 42;
                        break;
                    }
                default:
                    throw new InvalidOperationException($"Unchecked field type {f.Type}.");
            }
        }
        List<ColumnSpec> orderedColumns = anyExplicitOrdinal
            ? [.. columns.OrderBy(static c => c.ColumnId)]
            : columns;
        return new TableDefSpec(
            TableType: UserTableType,
            RowCount: 0,
            AutoNumber: autoNumber,
            MaxColumns: (ushort)orderedColumns.Count,
            VariableColumns: variables,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns: orderedColumns,
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: lvalMaps,
            AutoNumberIncrement: autoNumberIncrement);
    }

    private static byte NativeTypeOf(NewFieldType type) => type switch
    {
        NewFieldType.YesNo => NativeTypes.Boolean,
        NewFieldType.Byte => NativeTypes.Byte,
        NewFieldType.Short => NativeTypes.Integer,
        NewFieldType.Long or NewFieldType.Counter => NativeTypes.Long,
        NewFieldType.Currency => NativeTypes.Currency,
        NewFieldType.Single => NativeTypes.Single,
        NewFieldType.Double => NativeTypes.Double,
        NewFieldType.DateTime => NativeTypes.DateTime,
        NewFieldType.Binary or NewFieldType.VarBinary => NativeTypes.Binary,
        NewFieldType.Text => NativeTypes.Text,
        NewFieldType.Ole => NativeTypes.Ole,
        NewFieldType.Memo => NativeTypes.Memo,
        NewFieldType.Guid => NativeTypes.Guid,
        NewFieldType.Decimal => NativeTypes.Numeric,
        NewFieldType.BigInt => NativeTypes.BigInt,
        NewFieldType.DateTime2 => NativeTypes.ExtendedDateTime,
        _ => 0,
    };

    /// <summary>
    /// Update <c>RowCount</c> (by <paramref name="rowCountDelta"/>) and increment <c>UniqueEntryCount</c> (<c>word1</c>)
    /// on the named physical indexes of a TableDef page (<see cref="TableDefUpdater.TryUpdateCounts"/>;
    /// evidence/r-q28-schema-write-open/pair-sql-*, pair-ado-*, evidence/r-q34-ddl-sweep/alt-check-*).
    /// </summary>
    private sealed class TableDefUniqueCountsDelta(int[] physicalIndexes, FormatDescriptor d, int rowCountDelta = 0) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (!TableDefUpdater.TryUpdateCounts(decodedPage, rowCountDelta, autoNumberFloor: null, physicalIndexes, d, out string? failure))
            {
                throw new FormatViolationException($"TableDef UniqueEntryCount update: {failure}");
            }
        }
    }

    /// <summary>
    /// Shrink a single-page TableDef in place when removing a column that failed validation during draft
    /// <c>TableDefs.Append</c>, then mark it dropped (<see cref="DroppedTableDefKind"/>, <c>0x08</c>) while preserving
    /// leftover bytes beyond the 4-byte <c>FF FF 00 00</c> stream terminator
    /// (<c>evidence/r-q49-dt2-draftprops/draft-props-errors-accdb</c> pages 48, 50, 56; <c>-mdb</c> pages 25, 27, 33).
    /// </summary>
    private sealed class ShrinkAndDropTableDefDelta(TableDefSpec shrunkSpec, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            byte[] encoded = new byte[d.PageSize];
            int len = TableDefEncoder.Encode(encoded, shrunkSpec, d);
            encoded.AsSpan(0, len).CopyTo(decodedPage);
            if (len + 2 <= decodedPage.Length)
            {
                decodedPage[len] = 0;
                decodedPage[len + 1] = 0;
            }
            decodedPage[d.DataPage.Kind.Offset] = DroppedTableDefKind;
        }
    }

    /// <summary>
    /// Delete the last live slot of an LVAL page and mark the emptied page released (<c>0x01 -&gt; 0x09</c>,
    /// <see cref="DataPages.MarkReleased"/>; evidence/r-q28-schema-write-open/dao-long30-26, dao-long30-27).
    /// </summary>
    private sealed class LvalDeleteAndReleaseDelta(byte slot, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (!DataPages.TryDeleteSlot(decodedPage, slot, d, out string? failure, lval: true))
            {
                throw new FormatViolationException($"LVAL page delete: {failure}");
            }
            DataPages.MarkReleased(decodedPage, d);
        }
    }

    /// <summary>
    /// Patch the fixed 4-byte <c>Flags</c> column of an <c>MSysObjects</c> live row in place without disturbing vacated
    /// bytes (evidence/r-q39-querydef-bytes: union sets 0x80 immediately after LvProp spill; action/crosstab/DDL/passthrough
    /// set family flags in the 5th commit).
    /// </summary>
    private sealed class ObjectFlagsDelta(byte slot, int flagsFixedOffset, int flags, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (DataPages.CheckedSlot(decodedPage, slot, d, out string? failure) is not { } view)
            {
                throw new FormatViolationException($"MSysObjects Flags patch on slot {slot}: {failure}");
            }
            int offset = view.Start + d.Row.FixedBase + flagsFixedOffset;
            if (offset + 4 > view.End)
            {
                throw new FormatViolationException($"MSysObjects Flags patch on slot {slot} runs past row end");
            }
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(decodedPage.Slice(offset, 4), flags);
        }
    }

    /// <summary>
    /// One catalog change being compiled on its participant: each edit is applied as it is made, so the next compiled
    /// row or allocation sees it, and kept with its lock closure for the change's roles and footprint.
    /// </summary>
    private sealed class Work(FileParticipant participant)
    {
        private readonly List<PageEdit> _edits = [];
        private readonly List<LockResource> _footprint = [];
        private readonly HashSet<LockResource> _footprintSet = [];
        private readonly List<uint> _releasedAtClose = [];
        private HashSet<uint>? _releasedAtCloseSet;
        private readonly List<uint> _reservedExtentPages = [];
        private HashSet<uint>? _reservedExtentPagesSet;
        private readonly List<uint> _consumedReservedPages = [];
        private HashSet<uint>? _consumedReservedPagesSet;
        private readonly List<uint> _releasedFromPendingClose = [];
        private HashSet<uint>? _releasedFromPendingCloseSet;
        private readonly List<uint> _allocatedGlobalMapPages = [];
        private HashSet<uint>? _allocatedGlobalMapPagesSet;
        private bool _hasReservedExtent;
        private ulong _baseExtentPages;
        private string? _failure;

        public PrivateOverlay Overlay => participant.Overlay;

        public void Fail(string failure) => _failure = failure;

        public bool Apply(PageEdit e)
        {
            EditResult edited = participant.Edit(e.Page, e.Delta);
            if (!edited.Succeeded)
            {
                _failure = $"page {e.Page} could not take the catalog change: {edited.Failure} {edited.Detail}";
                return false;
            }
            _edits.Add(e);
            Lock(new LockResource(e.Page, e.Role switch
            {
                PageRole.Map => LockPurpose.Map,
                PageRole.Index => LockPurpose.IndexLeaf,
                PageRole.Catalog => LockPurpose.TableDef,
                _ => LockPurpose.DataPage,
            }));
            return true;
        }

        public uint? Allocate(PageAllocator allocator, bool skipFirstFree = false, bool allowInteriorReserved = false, bool allowFreeInsideExtent = false)
        {
            if (allocator.HasSessionReservedPages)
            {
                if (!allocator.TryAllocateFromReserved(participant.Overlay, out uint reserved, out _failure, allowInteriorReserved))
                {
                    return null;
                }
                return reserved;
            }
            List<PageEdit> mapEdits = [];
            if (allocator.HadSessionReservedPages)
            {
                if (!allocator.TryAllocateNextExtent(participant.Overlay, mapEdits, out uint nextPage, out _failure, allowFreeInsideExtent: allowFreeInsideExtent))
                {
                    return null;
                }
                foreach (PageEdit mapEdit in mapEdits)
                {
                    if (!Apply(mapEdit))
                    {
                        return null;
                    }
                }
                return nextPage;
            }
            if (!allocator.TryAllocate(participant.Overlay, mapEdits, out uint page, out _failure, skipFirstFree))
            {
                return null;
            }
            foreach (PageEdit mapEdit in mapEdits)
            {
                if (!Apply(mapEdit))
                {
                    return null;
                }
            }
            return page;
        }

        private Dictionary<(TableDefinition Table, string Name), MutationSemantics>? _semanticsCache;

        private MutationSemantics GetOrCompileCatalogSemantics(SchemaWriter owner, TableDefinition table, string name)
        {
            if (ReferenceEquals(table, owner._catalog.ObjectTable) && string.Equals(name, "MSysObjects", StringComparison.Ordinal))
            {
                return owner.ObjectSemantics;
            }
            _semanticsCache ??= new Dictionary<(TableDefinition Table, string Name), MutationSemantics>(TableNameSemanticsKeyComparer.Instance);
            var key = (table, name);
            if (!_semanticsCache.TryGetValue(key, out MutationSemantics? cached))
            {
                cached = MutationSemantics.Compile(name, table, null, NoRules.Instance, owner._d.IndexDescriptor);
                _semanticsCache[key] = cached;
            }
            return cached;
        }

        /// <summary>Insert one catalog row through the one row compiler.</summary>
        public bool Insert(
            SchemaWriter owner,
            TableDefinition table,
            NativeValue[] values,
            out RowId inserted,
            ulong? extent = null,
            PageAllocator? externalAllocator = null,
            bool deferTableDefCountUpdate = false)
        {
            inserted = default;
            MutationSemantics semantics = GetOrCompileCatalogSemantics(owner, table, table.FirstPage.ToString());
            CompiledChange compiled = owner.Writer(table, extent).CompileInsert(
                semantics,
                values,
                null,
                participant.Overlay,
                externalAllocator: externalAllocator,
                deferTableDefCountUpdate: deferTableDefCountUpdate);
            if (!Take(compiled, $"a row of TableDef {table.FirstPage}"))
            {
                return false;
            }
            if (compiled.Change!.InsertedRow is not { } root)
            {
                _failure = $"a row of TableDef {table.FirstPage}: insert returned no RowId";
                return false;
            }
            inserted = root;
            return true;
        }

        /// <summary>Delete one catalog row through the one row compiler.</summary>
        public bool Delete(
            SchemaWriter owner,
            TableDefinition table,
            RowId root,
            ulong? extent = null,
            bool deferTableDefCounts = false,
            bool catalogDelete = false,
            List<uint>? releasedAtClose = null)
        {
            MutationSemantics semantics = GetOrCompileCatalogSemantics(owner, table, table.FirstPage.ToString());
            CompiledChange compiled = owner.Writer(table, extent).CompileDelete(
                semantics,
                root,
                participant.Overlay,
                deferTableDefCounts: deferTableDefCounts,
                catalogDelete: catalogDelete);
            if (!Take(compiled, $"row {root} of TableDef {table.FirstPage}"))
            {
                return false;
            }
            if (releasedAtClose is not null && compiled.Change!.ReleasedAtClose.Count > 0)
            {
                releasedAtClose.AddRange(compiled.Change.ReleasedAtClose);
            }
            return true;
        }

        /// <summary>Update one catalog row in place through the one row compiler (<see cref="SameWidthWriter.Compile"/>).</summary>
        public bool UpdateRow(
            SchemaWriter owner,
            TableDefinition table,
            string tableName,
            RowId root,
            Action<NativeValue[]> mutate,
            ulong? extent = null)
        {
            var source = new PageSource(owner._cache, participant.Overlay);
            using RowView? resolved = RowResolver.Resolve(source, owner._d, root, out TraversalFailure? failure);
            if (resolved is not { } row)
            {
                _failure = $"{tableName} row {root} cannot be read: {failure?.Predicate ?? "deleted"}";
                return false;
            }
            var values = new NativeValue[table.Columns.Count];
            for (int i = 0; i < table.Columns.Count; i++)
            {
                NativeValue read = FieldDecoder.Read(row, table, table.Columns[i], source, owner._d);
                if (read.Kind == NativeKind.Failed)
                {
                    _failure = $"{tableName} row {root} column '{table.Columns[i].Name}': {read.Failure}";
                    return false;
                }
                values[i] = read;
            }
            mutate(values);
            MutationSemantics semantics = GetOrCompileCatalogSemantics(owner, table, tableName);
            return Take(owner.Writer(table, extent).Compile(semantics, root, values, participant.Overlay), $"{tableName} row {root}");
        }

        /// <summary>The table's MSysObjects DateUpdate set in place, a same-width Edit of its row (r-q11 create-then-index).</summary>
        public bool SetDateUpdate(SchemaWriter owner, CatalogEntry entry, ulong dateUpdateBits, ulong? extent = null, int? updatedFlags = null) =>
            UpdateRow(
                owner,
                owner._catalog.ObjectTable,
                "MSysObjects",
                entry.Root,
                values =>
                {
                    values[Ordinal(owner._catalog.ObjectTable, "DateUpdate")] = new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits };
                    if (updatedFlags is int nextFlags)
                    {
                        values[Ordinal(owner._catalog.ObjectTable, "Flags")] = Long(nextFlags);
                    }
                },
                extent);

        public CompiledChange NotWritten() => SchemaWriter.NotWritten(_failure);

        public CompiledChange Change(
            PageCache cache,
            IReadOnlyList<uint>? releasedAtClose = null,
            bool hasReservedExtent = false,
            IReadOnlyList<uint>? reservedExtentPages = null,
            IReadOnlyList<uint>? consumedReservedPages = null,
            IReadOnlyList<uint>? releasedFromPendingClose = null,
            bool replacesPendingRetiredChain = false,
            IReadOnlyList<uint>? nextPendingRetiredChainPages = null,
            IReadOnlyList<uint>? allocatedGlobalMapPages = null,
            ulong baseExtentPages = 0,
            bool allocatedNextExtent = false,
            bool isAlterAddColumn = false)
        {
            ulong mergedBaseExtent = baseExtentPages;
            if (_baseExtentPages > 0 && (mergedBaseExtent == 0 || _baseExtentPages < mergedBaseExtent))
            {
                mergedBaseExtent = _baseExtentPages;
            }
            return new(new PhysicalChange(cache, _edits, _footprint)
            {
                AllocatedGlobalMapPages = MergePages(allocatedGlobalMapPages, _allocatedGlobalMapPages),
                BaseExtentPages = mergedBaseExtent,
                ReleasedAtClose = MergePages(releasedAtClose, _releasedAtClose),
                HasReservedExtent = hasReservedExtent || _hasReservedExtent,
                AllocatedNextExtent = allocatedNextExtent,
                IsAlterAddColumn = isAlterAddColumn,
                ReservedExtentPages = MergePages(reservedExtentPages, _reservedExtentPages),
                ConsumedReservedPages = MergePages(consumedReservedPages, _consumedReservedPages),
                ReleasedFromPendingClose = MergePages(releasedFromPendingClose, _releasedFromPendingClose),
                ReplacesPendingRetiredChain = replacesPendingRetiredChain,
                NextPendingRetiredChainPages = nextPendingRetiredChainPages ?? [],
            }, null);
        }

        private bool Take(CompiledChange compiled, string what)
        {
            if (compiled.Change is not { } change)
            {
                _failure = $"{what}: {compiled.NotWritten}";
                return false;
            }
            foreach (PageEdit e in change.Edits)
            {
                EditResult edited = participant.Edit(e.Page, e.Delta);
                if (!edited.Succeeded)
                {
                    _failure = $"{what}: page {e.Page} could not take the catalog change: {edited.Failure} {edited.Detail}";
                    return false;
                }
                _edits.Add(e);
            }
            foreach (LockResource r in change.Footprint)
            {
                Lock(r);
            }
            AppendUnique(_releasedAtClose, ref _releasedAtCloseSet, change.ReleasedAtClose);
            if (change.HasReservedExtent)
            {
                _hasReservedExtent = true;
            }
            AppendUnique(_reservedExtentPages, ref _reservedExtentPagesSet, change.ReservedExtentPages);
            AppendUnique(_consumedReservedPages, ref _consumedReservedPagesSet, change.ConsumedReservedPages);
            AppendUnique(_releasedFromPendingClose, ref _releasedFromPendingCloseSet, change.ReleasedFromPendingClose);
            AppendUnique(_allocatedGlobalMapPages, ref _allocatedGlobalMapPagesSet, change.AllocatedGlobalMapPages);
            if (change.BaseExtentPages > 0 && (_baseExtentPages == 0 || change.BaseExtentPages < _baseExtentPages))
            {
                _baseExtentPages = change.BaseExtentPages;
            }
            return true;
        }

        private static void AppendUnique(List<uint> target, ref HashSet<uint>? seen, IReadOnlyList<uint> source)
        {
            if (source.Count == 0)
            {
                return;
            }
            if (seen is null && target.Count + source.Count > 16)
            {
                seen = new HashSet<uint>(target);
            }
            if (seen is not null)
            {
                for (int i = 0; i < source.Count; i++)
                {
                    uint page = source[i];
                    if (seen.Add(page))
                    {
                        target.Add(page);
                    }
                }
                return;
            }
            for (int i = 0; i < source.Count; i++)
            {
                uint page = source[i];
                if (!target.Contains(page))
                {
                    target.Add(page);
                }
            }
        }

        private static IReadOnlyList<uint> MergePages(IReadOnlyList<uint>? explicitPages, List<uint> accumulated)
        {
            if (accumulated.Count == 0)
            {
                return explicitPages ?? [];
            }
            if (explicitPages is null || explicitPages.Count == 0)
            {
                return [.. accumulated];
            }
            List<uint> merged = [.. explicitPages];
            HashSet<uint>? seen = null;
            AppendUnique(merged, ref seen, accumulated);
            return merged;
        }

        private void Lock(LockResource r)
        {
            if (_footprintSet.Add(r))
            {
                _footprint.Add(r);
            }
        }
    }

    /// <summary>The system tables are compiled without a property blob: no default or rule is ever bound.</summary>
    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();

        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) => throw new InvalidOperationException("A system table binds no default.");

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) => throw new InvalidOperationException("A system table binds no rule.");

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) => throw new InvalidOperationException("A system table binds no rule.");
    }

    private static bool TryUnoverflowRootRow(Span<byte> page, int slot, ReadOnlySpan<byte> body, FormatDescriptor d, out string? failure)
    {
        DataPageRules r = d.DataPage;
        failure = null;
        if (page.Length != d.PageSize || page[r.Kind.Offset] != 0x01 || DataPages.IsLvalPage(page, d))
        {
            failure = "page is not an ordinary data page";
            return false;
        }
        if (body.IsEmpty)
        {
            failure = "empty row body";
            return false;
        }
        if (DataPages.CheckedSlot(page, slot, d, out failure) is not { } target)
        {
            return false;
        }
        if (target.Deleted || !target.Overflow)
        {
            failure = $"slot {slot} is not an overflow root";
            return false;
        }
        int growth = body.Length - target.Length;
        int count = (int)r.RowCount.Read(page);
        int minStart = d.PageSize;
        for (int i = 0; i < count; i++)
        {
            if (DataPages.CheckedSlot(page, i, d, out failure) is not { } s)
            {
                return false;
            }
            minStart = s.Start;
        }
        int directoryEnd = r.SlotBase + (count * r.SlotEntryBytes);
        int free = (int)r.FreeCount.Read(page);
        if (free != minStart - directoryEnd)
        {
            failure = $"data page FreeCount {free} does not match free gap {minStart - directoryEnd}";
            return false;
        }
        if (growth > free)
        {
            failure = $"un-overflowing grows slot by {growth} bytes and page has {free} free";
            return false;
        }
        if (growth != 0 && target.Start > minStart)
        {
            page.Slice(minStart, target.Start - minStart).CopyTo(page.Slice(minStart - growth, target.Start - minStart));
        }
        int start = target.Start - growth;
        body.CopyTo(page.Slice(start, body.Length));
        int at = r.SlotBase + (slot * r.SlotEntryBytes);
        page[at] = (byte)(start & 0xFF);
        page[at + 1] = (byte)((start >> 8) & 0xFF);
        ushort flagMask = (ushort)~r.RowOffsetMask;
        for (int j = slot + 1; j < count; j++)
        {
            int pos = r.SlotBase + (j * r.SlotEntryBytes);
            ushort raw = (ushort)(page[pos] | (page[pos + 1] << 8));
            int shifted = (raw & r.RowOffsetMask) - growth;
            ushort updated = (ushort)((raw & flagMask) | shifted);
            page[pos] = (byte)(updated & 0xFF);
            page[pos + 1] = (byte)((updated >> 8) & 0xFF);
        }
        r.FreeCount.Write(page, (ulong)(free - growth));
        return true;
    }

    private static bool TryDeleteOverflowTargetSlot(Span<byte> page, int slot, FormatDescriptor d, out bool isEmpty, out string? failure)
    {
        DataPageRules r = d.DataPage;
        isEmpty = false;
        failure = null;
        if (page.Length != d.PageSize || page[r.Kind.Offset] != 0x01 || DataPages.IsLvalPage(page, d))
        {
            failure = "page is not an ordinary data page";
            return false;
        }
        if (DataPages.CheckedSlot(page, slot, d, out failure) is not { } target)
        {
            return false;
        }
        if (!target.Deleted || target.Overflow)
        {
            failure = $"slot {slot} is not an overflow target";
            return false;
        }
        int count = (int)r.RowCount.Read(page);
        int minStart = d.PageSize;
        for (int i = 0; i < count; i++)
        {
            if (DataPages.CheckedSlot(page, i, d, out failure) is not { } s)
            {
                return false;
            }
            minStart = s.Start;
        }
        int directoryEnd = r.SlotBase + (count * r.SlotEntryBytes);
        int free = (int)r.FreeCount.Read(page);
        if (free != minStart - directoryEnd)
        {
            failure = $"data page FreeCount {free} does not match free gap {minStart - directoryEnd}";
            return false;
        }
        int length = target.Length;
        if (length > 0 && target.Start > minStart)
        {
            page.Slice(minStart, target.Start - minStart).CopyTo(page.Slice(minStart + length, target.Start - minStart));
        }
        int at = r.SlotBase + (slot * r.SlotEntryBytes);
        ushort deletedWord = (ushort)(r.DeletedFlag | r.OverflowFlag | target.End);
        page[at] = (byte)(deletedWord & 0xFF);
        page[at + 1] = (byte)((deletedWord >> 8) & 0xFF);
        ushort flagMask = (ushort)~r.RowOffsetMask;
        for (int j = slot + 1; j < count; j++)
        {
            int pos = r.SlotBase + (j * r.SlotEntryBytes);
            ushort raw = (ushort)(page[pos] | (page[pos + 1] << 8));
            int shifted = (raw & r.RowOffsetMask) + length;
            ushort updated = (ushort)((raw & flagMask) | shifted);
            page[pos] = (byte)(updated & 0xFF);
            page[pos + 1] = (byte)((updated >> 8) & 0xFF);
        }
        r.FreeCount.Write(page, (ulong)(free + length));
        isEmpty = true;
        ushort bothDeleted = (ushort)(r.DeletedFlag | r.OverflowFlag);
        for (int i = 0; i < count; i++)
        {
            int pos = r.SlotBase + (i * r.SlotEntryBytes);
            ushort raw = (ushort)(page[pos] | (page[pos + 1] << 8));
            if ((raw & bothDeleted) != bothDeleted)
            {
                isEmpty = false;
                break;
            }
        }
        return true;
    }

    private sealed class UnoverflowRootRowDelta(byte slot, byte[] rowBytes, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (!TryUnoverflowRootRow(decodedPage, slot, rowBytes, d, out string? failure))
            {
                throw new FormatViolationException($"MSysObjects un-overflow root row: {failure}");
            }
        }
    }

    private sealed class OverflowTargetDeleteAndReleaseDelta(byte slot, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (!TryDeleteOverflowTargetSlot(decodedPage, slot, d, out _, out string? failure))
            {
                throw new FormatViolationException($"MSysObjects overflow target delete: {failure}");
            }
            DataPages.MarkReleased(decodedPage, d);
        }
    }

    private static bool TryReplaceSameSizeOverflowTargetRow(Span<byte> page, int slot, ReadOnlySpan<byte> body, FormatDescriptor d, out string? failure)
    {
        DataPageRules r = d.DataPage;
        failure = null;
        if (page.Length != d.PageSize || page[r.Kind.Offset] != 0x01 || DataPages.IsLvalPage(page, d))
        {
            failure = "page is not an ordinary data page";
            return false;
        }
        if (DataPages.CheckedSlot(page, slot, d, out failure) is not { } target)
        {
            return false;
        }
        if (!target.Deleted || target.Overflow)
        {
            failure = $"slot {slot} is not an overflow target";
            return false;
        }
        if (body.Length != target.Length)
        {
            failure = $"overflow target slot {slot} length {target.Length} != replacement {body.Length}";
            return false;
        }
        body.CopyTo(page.Slice(target.Start, target.Length));
        return true;
    }

    private sealed class SameSizeOverflowTargetReplaceDelta(byte slot, byte[] rowBytes, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (!TryReplaceSameSizeOverflowTargetRow(decodedPage, slot, rowBytes, d, out string? failure))
            {
                throw new FormatViolationException($"MSysObjects same-size overflow target replace: {failure}");
            }
        }
    }

    private sealed class SimLvalPage(uint page, bool isExisting, bool inFreeMap, int slots, int free, int otherLiveBytes)
    {
        public uint Page { get; } = page;
        public bool IsExisting { get; } = isExisting;
        public bool InFreeMap { get; set; } = inFreeMap;
        public int Slots { get; set; } = slots;
        public int Free { get; set; } = free;
        public int OtherLiveBytes { get; } = otherLiveBytes;
        public int CurrentRowBytes { get; set; }
        public bool Retired { get; set; }
    }

    private bool TrySelectSharedSpillTargetPage(
        Work work,
        PageSource source,
        PrivateOverlay overlay,
        LvalColumnMapSpec lvMaps,
        int blobLength,
        int needed,
        out uint? targetPage,
        out bool wasOldInFreeMap,
        uint? oldPage)
    {
        targetPage = null;
        wasOldInFreeMap = false;
        ulong currentExtent = PageAllocator.ExtentOf(_cache, _pageCount, overlay);
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, lvMaps.FreeMap, currentExtent, out TraversalFailure? freeMapFailure);
        if (freePages is null)
        {
            work.Fail($"MSysObjects.LvProp free map cannot be read: {freeMapFailure?.Predicate}");
            return false;
        }
        List<uint> lvalFree = [];
        List<(uint Page, int FreeBytes)> withRoom = [];
        foreach (uint candidate in freePages)
        {
            if (oldPage is { } op && candidate == op)
            {
                wasOldInFreeMap = true;
            }
            using PinLeaseResult pin = source.PinLease(candidate);
            if (pin.Succeeded && DataPages.IsLvalPage(pin.Bytes, _d))
            {
                lvalFree.Add(candidate);
                int freeBytes = (int)_d.DataPage.FreeCount.Read(pin.Bytes);
                int rowCount = (int)_d.DataPage.RowCount.Read(pin.Bytes);
                if (freeBytes >= needed && rowCount < _d.DataPage.WriterSlotLimit)
                {
                    withRoom.Add((candidate, freeBytes));
                }
            }
        }
        if (lvalFree.Count >= 3)
        {
            work.Fail($"MSysObjects.LvProp LVAL free map holds {lvalFree.Count} pages ({string.Join(", ", lvalFree)}): choosing among 3 or more free MSysObjects.LvProp LVAL pages is not recorded");
            return false;
        }
        if (withRoom.Count == 0 && lvalFree.Count >= 2)
        {
            work.Fail($"MSysObjects.LvProp LVAL free map already holds {lvalFree.Count} non-fitting pages ({string.Join(", ", lvalFree)}): allocating a 3rd concurrent MSysObjects.LvProp LVAL page is not recorded");
            return false;
        }
        if (withRoom.Count == 2)
        {
            if (blobLength <= LvalMultiFreeLowestAtOrBelow)
            {
                targetPage = withRoom[0].Page;
                return true;
            }
            if (blobLength >= LvalMultiFreeHighestAtOrAbove)
            {
                targetPage = withRoom[1].Page;
                return true;
            }
            work.Fail($"MSysObjects.LvProp blob ({blobLength} bytes) with 2 free-map pages having room ({string.Join(", ", withRoom.Select(p => $"page {p.Page}: {p.FreeBytes}B"))}) falls in the undecided {LvalMultiFreeLowestAtOrBelow + 1}..{LvalMultiFreeHighestAtOrAbove - 1}-byte band");
            return false;
        }
        if (withRoom.Count == 1)
        {
            uint candidate = withRoom[0].Page;
            if (lvalFree.Count > 1)
            {
                bool expectedLowest = blobLength <= LvalMultiFreeLowestAtOrBelow && candidate == lvalFree[0];
                bool expectedHighest = blobLength >= LvalMultiFreeHighestAtOrAbove && candidate == lvalFree[^1];
                if (!expectedLowest && !expectedHighest)
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {lvalFree[0]} lacks room and page {candidate} follows ({blobLength} bytes): walking past a non-fitting MSysObjects.LvProp LVAL page is not recorded");
                    return false;
                }
            }
            targetPage = candidate;
            return true;
        }
        return true;
    }
}
