using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam.Transactions;

/// <summary>
/// <c>D-LARGE-5</c> dedicated UsageMap page relocation (A-04 §4.2,
/// <c>evidence/r-large-1/lfm-map-accdb</c> <c>b6060e83d5.a1</c>): when an expanded <c>Type 0x01</c> usage-map
/// declaration no longer fits inline on its host map page, relocates it to a fresh dedicated data page
/// (<c>owner = 0</c>, slot <c>0</c>, zero <c>0x4000</c> overflow stubs), deletes the old slot on the original map page,
/// and patches the owning 4-byte locator in the single- or multi-page <c>TableDef</c> stream inside the same
/// publication unit without mutating committed <see cref="TableDefinition"/> state.
/// </summary>
public static class UsageMapRelocator
{
    /// <summary>
    /// Replace <paramref name="currentMap"/> with <paramref name="newRefDecl"/> in place on
    /// <paramref name="currentMap"/>'s page when space permits; otherwise (when <paramref name="allowRelocation"/> is
    /// <see langword="true"/>) relocate it to a newly allocated dedicated <c>owner = 0</c> data page (slot <c>0</c>),
    /// mark old slot <c>currentMap.Row</c> deleted, and patch the owning 4-byte locator in
    /// <paramref name="tableDefFirstPage"/>'s TableDef stream (1 or 2 <see cref="BytePatch"/> edits across continuation
    /// boundaries). Never emits a <c>0x4000</c> overflow stub (ACE rejects those with DAO 3159 per <c>b6060e83d5.a1</c>).
    /// </summary>
    public static bool RelocateUsageMapIfNeeded(
        uint tableDefFirstPage,
        RowLocator currentMap,
        byte[] newRefDecl,
        PageCache cache,
        FormatDescriptor d,
        PageAllocator allocator,
        PrivateOverlay? seen,
        List<PageEdit> edits,
        out RowLocator effectiveMap,
        out bool relocated,
        out string? failure,
        bool allowRelocation = true)
    {
        effectiveMap = currentMap;
        relocated = false;
        failure = null;

        int maxSingleRowOnDedicatedPage = d.PageSize - d.DataPage.SlotBase - d.DataPage.SlotEntryBytes;
        if (newRefDecl.Length == 0 || newRefDecl.Length > maxSingleRowOnDedicatedPage)
        {
            failure = $"usage map declaration of {newRefDecl.Length} bytes exceeds single-row page capacity {maxSingleRowOnDedicatedPage} (overflow stubs on usage maps are forbidden by D-LARGE-5 / LFM-MAP)";
            return false;
        }

        byte[]? mapBytes = ReadEffectivePage(currentMap.Page, cache, seen, edits);
        if (mapBytes is null)
        {
            failure = $"map page {currentMap.Page} could not be pinned";
            return false;
        }

        // Fast path: replace in place on the existing map page whenever space permits (100% ACE-identical below 2 GiB).
        if (DataPages.TryReplaceRow(mapBytes.ToArray(), currentMap.Row, newRefDecl, d, out string? replaceFailure))
        {
            edits.Add(new PageEdit(currentMap.Page, new DataPageReplaceRowDelta(currentMap.Row, newRefDecl, d), PageRole.Map));
            return true;
        }

        if (!allowRelocation)
        {
            failure = replaceFailure;
            return false;
        }

        // Dry-run TableDef locator lookup and old-slot deletion BEFORE allocating a dedicated map page so any
        // structural mismatch aborts with zero partial edits or leaked allocations.
        if (!TryOpenEffectiveTableDefView(tableDefFirstPage, cache, d, seen, edits, out TableDefSegmentView? tdefView, out failure)
            || tdefView is null)
        {
            return false;
        }
        if (!TableDefUsageMapLocator.TryFindLocatorOffset(tdefView, currentMap, d, out long logicalOffset, out failure))
        {
            return false;
        }
        if (!DataPages.TryDeleteSlot(mapBytes.ToArray(), currentMap.Row, d, out string? deleteDryRunFailure))
        {
            failure = $"cannot retire old usage map slot {currentMap}: {deleteDryRunFailure}";
            return false;
        }

        // Allocate the dedicated owner=0 UsageMap data page.
        List<PageEdit> allocEdits = [];
        if (!AllocatePage(allocator, seen, allocEdits, out uint newMapPage, out failure))
        {
            return false;
        }

        var newLocator = new RowLocator(newMapPage, 0);
        if (!TableDefUsageMapLocator.TryBuildLocatorPatches(tdefView, logicalOffset, newLocator, out var tdefPatches, out failure))
        {
            return false;
        }

        byte[] newMapPageBytes = new byte[d.PageSize];
        DataPages.Initialize(newMapPageBytes, owner: 0, d);
        if (!DataPages.TryAppendRow(newMapPageBytes, newRefDecl, d, out byte newSlot, out failure) || newSlot != 0)
        {
            failure ??= $"expected dedicated usage map slot 0 on page {newMapPage}, got {newSlot}";
            return false;
        }

        edits.AddRange(allocEdits);
        edits.Add(new PageEdit(newMapPage, new WholePage(newMapPageBytes), PageRole.Map));
        edits.Add(new PageEdit(currentMap.Page, new DataPageDeleteDelta(currentMap.Row, d, release: false), PageRole.Map));
        foreach ((uint patchPage, int patchOffset, byte[] patchBytes) in tdefPatches)
        {
            edits.Add(new PageEdit(patchPage, new BytePatch(patchOffset, patchBytes), PageRole.Catalog));
        }

        effectiveMap = newLocator;
        relocated = true;
        return true;
    }

    /// <summary>
    /// Resolve the live <see cref="TableDefinition"/> as seen through <paramref name="seen"/> and pending
    /// <paramref name="edits"/> so multi-statement transactions and same-statement writes observe relocated UsageMap
    /// locators without speculatively mutating committed <see cref="TableDefinition"/> state (A-04 §4.2 <c>N6</c>).
    /// </summary>
    public static TableDefinition? DecodeEffectiveTableDef(
        uint tableDefFirstPage,
        PageCache cache,
        FormatDescriptor d,
        PrivateOverlay? seen,
        IReadOnlyList<PageEdit>? edits,
        out string? failure)
    {
        if (!TryOpenEffectiveTableDefView(tableDefFirstPage, cache, d, seen, edits, out TableDefSegmentView? view, out failure)
            || view is null)
        {
            return null;
        }
        return TableDefDecoder.Decode(view, tableDefFirstPage, d, out failure);
    }

    /// <summary>
    /// Resolve a static <paramref name="table"/> map locator against the effective TableDef in <paramref name="seen"/>
    /// and <paramref name="edits"/> (fast no-op when no TableDef segment page has been touched in either).
    /// </summary>
    public static RowLocator ResolveEffectiveMapLocator(
        TableDefinition table,
        RowLocator staticMap,
        PageCache cache,
        FormatDescriptor d,
        PrivateOverlay? seen,
        IReadOnlyList<PageEdit>? edits,
        ulong knownStructuralSerial = 0)
    {
        bool anyTdefTouched = false;
        bool hasStructuralCommits = cache.HasAnyStructuralCommit;
        for (int i = 0; i < table.Segments.Count && !anyTdefTouched; i++)
        {
            uint segPage = table.Segments[i].Page;
            if (hasStructuralCommits && cache.StructuralCommitSerial(segPage) > knownStructuralSerial)
            {
                anyTdefTouched = true;
                break;
            }
            if (seen is not null && seen.HasStructuralPageChange(segPage))
            {
                anyTdefTouched = true;
                break;
            }
            if (edits is not null)
            {
                for (int e = 0; e < edits.Count; e++)
                {
                    if (edits[e].Page == segPage && !edits[e].Delta.PreservesTableDefMapLocators)
                    {
                        anyTdefTouched = true;
                        break;
                    }
                }
            }
        }
        if (!anyTdefTouched)
        {
            return staticMap;
        }

        TableDefinition? live = DecodeEffectiveTableDef(table.FirstPage, cache, d, seen, edits, out _);
        if (live is null)
        {
            return staticMap;
        }
        if (table.OwnedMap == staticMap)
        {
            return live.OwnedMap;
        }
        if (table.FreeMap == staticMap)
        {
            return live.FreeMap;
        }
        for (int i = 0; i < table.PhysicalIndexes.Count && i < live.PhysicalIndexes.Count; i++)
        {
            if (table.PhysicalIndexes[i].OwnedMap == staticMap)
            {
                return live.PhysicalIndexes[i].OwnedMap;
            }
        }
        for (int i = 0; i < table.LongValueMaps.Count && i < live.LongValueMaps.Count; i++)
        {
            if (table.LongValueMaps[i].OwnedMap == staticMap)
            {
                return live.LongValueMaps[i].OwnedMap;
            }
            if (table.LongValueMaps[i].FreeMap == staticMap)
            {
                return live.LongValueMaps[i].FreeMap;
            }
        }
        return staticMap;
    }

    /// <summary>
    /// Resolve a physical index's ownership map locator against the effective TableDef in <paramref name="source"/>
    /// (fast O(1) no-op when no TableDef segment page has been modified in the active overlay or working pages).
    /// </summary>
    internal static RowLocator ResolveEffectiveIndexOwnedMap(
        uint tableDefFirstPage,
        int physicalIndexNumber,
        RowLocator staticOwnedMap,
        PageSource source,
        FormatDescriptor d,
        ulong knownStructuralSerial = 0)
    {
        if (tableDefFirstPage == 0 || staticOwnedMap.Page == 0)
        {
            return staticOwnedMap;
        }
        PrivateOverlay? overlay = source.Overlay;
        bool hasStructuralCommits = source.Cache.HasAnyStructuralCommit;
        if (!source.HasWorkingPages
            && !hasStructuralCommits
            && (overlay is null || overlay.ChangedPageCount == 0))
        {
            return staticOwnedMap;
        }
        bool anyTdefTouched = source.HasWorkingPages;
        if (!anyTdefTouched)
        {
            // Fast path: walk the TableDef continuation chain (typically 1 page) checking overlay structural changes
            // and committed structural serials in O(1) without allocating.
            uint seg = tableDefFirstPage;
            for (int depth = 0; seg != 0 && depth < 64; depth++)
            {
                if ((hasStructuralCommits && source.Cache.StructuralCommitSerial(seg) > knownStructuralSerial)
                    || (overlay is not null && overlay.HasStructuralPageChange(seg)))
                {
                    anyTdefTouched = true;
                    break;
                }
                using PinLeaseResult pin = source.PinLease(seg);
                if (!pin.Succeeded || pin.Bytes.Length != d.PageSize)
                {
                    break;
                }
                uint next = (uint)d.TableDef.NextPage.Read(pin.Bytes);
                if (next == seg)
                {
                    break;
                }
                seg = next;
            }
        }
        if (!anyTdefTouched)
        {
            return staticOwnedMap;
        }
        return DecodeEffectiveIndexOwnedMapSlow(tableDefFirstPage, physicalIndexNumber, staticOwnedMap, source, d);
    }

    private static RowLocator DecodeEffectiveIndexOwnedMapSlow(
        uint tableDefFirstPage,
        int physicalIndexNumber,
        RowLocator staticOwnedMap,
        PageSource source,
        FormatDescriptor d)
    {
        TableDefSegmentView? view = TableDefSegmentView.Open(
            tableDefFirstPage,
            p => source.TryGetWorkingPage(p, out byte[]? working) && working is not null
                ? new ReadOnlyMemory<byte>(working)
                : PinCopyAndDispose(source, p),
            d,
            maxPages: 64,
            out _);
        if (view is not null && TableDefDecoder.Decode(view, tableDefFirstPage, d, out _) is { } live)
        {
            for (int i = 0; i < live.PhysicalIndexes.Count; i++)
            {
                if (live.PhysicalIndexes[i].Number == physicalIndexNumber)
                {
                    return live.PhysicalIndexes[i].OwnedMap;
                }
            }
        }
        return staticOwnedMap;
    }

    private static ReadOnlyMemory<byte>? PinCopyAndDispose(PageSource source, uint page)
    {
        using PinLeaseResult pin = source.PinLease(page);
        return pin.Succeeded ? new ReadOnlyMemory<byte>(pin.Bytes.ToArray()) : null;
    }

    internal static bool TryOpenEffectiveTableDefView(
        uint tableDefFirstPage,
        PageCache cache,
        FormatDescriptor d,
        PrivateOverlay? seen,
        IReadOnlyList<PageEdit>? edits,
        out TableDefSegmentView? view,
        out string? failure)
    {
        view = TableDefSegmentView.Open(
            tableDefFirstPage,
            p => ReadEffectivePage(p, cache, seen, edits) is { } bytes ? new ReadOnlyMemory<byte>(bytes) : null,
            d,
            maxPages: 64,
            out failure);
        return view is not null;
    }

    internal static byte[]? ReadEffectivePage(uint page, PageCache cache, PrivateOverlay? seen, IReadOnlyList<PageEdit>? edits)
    {
        byte[]? bytes = null;
        if (edits is not null)
        {
            for (int i = 0; i < edits.Count; i++)
            {
                PageEdit e = edits[i];
                if (e.Page != page)
                {
                    continue;
                }
                if (e.Delta.ReplacesPage)
                {
                    bytes ??= new byte[cache.PageSize];
                }
                else if (bytes is null)
                {
                    using PinLeaseResult pin = new PageSource(cache, seen).PinLease(page);
                    if (!pin.Succeeded)
                    {
                        return null;
                    }
                    bytes = pin.Bytes.ToArray();
                }
                e.Delta.Apply(bytes);
            }
        }
        if (bytes is not null)
        {
            return bytes;
        }
        using PinLeaseResult basePin = new PageSource(cache, seen).PinLease(page);
        return basePin.Succeeded ? basePin.Bytes.ToArray() : null;
    }

    private static bool AllocatePage(PageAllocator allocator, PrivateOverlay? seen, List<PageEdit> globalEdits, out uint page, out string? failure)
    {
        if (allocator.HasSessionReservedPages)
        {
            return allocator.TryAllocateFromReserved(seen, out page, out failure);
        }
        if (allocator.HadSessionReservedPages)
        {
            return allocator.TryAllocateNextExtent(seen, globalEdits, out page, out failure, allowFreeInsideExtent: allocator.AllowInteriorReserved);
        }
        return allocator.TryAllocate(seen, globalEdits, out page, out failure);
    }
}
