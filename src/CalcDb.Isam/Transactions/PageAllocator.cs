using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Storage;
using System.Runtime.CompilerServices;

namespace CalcDb.Isam.Transactions;

/// <summary>
/// The allocation of new pages against the global allocation map (II-04 "Allocate new owner page", "Global allocation/free
/// map": allocation removes the free bit, deallocation adds it; W-07/native-metadata-write, and the new data, index and
/// LVAL pages of W-05/growth-structural-closure). It reads page <see cref="MapRules.GlobalMapPage"/> as the writer's overlay
/// shows it, so the operation's earlier allocations are seen, and hands out the lowest free page, inside the file or at its
/// end; the caller writes the page whole:
/// <list type="bullet">
/// <item>Inside the file, a freed page is taken before the file grows, even one another table owned
/// (evidence/r-q16-overflow: grow-row2-plus-30 takes page 122, freed when Au4's last row was deleted, and rewrites it with
/// zero fill; lower-free-grow-row2-plus-30 takes 110 before 122; R-FMT-2 "Overflow / deletion, Map ownership and
/// growth").</item>
/// <item>At the end otherwise: no-free-grow-row2-plus-30 appends 123; the new table's TableDef and map page land at pages
/// 42 and 43 of the 42-page empty ACCDB (evidence/r-q11-ddl-closure/create-one-long; create-primary-key and
/// create-then-index add the index leaf 44, create-two-tables the second table's 44 and 45); the rows and leaves of
/// evidence/r-q7-index-prefix/long-split take 45 to 51 in the order they need them (KeptPageReplayTests).</item>
/// </list>
/// One allocator hands out distinct pages: the pages it gave are not offered again before the caller's global-map edits
/// reach the overlay. Each allocated page grows <see cref="ExtentPages"/>; <see cref="PageCache.KnownExtentPages"/> is
/// raised only when a change actually publishes (<see cref="TransactionCoordinator"/>), so refused compilations and
/// rolled-back transactions leave no extent state behind. The publication's program appends a page past the file
/// (NativeProgram's Append targets). A session that changed page 1 commits once more at its Close (the page-0 counter;
/// r-q16-overflow, r-q11-ddl-closure): its Database does that.
/// </summary>
/// <remarks>
/// Refused by name: a global map that is not an inline declaration or whose inline window ends (its growth, II-04
/// "Global-map growth and its own allocation"). Open (r-q16-overflow): whether ACE takes the lowest free page or the first
/// free page of the session's extent (they coincide in every record), and a page freed earlier in the same session.
/// </remarks>
public sealed class PageAllocator
{
    private const string PendingRollbackExtentFailure =
        "page 1 holds a pending rollback extent reservation before Close (qualified.md R-TXN-1 TXN-STMT Open)";

    private static readonly ConditionalWeakTable<PageCache, GlobalAllocatorBlockHint> s_blockHints = new();

    private readonly PageCache _cache;
    private readonly FormatDescriptor _d;
    private readonly bool _allowPendingRollbackExtent;
    private readonly bool _allowNonContiguousReserved;
    private readonly bool _hadSessionReservedPages;
    private readonly bool _allowInteriorReserved;
    private readonly bool _allowPastExtentGap;
    private readonly HashSet<uint>? _allowedInteriorFreePages;
    private readonly HashSet<uint> _handedOut = [];
    private readonly HashSet<uint> _reservedBlockPages = [];
    private readonly List<uint> _sessionReservedPages = [];
    private readonly List<uint> _consumedReservedPages = [];
    private readonly List<uint> _newlyReservedExtentPages = [];
    private readonly List<uint> _zeroGapPages = [];
    private byte[]? _pendingPage1;
    private readonly Dictionary<uint, byte[]> _pendingBitmaps = [];
    // Wave 21B: validated per-allocator scan cursors avoiding repeated 4 KiB Page-1 / bitmap copies and
    // O(P^2) already-handed-out candidate skips during multi-page allocations (e.g. 65-page LVAL chains).
    private bool _inlineCursorValid;
    private PrivateOverlay? _inlineCursorOverlay;
    private ulong _inlineCursorOverlayGen;
    private ImageId _inlineCursorPage1Image;
    private ulong _inlineCursorPage1Serial;
    private int _inlineCursorByte;
    private bool _refCursorValid;
    private PrivateOverlay? _refCursorOverlay;
    private ulong _refCursorOverlayGen;
    private ImageId _refCursorPage1Image;
    private ulong _refCursorPage1Serial;
    private int _refCursorBlock;
    private int _refCursorByte;
    private uint _refCursorBmpPage;
    private bool _refCursorWasPendingBmp;
    private ImageId _refCursorBmpImage;
    private ulong _refCursorBmpSerial;
    private List<(uint Page, ImageId Image, ulong Serial)>? _refCursorSkippedBlocks;

    private void InvalidateScanCursors()
    {
        _inlineCursorValid = false;
        _refCursorValid = false;
        _refCursorSkippedBlocks?.Clear();
    }

    /// <summary>Whether this allocator promoted page 1 to a reference map or allocated a new <c>0x05</c> bitmap page.</summary>
    public bool PromotedOrExtendedGlobalMap { get; private set; }

    /// <summary>Whether this allocator permits consuming reserved pages inside <see cref="ExtentPages"/>.</summary>
    public bool AllowInteriorReserved => _allowInteriorReserved;

    /// <summary>Whether this allocator took a subsequent 32-page extent block via <see cref="TryAllocateNextExtent"/>.</summary>
    public bool AllocatedNextExtent { get; private set; }

    /// <summary>
    /// Maximum addressable page count enforced by this allocator (<see cref="LargeFileMode.StandardMaxPages"/> = 524,287
    /// for standard/unsealed files; <see cref="LargeFileMode.LargeFileMaxPages"/> = 16,777,216 for sealed
    /// <see cref="LargeFileState.LargeActive"/> ACCDBs; A-04 §§1.2, 6.3, <c>LFM-LIMIT</c> <c>700870f244.a1</c>).
    /// </summary>
    public ulong MaxPages { get; }

    /// <summary>
    /// Maximum <c>Type 0x01</c> bitmap-page pointer count permitted by this allocator (17 in standard mode, up to 513
    /// covering 64 GiB in <see cref="LargeFileState.LargeActive"/> mode; A-04 §§4.1, 6.3).
    /// </summary>
    public int MaxReferenceMapPointers =>
        MaxPages > LargeFileMode.StandardMaxPages
            ? MapDeclaration.MaxReferencePointers(_d)
            : LargeFileMode.StandardMaxReferenceMapPointers;

    /// <summary>Whether <c>D-LARGE-5</c> dedicated UsageMap page relocation is enabled on this allocator.</summary>
    public bool AllowsUsageMapRelocation { get; }

    /// <summary>
    /// True when an allocation attempt refused because it reached or exceeded <see cref="MaxPages"/> or
    /// <see cref="MaxReferenceMapPointers"/> (maps to DAO <c>3049</c> / <see cref="Edit.MutationError.DatabaseSizeLimit"/>;
    /// <c>evidence/r-large-1/lfm-limit-exact-wall-accdb</c> <c>700870f244.a1</c>).
    /// </summary>
    public bool HitDatabaseSizeLimit { get; private set; }

    /// <summary>
    /// True when this allocator handed out a page <c>&gt;= 524,287</c> or extended the global reference map past 17
    /// pointers (A-04 §6.3).
    /// </summary>
    public bool CrossedStandardExtent { get; private set; }

    internal void MarkDatabaseSizeLimit() => HitDatabaseSizeLimit = true;

    public PageAllocator(PageCache cache, FormatDescriptor d, ulong extentPages, ulong? maxPages = null, bool? allowUsageMapRelocation = null)
        : this(cache, d, extentPages, allowPendingRollbackExtent: false, maxPages: maxPages, allowUsageMapRelocation: allowUsageMapRelocation)
    {
    }

    public PageAllocator(
        PageCache cache,
        FormatDescriptor d,
        ulong extentPages,
        IReadOnlyList<uint>? sessionReservedPages,
        bool allowNonContiguousReserved = false,
        bool reusableExtentSession = false,
        bool allowInteriorReserved = false,
        bool allowPastExtentGap = false,
        IReadOnlyCollection<uint>? skipFreePages = null,
        IReadOnlyCollection<uint>? allowedInteriorFreePages = null,
        ulong? maxPages = null,
        bool? allowUsageMapRelocation = null)
        : this(cache, d, extentPages, allowPendingRollbackExtent: false, maxPages: maxPages, allowUsageMapRelocation: allowUsageMapRelocation)
    {
        _allowNonContiguousReserved = allowNonContiguousReserved;
        _hadSessionReservedPages = reusableExtentSession;
        _allowInteriorReserved = allowInteriorReserved;
        _allowPastExtentGap = allowPastExtentGap;
        if (allowedInteriorFreePages is not null)
        {
            _allowedInteriorFreePages = [.. allowedInteriorFreePages];
        }
        if (sessionReservedPages is { Count: > 0 })
        {
            _hadSessionReservedPages = true;
            _sessionReservedPages.AddRange(sessionReservedPages);
        }
        if (skipFreePages is not null)
        {
            foreach (uint skip in skipFreePages)
            {
                _reservedBlockPages.Add(skip);
            }
        }
    }

    internal PageAllocator(PageCache cache, FormatDescriptor d, ulong extentPages, bool allowPendingRollbackExtent, ulong? maxPages = null, bool? allowUsageMapRelocation = null)
    {
        _cache = cache;
        _d = d;
        _allowPendingRollbackExtent = allowPendingRollbackExtent;
        ExtentPages = Math.Max(extentPages, cache.KnownExtentPages);
        ulong resolvedMax = maxPages ?? DetectDefaultMaxPages(cache, d);
        MaxPages = Math.Min(resolvedMax, LargeFileMode.LargeFileMaxPages);
        AllowsUsageMapRelocation = allowUsageMapRelocation ?? (MaxPages > LargeFileMode.StandardMaxPages);
    }

    private static ulong DetectDefaultMaxPages(PageCache cache, FormatDescriptor d) =>
        s_blockHints.GetOrCreateValue(cache).ResolveDefaultMaxPages(cache, d);

    private bool FailSizeLimit(ulong requestedPage, out string failure)
    {
        HitDatabaseSizeLimit = true;
        failure = MaxPages <= LargeFileMode.StandardMaxPages
            ? $"page {requestedPage} exceeds ACE's {MaxPages}-page (2 GiB - 4 KiB) database size limit (DAO 3049; evidence/r-large-1/lfm-limit-exact-wall-accdb 700870f244.a1)"
            : $"page {requestedPage} exceeds the {MaxPages}-page (64 GiB) Large-File Mode RowLocator ceiling (DAO 3049; A-04 §1.2)";
        return false;
    }

    /// <summary>The file's extent in pages after the allocations so far.</summary>
    public ulong ExtentPages { get; private set; }

    /// <summary>Whether this allocator holds unused pages from an earlier 32-page page-1 reservation in this session.</summary>
    public bool HasSessionReservedPages => _sessionReservedPages.Count > 0;

    /// <summary>Whether this allocator started with (or took) a reusable 32-page session page-1 reservation.</summary>
    public bool HadSessionReservedPages => _hadSessionReservedPages || _newlyReservedExtentPages.Count > 0;

    /// <summary>Pages consumed from the session's reserved page-1 extent by <see cref="TryAllocateFromReserved"/>.</summary>
    public IReadOnlyList<uint> ConsumedReservedPages => _consumedReservedPages;

    /// <summary>Unused pages remaining in a newly reserved 32-page page-1 extent taken by <see cref="TryAllocateNextExtent"/>.</summary>
    public IReadOnlyList<uint> NewlyReservedExtentPages => _newlyReservedExtentPages;

    /// <summary>Zero-filled gap pages skipped when a non-contiguous reserved allocation jumped past earlier rolled-back pages (evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-*).</summary>
    public IReadOnlyList<uint> ZeroGapPages => _zeroGapPages;

    /// <summary>
    /// Consume the next contiguous page from the session's previously reserved 32-page page-1 extent without editing
    /// page 1 (evidence/r-q37-valrule-put/long-rule-spill-lval-accdb, long-rule-spill-lval-mdb). When
    /// <c>allowNonContiguousReserved</c> is enabled (after earlier failed <c>Relations.Append</c> 3368 rollbacks:
    /// evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-*), permits jumping past freed rolled-back pages and records
    /// the intervening zero-filled pages in <see cref="ZeroGapPages"/>.
    /// </summary>
    public bool TryAllocateFromReserved(PrivateOverlay? seen, out uint page, out string? failure, bool allowInteriorReserved = false)
    {
        page = 0;
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent && !SharedRollbackExtent.IsActiveShared(_cache))
        {
            failure = PendingRollbackExtentFailure;
            return false;
        }
        ExtentPages = Math.Max(ExtentPages, ExtentOf(_cache, ExtentPages, seen));
        if (_sessionReservedPages.Count == 0)
        {
            failure = "the session's reserved page-1 extent has no pages left (allocating a second 32-page extent in one session is not recorded: r-q37-valrule-put)";
            return false;
        }
        uint candidate = _sessionReservedPages[0];
        if (candidate >= MaxPages)
        {
            return FailSizeLimit(candidate, out failure);
        }
        if (candidate != ExtentPages)
        {
            if ((_allowInteriorReserved || allowInteriorReserved) && candidate < ExtentPages)
            {
                if (_allowedInteriorFreePages is not null && !_allowedInteriorFreePages.Contains(candidate))
                {
                    failure = $"interior reserved page {candidate} outside recorded 3022 split-rollback holes is not recorded (evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb)";
                    return false;
                }
            }
            else if (_allowNonContiguousReserved && candidate > ExtentPages)
            {
                for (ulong gap = ExtentPages; gap < candidate; gap++)
                {
                    uint gapPage = (uint)gap;
                    if (_allowedInteriorFreePages is not null && !_allowedInteriorFreePages.Contains(gapPage))
                    {
                        failure = $"skipped gap page {gapPage} outside recorded 3022 split-rollback holes is not recorded (evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb)";
                        return false;
                    }
                    if (!_handedOut.Contains(gapPage) && !_zeroGapPages.Contains(gapPage))
                    {
                        _zeroGapPages.Add(gapPage);
                    }
                }
            }
            else
            {
                failure = $"the next reserved page {candidate} is not contiguous with file extent {ExtentPages}: non-contiguous reuse of a session's reserved page-1 extent is not recorded (r-q37-valrule-put)";
                return false;
            }
        }
        _sessionReservedPages.RemoveAt(0);
        if (!_newlyReservedExtentPages.Remove(candidate))
        {
            _consumedReservedPages.Add(candidate);
        }
        MarkHandedOut(candidate);
        ExtentPages = Math.Max(ExtentPages, candidate + 1UL);
        page = candidate;
        failure = null;
        return true;
    }

    /// <summary>
    /// Releases and consumes the lowest page in the session's reserved page-1 extent pool without allocating it
    /// (<c>evidence/r-q59-ready-gate/create-accdb-properties-lvprop</c>: shared <c>Chain -> SingleRow</c> that reuses
    /// a free-map LVAL page frees the leading reserved page bit in page 1).
    /// </summary>
    public uint? ReleaseFirstReservedPage()
    {
        if (_sessionReservedPages.Count == 0)
        {
            return null;
        }
        uint page = _sessionReservedPages[0];
        _sessionReservedPages.RemoveAt(0);
        _reservedBlockPages.Remove(page);
        if (!_newlyReservedExtentPages.Remove(page))
        {
            _consumedReservedPages.Add(page);
        }
        return page;
    }

    /// <summary>
    /// Allocate the next contiguous page on page 1 and clear the remaining pages of its 4-byte (32-page) global-map
    /// extent block when a session's prior 32-page extent has been exhausted
    /// (<c>evidence/r-q54-excl-ddl-ix-cmd/second-32page-extent-accdb</c>,
    /// <c>evidence/r-q54-excl-ddl-ix-cmd/second-32page-extent-mdb</c>: crossing page 32 clears a 2nd 32-page
    /// block on page 1 and queues its unused tail for reuse in the session and release at Close).
    /// </summary>
    public bool TryAllocateNextExtent(PrivateOverlay? seen, List<PageEdit> edits, out uint page, out string? failure, bool allowFreeInsideExtent = false)
    {
        page = 0;
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent)
        {
            failure = PendingRollbackExtentFailure;
            return false;
        }
        if (_sessionReservedPages.Count > 0)
        {
            failure = "direct page-1 extent allocation while unused session reserved pages remain is not recorded (r-q54-excl-ddl-ix-cmd/second-32page-extent-*)";
            return false;
        }
        if (!TryCaptureGlobalFreeMap(seen, out uint firstFree, out byte[] globalMapBefore, out failure, allowFreeInsideExtent: allowFreeInsideExtent))
        {
            return false;
        }
        if (firstFree >= MaxPages)
        {
            return FailSizeLimit(firstFree, out failure);
        }
        MapRules m = _d.Map;
        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        int firstFreeBlock = (int)(firstFree / perBitmap);
        uint blockEnd = (uint)Math.Min(((ulong)(firstFree / 8) * 8UL) + 32UL, MaxPages);
        if (globalMapBefore.Length == 0 || !TryCapturedGlobalBit(globalMapBefore, firstFreeBlock, firstFree, out _, out _, out _))
        {
            int editCountBefore = edits.Count;
            ulong extentBefore = ExtentPages;
            bool promotedBefore = PromotedOrExtendedGlobalMap;
            bool allocNextBefore = AllocatedNextExtent;
            byte[]? pendingPage1Before = _pendingPage1?.ToArray();
            Dictionary<uint, byte[]> pendingBitmapsBefore = new(_pendingBitmaps.Count);
            foreach ((uint k, byte[] v) in _pendingBitmaps)
            {
                pendingBitmapsBefore[k] = v.ToArray();
            }
            HashSet<uint> handedOutBefore = [.. _handedOut];
            HashSet<uint> reservedBlockBefore = [.. _reservedBlockPages];
            List<uint> sessionReservedBefore = [.. _sessionReservedPages];
            List<uint> consumedReservedBefore = [.. _consumedReservedPages];
            List<uint> newlyReservedBefore = [.. _newlyReservedExtentPages];
            List<uint> zeroGapBefore = [.. _zeroGapPages];
            void RollbackPromotion()
            {
                edits.RemoveRange(editCountBefore, edits.Count - editCountBefore);
                ExtentPages = extentBefore;
                PromotedOrExtendedGlobalMap = promotedBefore;
                AllocatedNextExtent = allocNextBefore;
                _pendingPage1 = pendingPage1Before;
                _pendingBitmaps.Clear();
                foreach ((uint k, byte[] v) in pendingBitmapsBefore)
                {
                    _pendingBitmaps[k] = v;
                }
                _handedOut.Clear();
                _handedOut.UnionWith(handedOutBefore);
                _reservedBlockPages.Clear();
                _reservedBlockPages.UnionWith(reservedBlockBefore);
                _sessionReservedPages.Clear();
                _sessionReservedPages.AddRange(sessionReservedBefore);
                _consumedReservedPages.Clear();
                _consumedReservedPages.AddRange(consumedReservedBefore);
                _newlyReservedExtentPages.Clear();
                _newlyReservedExtentPages.AddRange(newlyReservedBefore);
                _zeroGapPages.Clear();
                _zeroGapPages.AddRange(zeroGapBefore);
                InvalidateScanCursors();
            }

            if (!TryAllocateCore(seen, allowMultiEdit: true, out _, edits, out page, out failure, ignoreSessionReservedGuard: true))
            {
                RollbackPromotion();
                page = 0;
                return false;
            }
            if (!TryCaptureGlobalFreeMap(seen, out uint nextFree, out byte[] promotedMap, out failure, allowFreeInsideExtent: allowFreeInsideExtent))
            {
                RollbackPromotion();
                page = 0;
                return false;
            }
            if (!TryResolveGlobalMapTarget(seen, nextFree, out uint promotedTarget, out int promotedBlock, out failure))
            {
                RollbackPromotion();
                page = 0;
                return false;
            }
            uint promotedBlockEnd = (uint)Math.Min(((ulong)(Math.Max(page, nextFree) / 8) * 8UL) + 32UL, MaxPages);
            SortedDictionary<int, byte> promoClear = [];
            List<uint> promoReserved = [];
            for (uint p = nextFree; p < promotedBlockEnd; p++)
            {
                if (promotedMap.Length == _d.PageSize
                    && promotedMap[_d.DataPage.Kind.Offset] == 0x05
                    && (int)(p / perBitmap) != promotedBlock)
                {
                    break;
                }
                if (p <= page || !TryCapturedGlobalBit(promotedMap, promotedBlock, p, out int off, out byte mask, out _))
                {
                    continue;
                }
                if ((promotedMap[off] & mask) != 0 && !_handedOut.Contains(p))
                {
                    promoClear[off] = (byte)(promoClear.GetValueOrDefault(off) | mask);
                    promoReserved.Add(p);
                    if (_pendingBitmaps.TryGetValue(promotedTarget, out byte[]? pendingBmp))
                    {
                        pendingBmp[off] &= (byte)~mask;
                    }
                }
            }
            foreach ((int off, byte clearMask) in promoClear)
            {
                edits.Add(new PageEdit(promotedTarget, new BitDelta(off, 0, clearMask), PageRole.Map));
            }
            _sessionReservedPages.AddRange(promoReserved);
            _newlyReservedExtentPages.AddRange(promoReserved);
            foreach (uint pr in promoReserved)
            {
                _reservedBlockPages.Add(pr);
            }
            AllocatedNextExtent = true;
            failure = null;
            return true;
        }
        if (!TryResolveGlobalMapTarget(seen, firstFree, out uint targetPage, out int targetBlock, out failure))
        {
            return false;
        }
        SortedDictionary<int, byte> clearByOffset = [];
        List<uint> newlyReserved = [];
        for (uint p = firstFree; p < blockEnd; p++)
        {
            if (!TryCapturedGlobalBit(globalMapBefore, targetBlock, p, out int offset, out byte mask, out failure))
            {
                if (p > firstFree)
                {
                    break;
                }
                failure = "the global map 2nd extent reservation: " + failure;
                return false;
            }
            if ((globalMapBefore[offset] & mask) == 0)
            {
                if (p >= ExtentPages)
                {
                    failure = $"page {p} past file extent {ExtentPages} is already cleared in page {targetPage}";
                    return false;
                }
                continue;
            }
            if (_handedOut.Contains(p) || _reservedBlockPages.Contains(p))
            {
                continue;
            }
            if (p < ExtentPages && _allowedInteriorFreePages is not null && !_allowedInteriorFreePages.Contains(p))
            {
                failure = $"interior free page {p} outside recorded 3022 split-rollback holes is not recorded (evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb)";
                return false;
            }
            clearByOffset[offset] = (byte)(clearByOffset.GetValueOrDefault(offset) | mask);
            if (p != firstFree)
            {
                newlyReserved.Add(p);
            }
        }
        foreach ((int offset, byte clearMask) in clearByOffset)
        {
            edits.Add(new PageEdit(targetPage, new BitDelta(offset, 0, clearMask), PageRole.Map));
            if (targetPage == m.GlobalMapPage)
            {
                _pendingPage1 ??= globalMapBefore.ToArray();
                _pendingPage1[offset] &= (byte)~clearMask;
                InvalidateScanCursors();
            }
            else
            {
                if (!_pendingBitmaps.TryGetValue(targetPage, out byte[]? pendingBmp))
                {
                    pendingBmp = globalMapBefore.ToArray();
                    _pendingBitmaps[targetPage] = pendingBmp;
                    InvalidateScanCursors();
                }
                pendingBmp[offset] &= (byte)~clearMask;
            }
        }
        MarkHandedOut(firstFree);
        _reservedBlockPages.Add(firstFree);
        foreach (uint r in newlyReserved)
        {
            _reservedBlockPages.Add(r);
        }
        ExtentPages = Math.Max(ExtentPages, firstFree + 1UL);
        _sessionReservedPages.AddRange(newlyReserved);
        _newlyReservedExtentPages.AddRange(newlyReserved);
        AllocatedNextExtent = true;
        page = firstFree;
        failure = null;
        return true;
    }

    /// <summary>
    /// The file's extent in pages as seen through <paramref name="seen"/>: the maximum of <paramref name="baseExtent"/>,
    /// <paramref name="cache"/>'s published <see cref="PageCache.KnownExtentPages"/>, and one past any page already
    /// written into <paramref name="seen"/>'s unpublished overlay (e.g. an earlier row of the same statement or
    /// explicit transaction). Reserved pages only edit page 1 and never appear in <see cref="PrivateOverlay.ChangedPages"/>.
    /// </summary>
    public static ulong ExtentOf(PageCache cache, ulong baseExtent, PrivateOverlay? seen)
    {
        ulong extent = Math.Max(baseExtent, cache.KnownExtentPages);
        if (seen is not null)
        {
            ulong overlayExtent = seen.MaxChangedPagePlusOne;
            if (overlayExtent > extent)
            {
                extent = overlayExtent;
            }
        }
        return extent;
    }

    /// <summary>
    /// Allocate the next page, through <paramref name="seen"/> (the writer's overlay); its global-map edit is returned for
    /// the caller to apply before the next allocation. Null with the reason when multi-page promotion/extension is needed
    /// (use <see cref="TryAllocate"/>) or when no record decides the page.
    /// </summary>
    public uint? Allocate(PrivateOverlay? seen, out PageEdit mapEdit, out string? failure)
    {
        if (!TryAllocateCore(seen, allowMultiEdit: false, out mapEdit, multiEdits: null, out uint page, out failure))
        {
            return null;
        }
        return page;
    }

    /// <summary>
    /// Allocate the next page, through <paramref name="seen"/> (the writer's overlay), appending the global-map edit(s) to
    /// <paramref name="edits"/> (II-04 "Global-map growth and its own allocation"): emits one <see cref="BitDelta"/> on
    /// page 1 or an existing <c>0x05</c> bitmap page, or promotes page 1 to a <c>0x01</c> reference declaration and
    /// initializes a new <c>0x05</c> bitmap page when the inline window or current bitmap blocks are exhausted.
    /// </summary>
    public bool TryAllocate(PrivateOverlay? seen, List<PageEdit> edits, out uint page, out string? failure, bool skipFirstFree = false) =>
        TryAllocateCore(seen, allowMultiEdit: true, out _, edits, out page, out failure, skipFirstFree: skipFirstFree);

    private bool TryAllocateCore(
        PrivateOverlay? seen,
        bool allowMultiEdit,
        out PageEdit singleEdit,
        List<PageEdit>? multiEdits,
        out uint page,
        out string? failure,
        bool ignoreSessionReservedGuard = false,
        bool skipFirstFree = false)
    {
        singleEdit = default;
        page = 0;
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent)
        {
            failure = PendingRollbackExtentFailure;
            return false;
        }
        if (!ignoreSessionReservedGuard && _hadSessionReservedPages)
        {
            failure = _sessionReservedPages.Count == 0
                ? "the session's reserved page-1 extent has no pages left (use TryAllocateNextExtent to reserve a second 32-page extent: r-q37-valrule-put)"
                : "direct page-1 allocation while a session page-1 extent reservation is active is not recorded (r-q42-field-rule-and)";
            return false;
        }
        ExtentPages = Math.Max(ExtentPages, ExtentOf(_cache, ExtentPages, seen));
        MapRules m = _d.Map;
        // Wave 21B: read Page 1 zero-copy via PinLease (or directly from _pendingPage1) without allocating a
        // 4 KiB page copy or decoding/copying the inline bitmap array on every allocation. For reference maps,
        // release page1Lease immediately after decoding the declaration so 1-frame caches stay valid (Astra M3).
        ulong page1SerialBefore = _pendingPage1 is null ? _cache.StructuralCommitSerial(m.GlobalMapPage) : 0;
        PinLeaseResult page1Lease = _pendingPage1 is null
            ? (seen is null ? _cache.PinLease(m.GlobalMapPage) : seen.PinLease(m.GlobalMapPage))
            : default;
        MapDeclaration? refDecl = null;
        ImageId page1LeaseImage = default;
        ulong page1Serial = 0;
        ulong overlayGen = seen?.MutationGeneration ?? 0;
        bool skippedFirst = false;
        try
        {
            if (_pendingPage1 is null && !page1Lease.Succeeded)
            {
                failure = $"the global map page {m.GlobalMapPage} could not be pinned";
                return false;
            }
            ReadOnlySpan<byte> page1Span = _pendingPage1 is not null ? _pendingPage1 : page1Lease.Bytes;
            page1LeaseImage = _pendingPage1 is null ? page1Lease.Image : default;
            page1Serial = _pendingPage1 is null ? _cache.StructuralCommitSerial(m.GlobalMapPage) : 0;
            if (DataPages.CheckedSlot(page1Span, m.GlobalFreeSlot, _d, out failure) is not { } globalSlot)
            {
                failure = "the global map: " + failure;
                return false;
            }
            ReadOnlySpan<byte> declSpan = page1Span.Slice(globalSlot.Start, globalSlot.Length);
            if (declSpan.Length < 1)
            {
                failure = "the global map: empty declaration";
                return false;
            }
            byte mapType = (byte)m.Type.Read(declSpan);
            if (mapType == 0)
            {
                if (declSpan.Length < m.InlineBitmapOffset)
                {
                    failure = "the global map: inline declaration shorter than its base";
                    return false;
                }
                uint inlineBase = (uint)m.InlineBase.Read(declSpan);
                ReadOnlySpan<byte> inlineBitmap = declSpan[m.InlineBitmapOffset..];
                int startByte = !skipFirstFree
                    && _inlineCursorValid
                    && ReferenceEquals(_inlineCursorOverlay, seen)
                    && _inlineCursorOverlayGen == overlayGen
                    && _inlineCursorPage1Image == page1LeaseImage
                    && _inlineCursorPage1Serial == page1Serial
                    && page1Serial == page1SerialBefore
                        ? Math.Clamp(_inlineCursorByte, 0, inlineBitmap.Length)
                        : 0;
                for (int byteIdx = startByte; byteIdx < inlineBitmap.Length; byteIdx++)
                {
                    byte b = inlineBitmap[byteIdx];
                    if (b == 0)
                    {
                        continue;
                    }
                    for (int bitInByte = 0; bitInByte < 8; bitInByte++)
                    {
                        byte mask = (byte)(1 << bitInByte);
                        if ((b & mask) == 0)
                        {
                            continue;
                        }
                        // Compute in ulong before checking MaxPages so malformed inlineBase near uint.MaxValue
                        // cannot wrap around onto page 0/1 (Astra Wave 21 B1).
                        ulong candidate64 = (ulong)inlineBase + (ulong)((byteIdx * 8) + bitInByte);
                        if (candidate64 >= MaxPages)
                        {
                            return FailSizeLimit(candidate64, out failure);
                        }
                        uint candidate = (uint)candidate64;
                        if (_handedOut.Contains(candidate) || _reservedBlockPages.Contains(candidate))
                        {
                            continue;
                        }
                        if (skipFirstFree && !skippedFirst)
                        {
                            skippedFirst = true;
                            continue;
                        }
                        // r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb (dcc762e017.a1): a prior shared session's
                        // unclosed page-1 extent reservation can leave candidate > ExtentPages; Extend file (gap zero-filled)
                        // and allocate starting at candidate when _allowPastExtentGap is enabled.
                        if (!_allowPastExtentGap && candidate > ExtentPages)
                        {
                            failure = $"the lowest free page {candidate} is past the extent {ExtentPages}: pages in between would be neither free nor written";
                            return false;
                        }
                        int offset = globalSlot.Start + m.InlineBitmapOffset + byteIdx;
                        if (_pendingPage1 is not null)
                        {
                            _pendingPage1[offset] &= (byte)~mask;
                        }
                        singleEdit = new PageEdit(m.GlobalMapPage, new BitDelta(offset, 0, mask), PageRole.Map);
                        multiEdits?.Add(singleEdit);
                        MarkHandedOut(candidate);
                        ExtentPages = Math.Max(ExtentPages, candidate + 1UL);
                        if (!skipFirstFree && page1Serial == page1SerialBefore)
                        {
                            _inlineCursorValid = true;
                            _inlineCursorOverlay = seen;
                            _inlineCursorOverlayGen = overlayGen;
                            _inlineCursorPage1Image = page1LeaseImage;
                            _inlineCursorPage1Serial = page1Serial;
                            _inlineCursorByte = byteIdx;
                        }
                        page = candidate;
                        failure = null;
                        return true;
                    }
                }
                if (!allowMultiEdit)
                {
                    failure = "the global map's inline window requires promotion to reference form (use TryAllocate)";
                    return false;
                }
                MapDeclaration? inlineDecl = MapDeclaration.Decode(declSpan, _d, out failure);
                if (inlineDecl is null)
                {
                    failure = "the global map: " + failure;
                    return false;
                }
                byte[] page1Copy = _pendingPage1 ?? page1Span.ToArray();
                page1Lease.Dispose();
                return TryPromoteInlineToReference(page1Copy, inlineDecl, multiEdits!, out page, out failure);
            }

            refDecl = MapDeclaration.Decode(declSpan, _d, out failure);
            if (refDecl is null)
            {
                failure = "the global map: " + failure;
                return false;
            }
        }
        finally
        {
            page1Lease.Dispose();
        }

        MapDeclaration decl = refDecl;
        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        GlobalAllocatorBlockHint? blockHint = !skipFirstFree && _handedOut.Count == 0 && _reservedBlockPages.Count == 0
            ? s_blockHints.GetOrCreateValue(_cache)
            : null;
        ImageId page1Image = _pendingPage1 is null && (seen is null || !seen.ContainsChangedPage(m.GlobalMapPage))
            ? _cache.CurrentImage(m.GlobalMapPage)
            : default;

        // Validate every earlier skipped block's bitmap image and structural serial before allowing the reference
        // scan cursor to skip ahead, so bitmap-only publications/refreshes cannot hide newly freed lower pages (Astra M1).
        bool useRefCursor = !skipFirstFree
            && _refCursorValid
            && page1Serial == page1SerialBefore
            && ReferenceEquals(_refCursorOverlay, seen)
            && _refCursorOverlayGen == overlayGen
            && _refCursorPage1Image == page1LeaseImage
            && _refCursorPage1Serial == page1Serial
            && _refCursorBlock >= 0
            && _refCursorBlock < decl.BitmapPages.Count;
        if (useRefCursor && _refCursorBlock > 0)
        {
            if (_refCursorSkippedBlocks is null || _refCursorSkippedBlocks.Count != _refCursorBlock)
            {
                useRefCursor = false;
            }
            else
            {
                for (int sb = 0; sb < _refCursorBlock; sb++)
                {
                    (uint skippedPage, ImageId skippedImg, ulong skippedSerial) = _refCursorSkippedBlocks[sb];
                    if (skippedPage == 0
                        || decl.BitmapPages[sb] != skippedPage
                        || _pendingBitmaps.ContainsKey(skippedPage)
                        || (seen is not null && seen.ContainsChangedPage(skippedPage))
                        || _cache.CurrentImage(skippedPage) != skippedImg
                        || _cache.StructuralCommitSerial(skippedPage) != skippedSerial)
                    {
                        useRefCursor = false;
                        break;
                    }
                }
            }
        }

        int startBlock = useRefCursor
            ? _refCursorBlock
            : blockHint is not null && page1Image != default
                ? blockHint.ResolveStartBlock(_cache, decl, page1Image, seen, _pendingBitmaps)
                : 0;
        List<(uint Page, ImageId Image, ulong Serial)>? newlySkippedBlocks = null;
        for (int block = startBlock; block < decl.BitmapPages.Count; block++)
        {
            uint bmpPage = decl.BitmapPages[block];
            if (bmpPage == 0)
            {
                if (!allowMultiEdit)
                {
                    failure = "the global map requires a new bitmap page (use TryAllocate)";
                    return false;
                }
                if (!TryReadGlobalPage1(seen, out byte[] page1Copy, out failure))
                {
                    return false;
                }
                return TryAllocateNewBitmapBlock(page1Copy, decl, block, multiEdits!, out page, out failure);
            }
            bool hasPendingBmp = _pendingBitmaps.TryGetValue(bmpPage, out byte[]? pendingBmpRead);
            ulong bmpSerialBefore = !hasPendingBmp ? _cache.StructuralCommitSerial(bmpPage) : 0;
            using PinLeaseResult bmpLease = !hasPendingBmp
                ? (seen is null ? _cache.PinLease(bmpPage) : seen.PinLease(bmpPage))
                : default;
            if (!hasPendingBmp)
            {
                if (!bmpLease.Succeeded)
                {
                    failure = $"global bitmap page {bmpPage} could not be pinned";
                    return false;
                }
                if (bmpLease.Bytes.Length != _d.PageSize || bmpLease.Bytes[_d.DataPage.Kind.Offset] != 0x05)
                {
                    failure = $"page {bmpPage} is not a valid 0x05 global bitmap page";
                    return false;
                }
            }
            ReadOnlySpan<byte> bmpBytes = hasPendingBmp ? pendingBmpRead! : bmpLease.Bytes;
            ImageId bmpImage = hasPendingBmp ? default : bmpLease.Image;
            ulong bmpSerial = !hasPendingBmp ? _cache.StructuralCommitSerial(bmpPage) : 0;

            // W-13 A-04 §6.3 N9: disable cursor shortcut on block 16 whenever tail restoration is eligible so a
            // partial scan never suppresses restoring pages 524,287..556,511 (Astra Wave 21 M2).
            bool block16N9Eligible = block == 16
                && allowMultiEdit
                && MaxPages > LargeFileMode.StandardMaxPages
                && decl.BitmapPages.Count == LargeFileMode.StandardMaxReferenceMapPointers
                && ExtentPages <= LargeFileMode.StandardMaxPages;
            bool blockCursorValid = useRefCursor
                && block == startBlock
                && !block16N9Eligible
                && _refCursorBmpPage == bmpPage
                && _refCursorWasPendingBmp == hasPendingBmp
                && (hasPendingBmp || (bmpImage == _refCursorBmpImage && bmpSerial == _refCursorBmpSerial && bmpSerial == bmpSerialBefore));
            int blockStartByte = blockCursorValid
                ? Math.Clamp(_refCursorByte, m.BitmapPageBodyOffset, _d.PageSize)
                : m.BitmapPageBodyOffset;
            bool startedAtBlockStart = blockStartByte == m.BitmapPageBodyOffset;
            bool skippedAnyInBlock = false;
            for (int off = blockStartByte; off < _d.PageSize; off++)
            {
                byte b = bmpBytes[off];
                if (b == 0)
                {
                    continue;
                }
                for (int bit = 0; bit < 8; bit++)
                {
                    byte mask = (byte)(1 << bit);
                    if ((b & mask) == 0)
                    {
                        continue;
                    }
                    long pageInBlock = ((long)(off - m.BitmapPageBodyOffset) * 8) + bit;
                    if (pageInBlock >= perBitmap)
                    {
                        break;
                    }
                    uint candidate = (uint)((block * perBitmap) + pageInBlock);
                    if (candidate >= MaxPages)
                    {
                        return FailSizeLimit(candidate, out failure);
                    }
                    if (_handedOut.Contains(candidate) || _reservedBlockPages.Contains(candidate))
                    {
                        skippedAnyInBlock = true;
                        continue;
                    }
                    if (skipFirstFree && !skippedFirst)
                    {
                        skippedFirst = true;
                        skippedAnyInBlock = true;
                        continue;
                    }
                    // r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb (dcc762e017.a1): permit candidate > ExtentPages when a prior shared session left a page-1 extent gap.
                    if (!_allowPastExtentGap && candidate > ExtentPages)
                    {
                        failure = $"the lowest free page {candidate} is past the extent {ExtentPages}: pages in between would be neither free nor written";
                        return false;
                    }
                    if (hasPendingBmp)
                    {
                        pendingBmpRead![off] &= (byte)~mask;
                    }
                    singleEdit = new PageEdit(bmpPage, new BitDelta(off, 0, mask), PageRole.Map);
                    multiEdits?.Add(singleEdit);
                    MarkHandedOut(candidate);
                    ExtentPages = Math.Max(ExtentPages, candidate + 1UL);
                    if (!skipFirstFree && page1Serial == page1SerialBefore && (hasPendingBmp || bmpSerial == bmpSerialBefore))
                    {
                        bool canRecordCursor = block == 0
                            || (useRefCursor && block == startBlock)
                            || (startBlock == 0 && newlySkippedBlocks is not null && newlySkippedBlocks.Count == block);
                        if (canRecordCursor)
                        {
                            if (block == 0)
                            {
                                _refCursorSkippedBlocks?.Clear();
                            }
                            else if (!(useRefCursor && block == startBlock))
                            {
                                _refCursorSkippedBlocks ??= new List<(uint, ImageId, ulong)>(block);
                                _refCursorSkippedBlocks.Clear();
                                _refCursorSkippedBlocks.AddRange(newlySkippedBlocks!);
                            }
                            _refCursorValid = true;
                            _refCursorOverlay = seen;
                            _refCursorOverlayGen = overlayGen;
                            _refCursorPage1Image = page1LeaseImage;
                            _refCursorPage1Serial = page1Serial;
                            _refCursorBlock = block;
                            _refCursorByte = off;
                            _refCursorBmpPage = bmpPage;
                            _refCursorWasPendingBmp = hasPendingBmp;
                            _refCursorBmpImage = bmpImage;
                            _refCursorBmpSerial = bmpSerial;
                        }
                        else if (useRefCursor && block > startBlock && newlySkippedBlocks is not null && _refCursorSkippedBlocks is not null && _refCursorSkippedBlocks.Count + newlySkippedBlocks.Count == block)
                        {
                            _refCursorSkippedBlocks.AddRange(newlySkippedBlocks);
                            _refCursorValid = true;
                            _refCursorOverlay = seen;
                            _refCursorOverlayGen = overlayGen;
                            _refCursorPage1Image = page1LeaseImage;
                            _refCursorPage1Serial = page1Serial;
                            _refCursorBlock = block;
                            _refCursorByte = off;
                            _refCursorBmpPage = bmpPage;
                            _refCursorWasPendingBmp = hasPendingBmp;
                            _refCursorBmpImage = bmpImage;
                            _refCursorBmpSerial = bmpSerial;
                        }
                        else
                        {
                            _refCursorValid = false;
                        }
                    }
                    page = candidate;
                    failure = null;
                    return true;
                }
            }
            // A-04 §6.3 (N9): if block 16 (523,776..556,511) had its tail bits >= 511 zeroed by an earlier ACE 3049
            // rollback before transitioning to LargeActive, restore bits [startBit..32,735] so pages 524,287..556,511
            // are never stranded when crossing 2 GiB.
            if (block16N9Eligible && startedAtBlockStart && !skippedAnyInBlock)
            {
                long block16Base = 16L * perBitmap;
                int startBit = (int)Math.Max(LargeFileMode.StandardMaxPages - (ulong)block16Base, ExtentPages - (ulong)block16Base);
                if (startBit < perBitmap)
                {
                    uint restoredPage = (uint)(block16Base + startBit);
                    if (restoredPage < MaxPages)
                    {
                        int firstByteOff = m.BitmapPageBodyOffset + (startBit / 8);
                        int tailLen = _d.PageSize - firstByteOff;
                        byte[] setMasks = new byte[tailLen];
                        for (int bitIdx = startBit + 1; bitIdx < perBitmap; bitIdx++)
                        {
                            int relByte = (m.BitmapPageBodyOffset + (bitIdx / 8)) - firstByteOff;
                            setMasks[relByte] |= (byte)(1 << (bitIdx % 8));
                        }
                        byte[] updatedBmp = bmpBytes.ToArray();
                        for (int i = 0; i < tailLen; i++)
                        {
                            updatedBmp[firstByteOff + i] |= setMasks[i];
                        }
                        updatedBmp[m.BitmapPageBodyOffset + (startBit / 8)] &= (byte)~(1 << (startBit % 8));
                        _pendingBitmaps[bmpPage] = updatedBmp;
                        InvalidateScanCursors();
                        byte[] clearMasks = new byte[tailLen];
                        clearMasks[0] = (byte)(1 << (startBit % 8));
                        singleEdit = new PageEdit(bmpPage, new BulkBitDelta(firstByteOff, setMasks, clearMasks), PageRole.Map);
                        multiEdits?.Add(singleEdit);
                        MarkHandedOut(restoredPage);
                        ExtentPages = Math.Max(ExtentPages, restoredPage + 1UL);
                        page = restoredPage;
                        failure = null;
                        return true;
                    }
                }
            }
            if (startedAtBlockStart
                && !skippedAnyInBlock
                && !hasPendingBmp
                && bmpImage != default
                && bmpSerial == bmpSerialBefore
                && (seen is null || !seen.ContainsChangedPage(bmpPage)))
            {
                if (page1Image != default)
                {
                    s_blockHints.GetOrCreateValue(_cache).MarkBlockFull(block, bmpPage, bmpImage, page1Image);
                }
                (newlySkippedBlocks ??= []).Add((bmpPage, bmpImage, bmpSerial));
            }
        }
        if (!allowMultiEdit)
        {
            failure = "the global map requires extending with a new bitmap page (use TryAllocate)";
            return false;
        }
        if (!TryReadGlobalPage1(seen, out byte[] page1ExtendCopy, out failure))
        {
            return false;
        }
        return TryAllocateNewBitmapBlock(page1ExtendCopy, decl, decl.BitmapPages.Count, multiEdits!, out page, out failure);
    }

    private bool TryPromoteInlineToReference(
        byte[] page1,
        MapDeclaration inlineDecl,
        List<PageEdit> edits,
        out uint page,
        out string? failure)
    {
        // evidence/r-q114-engine-edges/global-map-multiblock-promotion-accdb (d1e84b9e43.a1.json):
        // Page 1 promotes from inline Type 0x00 to a 69-byte Type 0x01 reference declaration (17+ uint32 pointers,
        // ptr[0] -> Block 0 0x05 bitmap, ptr[1] -> Block 1 0x05 bitmap, ...) with every allocated page and every
        // bitmap page cleared (0) in its owning block's 0x05 bitmap and unused tail bits set (1).
        page = 0;
        MapRules m = _d.Map;
        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        ulong inlineEnd64 = (ulong)inlineDecl.InlineBase + (ulong)(inlineDecl.InlineBitmap.Length * 8);
        ulong allocPage64 = Math.Max(ExtentPages, inlineEnd64);
        if (allocPage64 >= MaxPages)
        {
            return FailSizeLimit(allocPage64, out failure);
        }
        int finalBlock = (int)(allocPage64 / (ulong)perBitmap);
        ulong highestPage64;
        while (true)
        {
            int neededBitmaps = finalBlock + 1;
            if (neededBitmaps > MaxReferenceMapPointers)
            {
                return FailSizeLimit(allocPage64, out failure);
            }
            highestPage64 = allocPage64 + (ulong)neededBitmaps;
            if (highestPage64 >= MaxPages)
            {
                return FailSizeLimit(highestPage64, out failure);
            }
            int nextFinalBlock = (int)(highestPage64 / (ulong)perBitmap);
            if (nextFinalBlock == finalBlock)
            {
                break;
            }
            finalBlock = nextFinalBlock;
        }

        uint allocPage = (uint)allocPage64;
        int bitmapCount = finalBlock + 1;
        uint[] bitmapPages = new uint[bitmapCount];
        for (int b = 0; b < bitmapCount; b++)
        {
            bitmapPages[b] = allocPage + 1u + (uint)b;
        }

        byte[][] blockBitmaps = new byte[bitmapCount][];
        for (int b = 0; b < bitmapCount; b++)
        {
            blockBitmaps[b] = BuildReferenceBitmapPage(b, perBitmap, allocPage, bitmapPages, inlineDecl, m);
        }

        int pointerCount = Math.Max(LargeFileMode.StandardMaxReferenceMapPointers, bitmapCount);
        if (pointerCount > MaxReferenceMapPointers)
        {
            return FailSizeLimit(allocPage64, out failure);
        }
        if (pointerCount > LargeFileMode.StandardMaxReferenceMapPointers)
        {
            CrossedStandardExtent = true;
        }
        byte[] newDecl = new byte[m.ReferencePointersOffset + (pointerCount * m.ReferencePointerBytes)];
        m.Type.Write(newDecl, 1);
        for (int b = 0; b < bitmapCount; b++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(newDecl.AsSpan(m.ReferencePointersOffset + (b * m.ReferencePointerBytes), 4), bitmapPages[b]);
        }

        byte[] newPage1 = page1.ToArray();
        if (!DataPages.TryReplaceRow(newPage1, m.GlobalFreeSlot, newDecl, _d, out failure))
        {
            failure = $"promoting page 1 global map to reference form: {failure}";
            return false;
        }

        _pendingPage1 = newPage1;
        InvalidateScanCursors();
        for (int b = 0; b < bitmapCount; b++)
        {
            _pendingBitmaps[bitmapPages[b]] = blockBitmaps[b];
            edits.Add(new PageEdit(bitmapPages[b], new WholePage(blockBitmaps[b].ToArray()), PageRole.Map));
        }
        // BUG-CRB-018 (II-03 §3, II-09 §§23-24): emit a rebase-checked delta (ReplacesPage == false, WholePage footprint)
        // on Page 1 so concurrent Page-1 bit commits trigger RebaseConflict instead of being silently overwritten.
        edits.Add(new PageEdit(m.GlobalMapPage, new DataPageReplaceRowDelta(m.GlobalFreeSlot, newDecl, _d), PageRole.Map));
        MarkHandedOut(allocPage);
        for (int b = 0; b < bitmapCount; b++)
        {
            MarkHandedOut(bitmapPages[b]);
        }
        ExtentPages = Math.Max(ExtentPages, highestPage64 + 1UL);
        PromotedOrExtendedGlobalMap = true;
        page = allocPage;
        failure = null;
        return true;
    }

    private bool TryAllocateNewBitmapBlock(
        byte[] page1,
        MapDeclaration refDecl,
        int block,
        List<PageEdit> edits,
        out uint page,
        out string? failure)
    {
        page = 0;
        MapRules m = _d.Map;
        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        ulong blockStart64 = (ulong)block * (ulong)perBitmap;
        ulong allocPage64 = Math.Max(ExtentPages, blockStart64);
        if (block >= MaxReferenceMapPointers || allocPage64 >= MaxPages)
        {
            return FailSizeLimit(allocPage64, out failure);
        }
        int finalBlock = (int)(allocPage64 / (ulong)perBitmap);
        if (finalBlock >= MaxReferenceMapPointers)
        {
            return FailSizeLimit(allocPage64, out failure);
        }
        if (finalBlock < refDecl.BitmapPages.Count && refDecl.BitmapPages[finalBlock] != 0)
        {
            failure = $"target global bitmap block {finalBlock} already has bitmap page {refDecl.BitmapPages[finalBlock]}";
            return false;
        }

        // A-04 §6.3 (T-LARGE-08): deterministic block-boundary fix when allocPage % 32736 == 32735 on a newly
        // initialized actualBlock. Assign bitmapPage = allocPage as actualBlock's own bitmap page (all 32,736 bits
        // cleared to 0 = allocated), write it into Page 1 slot actualBlock, and allocate the caller's page from
        // actualBlock + 1 (allocPage + 1) with actualBlock + 1's bitmap page at allocPage + 2. Zero lost pages,
        // zero cross-block bitmap pointers.
        if (block == finalBlock && (allocPage64 % (ulong)perBitmap) == (ulong)(perBitmap - 1))
        {
            int nextBlock = finalBlock + 1;
            ulong callerPage64 = allocPage64 + 1UL;
            ulong nextBitmapPage64 = allocPage64 + 2UL;
            if (nextBlock >= MaxReferenceMapPointers || nextBitmapPage64 >= MaxPages)
            {
                return FailSizeLimit(nextBitmapPage64, out failure);
            }
            if (nextBlock < refDecl.BitmapPages.Count && refDecl.BitmapPages[nextBlock] != 0)
            {
                failure = $"bitmap block {nextBlock} already has bitmap page {refDecl.BitmapPages[nextBlock]}";
                return false;
            }

            uint actualBmpPage = (uint)allocPage64;
            uint callerPage = (uint)callerPage64;
            uint nextBmpPage = (uint)nextBitmapPage64;
            uint[] boundaryBitmaps = [actualBmpPage, nextBmpPage];
            byte[] actualBmpBytes = BuildReferenceBitmapPage(finalBlock, perBitmap, callerPage, boundaryBitmaps, inlineDecl: null, m);
            byte[] nextBmpBytes = BuildReferenceBitmapPage(nextBlock, perBitmap, callerPage, boundaryBitmaps, inlineDecl: null, m);

            int boundaryPtrCount = Math.Max(Math.Max(LargeFileMode.StandardMaxReferenceMapPointers, refDecl.BitmapPages.Count), nextBlock + 1);
            if (boundaryPtrCount > MaxReferenceMapPointers)
            {
                return FailSizeLimit(nextBitmapPage64, out failure);
            }
            if (boundaryPtrCount > LargeFileMode.StandardMaxReferenceMapPointers)
            {
                CrossedStandardExtent = true;
            }
            byte[] boundaryDecl = new byte[m.ReferencePointersOffset + (boundaryPtrCount * m.ReferencePointerBytes)];
            m.Type.Write(boundaryDecl, 1);
            for (int b = 0; b < refDecl.BitmapPages.Count; b++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(boundaryDecl.AsSpan(m.ReferencePointersOffset + (b * m.ReferencePointerBytes), 4), refDecl.BitmapPages[b]);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(boundaryDecl.AsSpan(m.ReferencePointersOffset + (finalBlock * m.ReferencePointerBytes), 4), actualBmpPage);
            BinaryPrimitives.WriteUInt32LittleEndian(boundaryDecl.AsSpan(m.ReferencePointersOffset + (nextBlock * m.ReferencePointerBytes), 4), nextBmpPage);

            byte[] boundaryPage1 = page1.ToArray();
            if (!DataPages.TryReplaceRow(boundaryPage1, m.GlobalFreeSlot, boundaryDecl, _d, out failure))
            {
                failure = $"extending page 1 global map for block boundary {finalBlock}->{nextBlock}: {failure}";
                return false;
            }

            _pendingPage1 = boundaryPage1;
            InvalidateScanCursors();
            _pendingBitmaps[actualBmpPage] = actualBmpBytes;
            _pendingBitmaps[nextBmpPage] = nextBmpBytes;
            edits.Add(new PageEdit(actualBmpPage, new WholePage(actualBmpBytes.ToArray()), PageRole.Map));
            edits.Add(new PageEdit(nextBmpPage, new WholePage(nextBmpBytes.ToArray()), PageRole.Map));
            edits.Add(new PageEdit(m.GlobalMapPage, new DataPageReplaceRowDelta(m.GlobalFreeSlot, boundaryDecl, _d), PageRole.Map));
            MarkHandedOut(actualBmpPage);
            MarkHandedOut(callerPage);
            MarkHandedOut(nextBmpPage);
            ExtentPages = Math.Max(ExtentPages, nextBitmapPage64 + 1UL);
            PromotedOrExtendedGlobalMap = true;
            page = callerPage;
            failure = null;
            return true;
        }
        List<int> missingBlocks = [];
        ulong highestPage64;
        while (true)
        {
            missingBlocks.Clear();
            for (int b = block; b <= finalBlock; b++)
            {
                if (b >= refDecl.BitmapPages.Count || refDecl.BitmapPages[b] == 0)
                {
                    missingBlocks.Add(b);
                }
            }
            highestPage64 = allocPage64 + (ulong)missingBlocks.Count;
            if (highestPage64 >= MaxPages)
            {
                return FailSizeLimit(highestPage64, out failure);
            }
            int nextFinalBlock = (int)(highestPage64 / (ulong)perBitmap);
            if (nextFinalBlock >= MaxReferenceMapPointers)
            {
                return FailSizeLimit(highestPage64, out failure);
            }
            if (nextFinalBlock == finalBlock)
            {
                break;
            }
            if (nextFinalBlock < refDecl.BitmapPages.Count && refDecl.BitmapPages[nextFinalBlock] != 0)
            {
                failure = $"bitmap block {nextFinalBlock} already has bitmap page {refDecl.BitmapPages[nextFinalBlock]}";
                return false;
            }
            finalBlock = nextFinalBlock;
        }

        uint allocPage = (uint)allocPage64;
        uint[] newBitmapPages = new uint[missingBlocks.Count];
        for (int i = 0; i < missingBlocks.Count; i++)
        {
            newBitmapPages[i] = allocPage + 1u + (uint)i;
        }

        byte[][] blockBitmaps = new byte[missingBlocks.Count][];
        for (int i = 0; i < missingBlocks.Count; i++)
        {
            blockBitmaps[i] = BuildReferenceBitmapPage(missingBlocks[i], perBitmap, allocPage, newBitmapPages, inlineDecl: null, m);
        }

        int pointerCount = Math.Max(Math.Max(LargeFileMode.StandardMaxReferenceMapPointers, refDecl.BitmapPages.Count), finalBlock + 1);
        if (pointerCount > MaxReferenceMapPointers)
        {
            return FailSizeLimit(allocPage64, out failure);
        }
        if (pointerCount > LargeFileMode.StandardMaxReferenceMapPointers)
        {
            CrossedStandardExtent = true;
        }
        byte[] newDecl = new byte[m.ReferencePointersOffset + (pointerCount * m.ReferencePointerBytes)];
        m.Type.Write(newDecl, 1);
        for (int b = 0; b < refDecl.BitmapPages.Count; b++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(newDecl.AsSpan(m.ReferencePointersOffset + (b * m.ReferencePointerBytes), 4), refDecl.BitmapPages[b]);
        }
        for (int i = 0; i < missingBlocks.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(newDecl.AsSpan(m.ReferencePointersOffset + (missingBlocks[i] * m.ReferencePointerBytes), 4), newBitmapPages[i]);
        }

        byte[] newPage1 = page1.ToArray();
        if (!DataPages.TryReplaceRow(newPage1, m.GlobalFreeSlot, newDecl, _d, out failure))
        {
            failure = $"extending page 1 global map for block {finalBlock}: {failure}";
            return false;
        }

        _pendingPage1 = newPage1;
        InvalidateScanCursors();
        for (int i = 0; i < missingBlocks.Count; i++)
        {
            _pendingBitmaps[newBitmapPages[i]] = blockBitmaps[i];
            edits.Add(new PageEdit(newBitmapPages[i], new WholePage(blockBitmaps[i].ToArray()), PageRole.Map));
        }
        // BUG-CRB-018 (II-03 §3, II-09 §§23-24): emit a rebase-checked delta (ReplacesPage == false, WholePage footprint)
        // on Page 1 so concurrent Page-1 bit commits trigger RebaseConflict instead of being silently overwritten.
        edits.Add(new PageEdit(m.GlobalMapPage, new DataPageReplaceRowDelta(m.GlobalFreeSlot, newDecl, _d), PageRole.Map));
        MarkHandedOut(allocPage);
        for (int i = 0; i < missingBlocks.Count; i++)
        {
            MarkHandedOut(newBitmapPages[i]);
        }
        ExtentPages = Math.Max(ExtentPages, highestPage64 + 1UL);
        PromotedOrExtendedGlobalMap = true;
        page = allocPage;
        failure = null;
        return true;
    }

    private static void SetBitmapBit(Span<byte> bmpPage, int bit, MapRules m) =>
        bmpPage[m.BitmapPageBodyOffset + (bit / 8)] |= (byte)(1 << (bit % 8));

    private static void ClearBitmapBit(Span<byte> bmpPage, int bit, MapRules m) =>
        bmpPage[m.BitmapPageBodyOffset + (bit / 8)] &= (byte)~(1 << (bit % 8));

    private bool TryReadGlobalPage1(PrivateOverlay? seen, out byte[] page1, out string? failure)
    {
        if (_pendingPage1 is not null)
        {
            page1 = _pendingPage1;
            failure = null;
            return true;
        }
        MapRules m = _d.Map;
        using PinLeaseResult pin = seen is null ? _cache.PinLease(m.GlobalMapPage) : seen.PinLease(m.GlobalMapPage);
        if (!pin.Succeeded)
        {
            page1 = [];
            failure = $"the global map page {m.GlobalMapPage} could not be pinned";
            return false;
        }
        page1 = pin.Bytes.ToArray();
        failure = null;
        return true;
    }

    private bool TryReadBitmapPage(uint bitmapPage, PrivateOverlay? seen, out byte[] bmpBytes, out string? failure) =>
        TryReadBitmapPage(bitmapPage, seen, out bmpBytes, out _, out failure);

    private bool TryReadBitmapPage(uint bitmapPage, PrivateOverlay? seen, out byte[] bmpBytes, out ImageId bmpImage, out string? failure)
    {
        bmpImage = default;
        if (_pendingBitmaps.TryGetValue(bitmapPage, out byte[]? pending))
        {
            bmpBytes = pending;
            failure = null;
            return true;
        }
        using PinLeaseResult pin = seen is null ? _cache.PinLease(bitmapPage) : seen.PinLease(bitmapPage);
        if (!pin.Succeeded)
        {
            bmpBytes = [];
            failure = $"global bitmap page {bitmapPage} could not be pinned";
            return false;
        }
        if (pin.Bytes.Length != _d.PageSize || pin.Bytes[_d.DataPage.Kind.Offset] != 0x05)
        {
            bmpBytes = [];
            failure = $"page {bitmapPage} is not a valid 0x05 global bitmap page";
            return false;
        }
        bmpImage = pin.Image;
        bmpBytes = pin.Bytes.ToArray();
        failure = null;
        return true;
    }

    private bool DecodeGlobalFreeDeclaration(ReadOnlySpan<byte> page1, out MapDeclaration? decl, out string? failure)
    {
        decl = null;
        if (DataPages.CheckedSlot(page1, _d.Map.GlobalFreeSlot, _d, out failure) is not { } slot)
        {
            failure = "the global map: " + failure;
            return false;
        }
        decl = MapDeclaration.Decode(page1.Slice(slot.Start, slot.Length), _d, out failure);
        if (decl is null)
        {
            failure = "the global map: " + failure;
            return false;
        }
        return true;
    }

    public bool TryCheckGlobalFreeInline(PrivateOverlay? seen, out bool isInline, out string? failure)
    {
        isInline = false;
        if (!TryReadGlobalPage1(seen, out byte[] page1, out failure)
            || !DecodeGlobalFreeDeclaration(page1, out MapDeclaration? decl, out failure))
        {
            return false;
        }
        isInline = decl!.IsInline;
        return true;
    }

    private bool TryResolveGlobalMapTarget(PrivateOverlay? seen, uint page, out uint targetPage, out int block, out string? failure)
    {
        targetPage = _d.Map.GlobalMapPage;
        block = 0;
        if (!TryReadGlobalPage1(seen, out byte[] page1, out failure)
            || !DecodeGlobalFreeDeclaration(page1, out MapDeclaration? decl, out failure))
        {
            return false;
        }
        if (decl!.IsInline)
        {
            return true;
        }
        long perBitmap = (long)(_d.PageSize - _d.Map.BitmapPageBodyOffset) * 8;
        block = (int)(page / perBitmap);
        if (block < 0 || block >= decl.BitmapPages.Count || decl.BitmapPages[block] == 0)
        {
            failure = $"page {page} lies in an unallocated global-map block {block}";
            return false;
        }
        targetPage = decl.BitmapPages[block];
        return true;
    }

    private bool TryCapturedGlobalBit(ReadOnlySpan<byte> capturedMapPage, int expectedBlock, uint page, out int offset, out byte mask, out string? failure)
    {
        MapRules m = _d.Map;
        if (capturedMapPage.Length == _d.PageSize && capturedMapPage[_d.DataPage.Kind.Offset] == 0x05)
        {
            long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
            int pageBlock = (int)(page / perBitmap);
            if (pageBlock != expectedBlock)
            {
                offset = 0;
                mask = 0;
                failure = $"page {page} belongs to bitmap block {pageBlock}, outside captured bitmap block {expectedBlock}";
                return false;
            }
            long within = page % perBitmap;
            offset = m.BitmapPageBodyOffset + (int)(within / 8);
            mask = (byte)(1 << (int)(within % 8));
            failure = null;
            return offset < _d.PageSize;
        }
        return MapPages.TryInlineBit(capturedMapPage, m.GlobalFreeSlot, page, _d, out offset, out mask, out failure);
    }

    /// <summary>
    /// Validate that <paramref name="page"/> can be freed in the global map (its bit is locatable and currently allocated)
    /// without mutating <see cref="_pendingPage1"/> or <see cref="_pendingBitmaps"/> (for <c>ReleasedAtClose</c> callers
    /// that defer the page-1 free edit until Close).
    /// </summary>
    public bool CanFree(PrivateOverlay? seen, uint page, out string? failure) =>
        FreeCore(seen, page, mutatePending: false, out failure) is not null;

    /// <summary>
    /// Free <paramref name="page"/> in the global map (set its bit, evidence/r-q11-ddl-closure/create-then-drop); null with
    /// the reason when the bit cannot be located. The page's bytes and the file's extent are not changed. Without
    /// <paramref name="seen"/> the committed global map is read (a session's closing commit).
    /// </summary>
    public PageEdit? Free(PrivateOverlay? seen, uint page, out string? failure) =>
        FreeCore(seen, page, mutatePending: true, out failure);

    /// <summary>
    /// Bulk block-level free in the global map (A-04 §6.3, O2, N4, P15, T-LARGE-14/17): groups released pages by
    /// <c>block = page / 32736</c> and emits at most one <see cref="PageEdit"/> per touched bitmap block
    /// (<c>&lt;= 513</c> edits total across 64 GiB), deduplicating any repeated page numbers in <paramref name="pages"/>.
    /// </summary>
    public bool TryFreeBulk(PrivateOverlay? seen, IReadOnlyCollection<uint> pages, List<PageEdit> edits, out string? failure)
    {
        failure = null;
        if (pages.Count == 0)
        {
            return true;
        }
        if (pages.Count == 1)
        {
            foreach (uint single in pages)
            {
                if (FreeCore(seen, single, mutatePending: true, out failure) is not { } singleEdit)
                {
                    return false;
                }
                edits.Add(singleEdit);
                return true;
            }
        }
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent)
        {
            failure = PendingRollbackExtentFailure;
            return false;
        }
        MapRules m = _d.Map;
        if (!TryReadGlobalPage1(seen, out byte[] page1, out failure)
            || !DecodeGlobalFreeDeclaration(page1, out MapDeclaration? decl, out failure))
        {
            return false;
        }

        if (decl!.IsInline)
        {
            int minOff = int.MaxValue;
            int maxOff = -1;
            byte[] masks = new byte[_d.PageSize];
            foreach (uint page in pages)
            {
                if (!MapPages.TryInlineBit(page1, m.GlobalFreeSlot, page, _d, out int offset, out byte mask, out failure))
                {
                    failure = "the global map: " + failure;
                    return false;
                }
                if ((masks[offset] & mask) != 0)
                {
                    continue; // duplicate in caller collection
                }
                if ((page1[offset] & mask) != 0)
                {
                    failure = $"page {page} is already free in the global map";
                    return false;
                }
                masks[offset] |= mask;
                if (offset < minOff) minOff = offset;
                if (offset > maxOff) maxOff = offset;
            }
            if (maxOff >= minOff)
            {
                if (minOff == maxOff)
                {
                    edits.Add(new PageEdit(m.GlobalMapPage, new BitDelta(minOff, masks[minOff], 0), PageRole.Map));
                }
                else
                {
                    int len = maxOff - minOff + 1;
                    byte[] slice = new byte[len];
                    masks.AsSpan(minOff, len).CopyTo(slice);
                    edits.Add(new PageEdit(m.GlobalMapPage, new BulkBitDelta(minOff, slice), PageRole.Map));
                }
                if (_pendingPage1 is not null)
                {
                    for (int off = minOff; off <= maxOff; off++)
                    {
                        _pendingPage1[off] |= masks[off];
                    }
                    InvalidateScanCursors();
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
                failure = $"the global map: page {page} lies in an unallocated bitmap block";
                return false;
            }
            int b = (int)block64;
            (byBlock[b] ??= []).Add(page);
        }

        GlobalAllocatorBlockHint? hint = s_blockHints.TryGetValue(_cache, out GlobalAllocatorBlockHint? existingHint)
            ? existingHint
            : null;
        byte[] blockMasks = new byte[_d.PageSize];
        for (int b = 0; b < blockCount; b++)
        {
            List<uint>? bucket = byBlock[b];
            if (bucket is null || bucket.Count == 0)
            {
                continue;
            }
            uint bmpPage = decl.BitmapPages[b];
            if (!TryReadBitmapPage(bmpPage, seen, out byte[] bmpBytes, out failure))
            {
                return false;
            }
            int minOff = int.MaxValue;
            int maxOff = -1;
            long blockBase = b * perBitmap;
            foreach (uint page in bucket)
            {
                long within = page - blockBase;
                int bmpOffset = m.BitmapPageBodyOffset + (int)(within / 8);
                byte bitMask = (byte)(1 << (int)(within % 8));
                if ((blockMasks[bmpOffset] & bitMask) != 0)
                {
                    continue;
                }
                if ((bmpBytes[bmpOffset] & bitMask) != 0)
                {
                    failure = $"page {page} is already free in the global map";
                    return false;
                }
                blockMasks[bmpOffset] |= bitMask;
                if (bmpOffset < minOff) minOff = bmpOffset;
                if (bmpOffset > maxOff) maxOff = bmpOffset;
            }
            if (maxOff >= minOff)
            {
                if (minOff == maxOff)
                {
                    edits.Add(new PageEdit(bmpPage, new BitDelta(minOff, blockMasks[minOff], 0), PageRole.Map));
                }
                else
                {
                    int len = maxOff - minOff + 1;
                    byte[] slice = new byte[len];
                    blockMasks.AsSpan(minOff, len).CopyTo(slice);
                    edits.Add(new PageEdit(bmpPage, new BulkBitDelta(minOff, slice), PageRole.Map));
                }
                if (_pendingBitmaps.TryGetValue(bmpPage, out byte[]? pendingBmp))
                {
                    for (int off = minOff; off <= maxOff; off++)
                    {
                        pendingBmp[off] |= blockMasks[off];
                    }
                    InvalidateScanCursors();
                }
                blockMasks.AsSpan(minOff, maxOff - minOff + 1).Clear();
                hint?.NotifyBlockMayHaveFree(b);
            }
        }
        return true;
    }

    private PageEdit? FreeCore(PrivateOverlay? seen, uint page, bool mutatePending, out string? failure)
    {
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent)
        {
            failure = PendingRollbackExtentFailure;
            return null;
        }
        MapRules m = _d.Map;
        if (!TryReadGlobalPage1(seen, out byte[] page1, out failure)
            || !DecodeGlobalFreeDeclaration(page1, out MapDeclaration? decl, out failure))
        {
            return null;
        }
        if (decl!.IsInline)
        {
            if (!MapPages.TryInlineBit(page1, m.GlobalFreeSlot, page, _d, out int offset, out byte mask, out failure))
            {
                failure = "the global map: " + failure;
                return null;
            }
            if ((page1[offset] & mask) != 0)
            {
                failure = $"page {page} is already free in the global map";
                return null;
            }
            if (mutatePending && _pendingPage1 is not null)
            {
                _pendingPage1[offset] |= mask;
                InvalidateScanCursors();
            }
            return new PageEdit(m.GlobalMapPage, new BitDelta(offset, mask, 0), PageRole.Map);
        }
        if (decl.ReferenceLocation(page, _d) is not { } loc || loc.BitmapPage == 0)
        {
            failure = $"the global map: page {page} lies in an unallocated bitmap block";
            return null;
        }
        if (!TryReadBitmapPage(loc.BitmapPage, seen, out byte[] bmpBytes, out failure))
        {
            return null;
        }
        int bmpOffset = (int)(loc.AbsoluteByte % _d.PageSize);
        if ((bmpBytes[bmpOffset] & loc.Bit) != 0)
        {
            failure = $"page {page} is already free in the global map";
            return null;
        }
        if (mutatePending && _pendingBitmaps.TryGetValue(loc.BitmapPage, out byte[]? pendingBmp))
        {
            pendingBmp[bmpOffset] |= loc.Bit;
            InvalidateScanCursors();
        }
        if (mutatePending && s_blockHints.TryGetValue(_cache, out GlobalAllocatorBlockHint? existingHint))
        {
            long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
            existingHint.NotifyBlockMayHaveFree((int)(page / perBitmap));
        }
        return new PageEdit(loc.BitmapPage, new BitDelta(bmpOffset, loc.Bit, 0), PageRole.Map);
    }

    /// <summary>
    /// Capture the committed/overlay global allocation map (page 1 or the active <c>0x05</c> bitmap page) and its lowest
    /// free page before an operation allocates or frees pages (<see cref="TryReserveExtent"/>;
    /// evidence/r-q22-lv-open/lv-free-timing-update-chain-smaller and lv-free-timing-update-chain-to-single).
    /// </summary>
    public bool TryCaptureGlobalFreeMap(PrivateOverlay? seen, out uint firstFree, out byte[] globalMapImage, out string? failure, bool allowFreeInsideExtent = false)
    {
        firstFree = 0;
        globalMapImage = [];
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent)
        {
            failure = PendingRollbackExtentFailure;
            return false;
        }
        ExtentPages = Math.Max(ExtentPages, ExtentOf(_cache, ExtentPages, seen));
        MapRules m = _d.Map;
        if (!TryReadGlobalPage1(seen, out byte[] page1, out failure)
            || !DecodeGlobalFreeDeclaration(page1, out MapDeclaration? decl, out failure))
        {
            return false;
        }
        if (decl!.IsInline)
        {
            if (MapPages.InlinePages(page1, m.GlobalFreeSlot, _d, out failure) is not { } free)
            {
                failure = "the global map: " + failure;
                return false;
            }
            uint? available = null;
            for (int i = 0; i < free.Count; i++)
            {
                if (!_handedOut.Contains(free[i]) && !_reservedBlockPages.Contains(free[i]))
                {
                    available = free[i];
                    break;
                }
            }
            if (available is null)
            {
                // The inline window is full; the next allocation will promote page 1 to reference form (0x01).
                firstFree = Math.Max((uint)ExtentPages, decl.InlineBase + (uint)(decl.InlineBitmap.Length * 8));
                globalMapImage = page1;
                failure = null;
                return true;
            }
            firstFree = available.Value;
            if (!allowFreeInsideExtent && firstFree < ExtentPages)
            {
                failure = $"the lowest free page {firstFree} lies inside the file extent {ExtentPages}: the page-1 reservation extent when free pages lie inside the file is not recorded (R-CRASH-1 CRASH-ORDER Open)";
                return false;
            }
            // r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb (dcc762e017.a1): firstFree > ExtentPages occurs when another shared session holds reserved pages starting at ExtentPages.
            if (!_allowPastExtentGap && firstFree > ExtentPages)
            {
                failure = $"the lowest free page {firstFree} is past the extent {ExtentPages}: a prior page-1 reservation or gap is not recorded";
                return false;
            }
            globalMapImage = page1;
            failure = null;
            return true;
        }

        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        for (int block = 0; block < decl.BitmapPages.Count; block++)
        {
            uint bmpPage = decl.BitmapPages[block];
            if (bmpPage == 0)
            {
                firstFree = Math.Max((uint)ExtentPages, (uint)(block * perBitmap));
                globalMapImage = [];
                failure = null;
                return true;
            }
            if (!TryReadBitmapPage(bmpPage, seen, out byte[] bmpBytes, out failure))
            {
                return false;
            }
            for (int off = m.BitmapPageBodyOffset; off < _d.PageSize; off++)
            {
                byte b = bmpBytes[off];
                if (b == 0)
                {
                    continue;
                }
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((b & (1 << bit)) == 0)
                    {
                        continue;
                    }
                    long pageInBlock = ((long)(off - m.BitmapPageBodyOffset) * 8) + bit;
                    if (pageInBlock >= perBitmap)
                    {
                        break;
                    }
                    uint cand = (uint)((block * perBitmap) + pageInBlock);
                    if (_handedOut.Contains(cand) || _reservedBlockPages.Contains(cand))
                    {
                        continue;
                    }
                    firstFree = cand;
                    if (!allowFreeInsideExtent && firstFree < ExtentPages)
                    {
                        failure = $"the lowest free page {firstFree} lies inside the file extent {ExtentPages}: the page-1 reservation extent when free pages lie inside the file is not recorded (R-CRASH-1 CRASH-ORDER Open)";
                        return false;
                    }
                    // r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb (dcc762e017.a1): firstFree > ExtentPages occurs when another shared session holds reserved pages starting at ExtentPages.
                    if (!_allowPastExtentGap && firstFree > ExtentPages)
                    {
                        failure = $"the lowest free page {firstFree} is past the extent {ExtentPages}: a prior page-1 reservation or gap is not recorded";
                        return false;
                    }
                    globalMapImage = bmpBytes;
                    failure = null;
                    return true;
                }
            }
        }
        firstFree = Math.Max((uint)ExtentPages, (uint)(decl.BitmapPages.Count * perBitmap));
        globalMapImage = [];
        failure = null;
        return true;
    }

    /// <summary>Number of pages allocated by this allocator so far.</summary>
    public int AllocatedCount => _handedOut.Count;

    /// <summary>Pages allocated by this allocator so far.</summary>
    public IReadOnlyCollection<uint> AllocatedPages => _handedOut;

    /// <summary>
    /// Reserve the unused tail of the session's 4-byte (32-page) global-map extent during an UPDATE that frees a chained
    /// long value, returning those reserved pages in <paramref name="reservedPages"/> so Database.Close restores their free
    /// bits (R-FMT-2 "LV form selection and Overflow / deletion"; R-CRASH-1 extent reservation):
    /// <list type="bullet">
    /// <item>When the UPDATE allocated new pages (<c>lv-free-timing-update-chain-smaller</c>: 49 and 50 allocated, 47 and
    /// 48 freed; <c>lv-op-chain-larger</c>, <c>lv-op-chain-smaller</c>), every remaining free page in the 4-byte block
    /// <c>[firstFreeBefore .. ((firstFreeBefore / 8) * 8) + 32)</c> (pages 51..79; page 1 bytes 4037..4041
    /// <c>80 01 00 00 00</c> open, <c>80 f9 ff ff ff</c> at Close) is cleared during the statement and returned at Close.</item>
    /// <item>When the UPDATE allocated no pages (<c>lv-free-timing-update-chain-to-single</c>: 100B single row on existing
    /// page 45, 47 and 48 freed; <c>lv-op-chain-to-single</c>, <c>lv-op-chain-null</c>),
    /// <paramref name="firstFreeBefore"/> (49) stays free (<c>1</c>) and the remaining free pages of its 4-byte block
    /// (50..79; page 1 bytes 4037..4041 <c>80 03 00 00 00</c> open, <c>80 ff ff ff ff</c> at Close) are cleared during
    /// the statement and returned at Close.</item>
    /// </list>
    /// Refused by name where no record decides the anchor or block boundary:
    /// <list type="bullet">
    /// <item>Allocating branch: when <paramref name="allowCrossByteWithinBlock"/> is <c>false</c>,
    /// <c>maxAllocated / 8 != firstFreeBefore / 8</c>; when <c>true</c> (as recorded for catalog allocations in
    /// <c>SchemaWriter</c> and chain-freeing SQL UPDATE in <c>evidence/r-enc-link/update-pwd-accdb</c>
    /// <c>a5b498d7f4.a1</c> call 48: <c>firstFreeBefore=183</c> byte 22 allocating pages <c>183, 184</c> byte 23),
    /// cross-byte allocations within <c>[firstFreeBefore .. blockEnd)</c> are admitted while <c>maxAllocated &gt;= blockEnd</c>
    /// remains refused by name.</item>
    /// <item>0-allocation branch: <c>firstFreeBefore % 8 == 0</c> (no record observes a 0-allocation reservation at byte
    /// offset 0; all recorded cases start at 49, offset 1) and <c>firstFreeBefore % 8 == 7</c> (<c>(firstFreeBefore + 1) / 8
    /// != firstFreeBefore / 8</c>, where the range leaves its byte and would reserve 3 bytes instead of 4).</item>
    /// </list>
    /// </summary>
    public bool TryReserveExtent(
        uint firstFreeBefore,
        ReadOnlySpan<byte> globalMapBefore,
        List<PageEdit> edits,
        List<uint> reservedPages,
        out string? failure,
        bool allowCrossByteWithinBlock = false,
        uint? maxBlockEnd = null)
    {
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent)
        {
            failure = PendingRollbackExtentFailure;
            return false;
        }
        MapRules m = _d.Map;
        uint rangeStart;
        uint naturalBlockEnd = (uint)Math.Min(((ulong)(firstFreeBefore / 8) * 8UL) + 32UL, MaxPages);
        uint blockEnd = maxBlockEnd is { } cap && cap > firstFreeBefore
            ? Math.Min(naturalBlockEnd, cap)
            : naturalBlockEnd;
        if (_handedOut.Count > 0)
        {
            uint maxAllocated = 0;
            foreach (uint allocated in _handedOut)
            {
                if (allocated > maxAllocated)
                {
                    maxAllocated = allocated;
                }
            }
            if (!allowCrossByteWithinBlock && maxAllocated / 8 != firstFreeBefore / 8)
            {
                failure = $"allocated page {maxAllocated} spills past first free page {firstFreeBefore}'s global-map byte ({firstFreeBefore / 8}): the page-1 reservation when new chain pages cross into the next map byte is not recorded";
                return false;
            }
            if (maxAllocated >= blockEnd)
            {
                failure = $"allocated page {maxAllocated} reaches or exceeds the 32-page reservation block end {blockEnd} anchored at first free page {firstFreeBefore}: spilling past the 4-byte reservation block is not recorded";
                return false;
            }
            rangeStart = firstFreeBefore;
        }
        else
        {
            if (firstFreeBefore % 8 == 0)
            {
                failure = $"first free page {firstFreeBefore} starts a global-map byte ({firstFreeBefore} % 8 == 0): a 0-allocation chain-freeing UPDATE at byte offset 0 is not recorded (all recorded cases start at 49, offset 1)";
                return false;
            }
            rangeStart = firstFreeBefore + 1;
            if (rangeStart / 8 != firstFreeBefore / 8)
            {
                failure = $"first free page {firstFreeBefore} is the last bit of its global-map byte ({firstFreeBefore} % 8 == 7): a 0-allocation reservation crossing into the next map byte is not recorded";
                return false;
            }
        }

        ReadOnlySpan<byte> effectiveMap = globalMapBefore;
        byte[]? refreshedMap = null;
        uint targetPage = m.GlobalMapPage;
        int expectedBlock = 0;
        if (PromotedOrExtendedGlobalMap)
        {
            if (!TryResolveGlobalMapTarget(seen: null, firstFreeBefore, out targetPage, out expectedBlock, out failure))
            {
                return false;
            }
            if (targetPage == m.GlobalMapPage && _pendingPage1 is not null)
            {
                effectiveMap = _pendingPage1;
            }
            else if (_pendingBitmaps.TryGetValue(targetPage, out byte[]? pendingTargetBmp))
            {
                effectiveMap = pendingTargetBmp;
            }
            else if (targetPage != m.GlobalMapPage
                && (effectiveMap.Length != _d.PageSize || effectiveMap[_d.DataPage.Kind.Offset] != 0x05))
            {
                using PinLeaseResult pin = new PageSource(_cache, overlay: null).PinLease(targetPage);
                if (!pin.Succeeded)
                {
                    failure = $"global bitmap page {targetPage} could not be read";
                    return false;
                }
                refreshedMap = pin.Bytes.ToArray();
                effectiveMap = refreshedMap;
            }
        }
        if (effectiveMap.Length != _d.PageSize)
        {
            failure = null;
            return true;
        }
        if (!PromotedOrExtendedGlobalMap && effectiveMap[_d.DataPage.Kind.Offset] == 0x05)
        {
            if (!TryResolveGlobalMapTarget(seen: null, firstFreeBefore, out targetPage, out expectedBlock, out failure))
            {
                return false;
            }
        }
        SortedDictionary<int, byte> clearByOffset = [];
        for (uint page = rangeStart; page < blockEnd; page++)
        {
            if (!TryCapturedGlobalBit(effectiveMap, expectedBlock, page, out int offset, out byte mask, out failure))
            {
                if (page > rangeStart)
                {
                    break;
                }
                failure = "the global map reservation: " + failure;
                return false;
            }
            bool wasFree = (effectiveMap[offset] & mask) != 0;
            if (!wasFree)
            {
                if (page >= ExtentPages)
                {
                    failure = $"page {page} past file extent {ExtentPages} is already cleared in page {targetPage}: a second chain-freeing UPDATE in a session with an active page-1 reservation is not recorded";
                    return false;
                }
                continue;
            }
            if (_handedOut.Contains(page))
            {
                continue;
            }
            reservedPages.Add(page);
            _reservedBlockPages.Add(page);
            clearByOffset[offset] = (byte)(clearByOffset.GetValueOrDefault(offset) | mask);
        }
        foreach ((int offset, byte clearMask) in clearByOffset)
        {
            edits.Add(new PageEdit(targetPage, new BitDelta(offset, 0, clearMask), PageRole.Map));
            if (targetPage == m.GlobalMapPage && _pendingPage1 is not null)
            {
                _pendingPage1[offset] &= (byte)~clearMask;
                InvalidateScanCursors();
            }
            else if (_pendingBitmaps.TryGetValue(targetPage, out byte[]? pendingBmp))
            {
                pendingBmp[offset] &= (byte)~clearMask;
            }
        }
        failure = null;
        return true;
    }

    /// <summary>
    /// The three page-1 steps of a rolled-back ACCDB statement that took one or more new pages
    /// (<c>evidence/r-q29-stmt-rollback-counters/noan-dup-row2-newpage-live</c>, <c>noan-dup-twopages</c>): Group 1
    /// clears the 4-byte (32-page) extent in page 1 (<see cref="ReserveEdits"/>, covering both
    /// <see cref="AllocatedPages"/> and <see cref="UnusedExtentPages"/>), Group 2 frees the rolled-back allocated page
    /// bit(s) (<see cref="FreeAllocatedEdits"/>), and Close returns the remaining unused extent pages
    /// (<see cref="UnusedExtentPages"/>). Note: <c>noan-dup-twopages</c> and
    /// <c>evidence/r-q27-autonumber-txn/ins-dup-fail-two-pages</c> record only the closed file after Close; the live
    /// page-1 state between Group 2 and Close when two or more pages are allocated in one global-map byte is not
    /// recorded and remains Open.
    /// </summary>
    internal sealed record RollbackExtentPlan(
        List<PageEdit> ReserveEdits,
        List<PageEdit> FreeAllocatedEdits,
        List<uint> AllocatedPages,
        List<uint> UnusedExtentPages);

    /// <summary>
    /// Plan the three page-1 steps for a rolled-back ACCDB statement that allocated <paramref name="allocatedPages"/>
    /// from the committed global map (<c>evidence/r-q29-stmt-rollback-counters/noan-dup-row2-newpage-live</c>: page 50
    /// allocated from <c>fc ff ff ff</c> at offset 4038; Group 1 clears 50..79 to <c>00 00 00 00</c>; Group 2 frees
    /// page 50 to <c>04 00 00 00</c>; Close returns 51..79 to <c>fc ff ff ff</c>; closed-file multi-page match on
    /// <c>noan-dup-twopages</c> and <c>ins-dup-fail-two-pages</c>, whose live page-1 state between Group 2 and Close is
    /// not recorded). Refuses by name when free pages lie inside <see cref="ExtentPages"/>, when an allocated page
    /// spills past <c>firstFreeBefore / 8</c>, or when a page past <see cref="ExtentPages"/> in the 4-byte block is
    /// already cleared.
    /// </summary>
    internal bool TryPlanRollbackExtent(IReadOnlyCollection<uint> allocatedPages, out RollbackExtentPlan? plan, out string? failure)
    {
        plan = null;
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent)
        {
            failure = PendingRollbackExtentFailure;
            return false;
        }
        if (allocatedPages.Count == 0)
        {
            failure = "the rolled-back statement has no recorded global-map page numbers";
            return false;
        }
        if (!TryCaptureGlobalFreeMap(seen: null, out uint firstFreeBefore, out byte[] globalMapBefore, out failure, allowFreeInsideExtent: true))
        {
            return false;
        }
        HashSet<uint> allocatedSet = [.. allocatedPages];
        uint maxAllocated = 0;
        foreach (uint page in allocatedSet)
        {
            if (page < firstFreeBefore)
            {
                failure = $"allocated page {page} precedes first free page {firstFreeBefore} in page 1";
                return false;
            }
            if (page > maxAllocated)
            {
                maxAllocated = page;
            }
        }
        if (maxAllocated / 8 != firstFreeBefore / 8)
        {
            failure = $"allocated page {maxAllocated} spills past first free page {firstFreeBefore}'s global-map byte ({firstFreeBefore / 8}): page-1 extent reservation across map bytes is not recorded";
            return false;
        }

        MapRules m = _d.Map;
        uint targetPage = m.GlobalMapPage;
        int expectedBlock = 0;
        if (globalMapBefore.Length == _d.PageSize && globalMapBefore[_d.DataPage.Kind.Offset] == 0x05)
        {
            if (!TryResolveGlobalMapTarget(seen: null, firstFreeBefore, out targetPage, out expectedBlock, out failure))
            {
                return false;
            }
        }
        uint blockEnd = (uint)Math.Min(((ulong)(firstFreeBefore / 8) * 8UL) + 32UL, MaxPages);
        SortedDictionary<int, byte> reserveClearByOffset = [];
        SortedDictionary<int, byte> freeAllocatedSetByOffset = [];
        List<uint> plannedAllocatedPages = [];
        List<uint> unusedExtentPages = [];
        for (uint page = firstFreeBefore; page < blockEnd; page++)
        {
            if (!TryCapturedGlobalBit(globalMapBefore, expectedBlock, page, out int offset, out byte mask, out failure))
            {
                if (page > firstFreeBefore)
                {
                    break;
                }
                failure = "the global map reservation: " + failure;
                return false;
            }
            bool wasFree = (globalMapBefore[offset] & mask) != 0;
            if (!wasFree)
            {
                if (page >= ExtentPages)
                {
                    failure = $"page {page} past file extent {ExtentPages} is already cleared in page {targetPage}: a page-1 extent reservation is already active";
                    return false;
                }
                continue;
            }
            reserveClearByOffset[offset] = (byte)(reserveClearByOffset.GetValueOrDefault(offset) | mask);
            if (allocatedSet.Contains(page))
            {
                plannedAllocatedPages.Add(page);
                freeAllocatedSetByOffset[offset] = (byte)(freeAllocatedSetByOffset.GetValueOrDefault(offset) | mask);
            }
            else
            {
                unusedExtentPages.Add(page);
            }
        }
        if (freeAllocatedSetByOffset.Count == 0)
        {
            failure = "none of the rolled-back allocated pages were free in the committed global map";
            return false;
        }

        List<PageEdit> reserveEdits = [];
        foreach ((int offset, byte clearMask) in reserveClearByOffset)
        {
            reserveEdits.Add(new PageEdit(targetPage, new BitDelta(offset, 0, clearMask), PageRole.Map));
        }
        List<PageEdit> freeAllocatedEdits = [];
        foreach ((int offset, byte setMask) in freeAllocatedSetByOffset)
        {
            freeAllocatedEdits.Add(new PageEdit(targetPage, new BitDelta(offset, setMask, 0), PageRole.Map));
        }
        plan = new RollbackExtentPlan(reserveEdits, freeAllocatedEdits, plannedAllocatedPages, unusedExtentPages);
        failure = null;
        return true;
    }

    /// <summary>
    /// Plan the 4-byte (32-page) global-map extent reservation anchored at <c>firstFreeBefore / 8</c> for a depth-1
    /// transactional DDL CommitTrans or Rollback (<c>evidence/r-q28-schema-write-open/txn-sql-create-commit</c>,
    /// <c>evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb</c>,
    /// <c>evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-mdb</c>,
    /// <c>evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-accdb</c>,
    /// <c>evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-mdb</c>). When <paramref name="overlay"/> is
    /// non-null (CommitTrans), bits already cleared in <paramref name="overlay"/> are skipped so only the remaining
    /// unused bits in the 32-page block are cleared and returned in <paramref name="unusedReservedPages"/>; when
    /// <paramref name="overlay"/> is null (Rollback), every free bit in the 32-page block is cleared and returned in
    /// <paramref name="unusedReservedPages"/> for release at Close.
    /// </summary>
    internal bool TryPlanOverlayExtentReservation(
        PrivateOverlay? overlay,
        out List<PageEdit> reserveEdits,
        out List<uint> unusedReservedPages,
        out string? failure)
    {
        reserveEdits = [];
        unusedReservedPages = [];
        if (!_allowPendingRollbackExtent && _cache.HasPendingRollbackExtent)
        {
            failure = PendingRollbackExtentFailure;
            return false;
        }
        if (!TryCaptureGlobalFreeMap(seen: null, out uint firstFreeBefore, out byte[] globalMapBefore, out failure, allowFreeInsideExtent: true))
        {
            return false;
        }
        if (globalMapBefore.Length != _d.PageSize)
        {
            failure = null;
            return true;
        }
        MapRules m = _d.Map;
        uint targetPage = m.GlobalMapPage;
        int expectedBlock = 0;
        if (globalMapBefore[_d.DataPage.Kind.Offset] == 0x05
            && !TryResolveGlobalMapTarget(overlay, firstFreeBefore, out targetPage, out expectedBlock, out failure))
        {
            return false;
        }
        byte[]? overlayMap = null;
        if (overlay is not null)
        {
            using PinLeaseResult pin = new PageSource(_cache, overlay).PinLease(targetPage);
            if (!pin.Succeeded)
            {
                failure = $"page {targetPage} could not be read from the overlay";
                return false;
            }
            overlayMap = pin.Bytes.ToArray();
        }
        uint blockEnd = (uint)Math.Min(((ulong)(firstFreeBefore / 8) * 8UL) + 32UL, MaxPages);
        SortedDictionary<int, byte> clearByOffset = [];
        for (uint page = firstFreeBefore; page < blockEnd; page++)
        {
            if (!TryCapturedGlobalBit(globalMapBefore, expectedBlock, page, out int offset, out byte mask, out failure))
            {
                if (page > firstFreeBefore)
                {
                    break;
                }
                failure = "the global map reservation: " + failure;
                return false;
            }
            bool wasFreeBefore = (globalMapBefore[offset] & mask) != 0;
            if (!wasFreeBefore)
            {
                if (page >= ExtentPages)
                {
                    failure = $"page {page} past file extent {ExtentPages} is already cleared in page {targetPage}";
                    return false;
                }
                continue;
            }
            if (overlayMap is not null && (overlayMap[offset] & mask) == 0)
            {
                continue;
            }
            clearByOffset[offset] = (byte)(clearByOffset.GetValueOrDefault(offset) | mask);
            unusedReservedPages.Add(page);
        }
        foreach ((int offset, byte clearMask) in clearByOffset)
        {
            reserveEdits.Add(new PageEdit(targetPage, new BitDelta(offset, 0, clearMask), PageRole.Map));
        }
        failure = null;
        return true;
    }

    /// <summary>The cache the allocator reads.</summary>
    public PageCache File => _cache;

    /// <summary>
    /// Record <paramref name="page"/> as allocated by this allocator and drop it from <see cref="_zeroGapPages"/>
    /// so a later allocation into a freed non-contiguous gap (e.g., <c>evidence/r-def-expr-sql/ddl-column-clauses</c>
    /// <c>Cc29</c> after <c>Cc20</c>/<c>Cc21</c> 3380 rollbacks) is never zeroed at commit finalization.
    /// </summary>
    private void MarkHandedOut(uint page)
    {
        _handedOut.Add(page);
        _zeroGapPages.Remove(page);
        if (page >= LargeFileMode.StandardMaxPages)
        {
            CrossedStandardExtent = true;
        }
    }

    private byte[] BuildReferenceBitmapPage(
        int blockIndex,
        long perBitmap,
        uint allocPage,
        ReadOnlySpan<uint> newlyAllocatedBitmapPages,
        MapDeclaration? inlineDecl,
        MapRules m)
    {
        byte[] bmpBytes = new byte[_d.PageSize];
        bmpBytes[0] = 0x05;
        bmpBytes[1] = 0x01;
        bmpBytes.AsSpan(m.BitmapPageBodyOffset).Fill(0xFF);

        long blockBase = (long)blockIndex * perBitmap;
        long blockEnd = blockBase + perBitmap;

        // Every page prior to allocPage within this block is already allocated (0) unless preserved as an inline hole.
        long clearLimit = Math.Min(blockEnd, (long)allocPage);
        for (long p = blockBase; p < clearLimit; p++)
        {
            ClearBitmapBit(bmpBytes, (int)(p - blockBase), m);
        }

        // When promoting from an inline Type 0x00 map, preserve any free interior holes within this block
        // that have not already been handed out or reserved.
        if (inlineDecl is not null)
        {
            long inlineStart = inlineDecl.InlineBase;
            long inlineEnd = inlineStart + ((long)inlineDecl.InlineBitmap.Length * 8);
            long overlapStart = Math.Max(blockBase, inlineStart);
            long overlapEnd = Math.Min(blockEnd, inlineEnd);
            for (long p = overlapStart; p < overlapEnd; p++)
            {
                int inlineBit = (int)(p - inlineStart);
                if ((inlineDecl.InlineBitmap[inlineBit / 8] & (1 << (inlineBit % 8))) != 0)
                {
                    uint pageNum = (uint)p;
                    if (!_handedOut.Contains(pageNum) && !_reservedBlockPages.Contains(pageNum))
                    {
                        SetBitmapBit(bmpBytes, (int)(p - blockBase), m);
                    }
                }
            }
        }

        foreach (uint h in _handedOut)
        {
            if (h >= blockBase && h < blockEnd)
            {
                ClearBitmapBit(bmpBytes, (int)(h - blockBase), m);
            }
        }
        foreach (uint r in _reservedBlockPages)
        {
            if (r >= blockBase && r < blockEnd)
            {
                ClearBitmapBit(bmpBytes, (int)(r - blockBase), m);
            }
        }
        if (allocPage >= blockBase && allocPage < blockEnd)
        {
            ClearBitmapBit(bmpBytes, (int)(allocPage - blockBase), m);
        }
        foreach (uint bmpPage in newlyAllocatedBitmapPages)
        {
            if (bmpPage >= blockBase && bmpPage < blockEnd)
            {
                ClearBitmapBit(bmpBytes, (int)(bmpPage - blockBase), m);
            }
        }

        // A-04 §§4.1, 6.1, 6.3: Block 512 covers pages 16,760,832..16,777,215 (16,384 valid bits).
        // Unconditionally clear (mark allocated/unallocatable) every tail bit >= LargeFileMaxPages (16,777,216)
        // so page 0x0100_0000 can never be handed out. (Block 16 tail bits 511..32,735 stay 1 per LFM-PAGE1 700870f244.a1.)
        if (blockEnd > LargeFileMode.LargeFileMaxPages)
        {
            long tailStart = Math.Max(blockBase, LargeFileMode.LargeFileMaxPages);
            for (long p = tailStart; p < blockEnd; p++)
            {
                ClearBitmapBit(bmpBytes, (int)(p - blockBase), m);
            }
        }
        return bmpBytes;
    }

    /// <summary>
    /// Cached per-cache 65-byte full-block summary bitset and <see cref="FirstFreeBlockHint"/> across the 513
    /// global-map blocks (A-04 §6.3, P3, T-LARGE-14). Invalidated whenever Page 1 or any known-full bitmap page's
    /// <see cref="PageCache.CurrentImage"/> advances (on free, publish, external refresh, or overlay edit).
    /// </summary>
    private sealed class GlobalAllocatorBlockHint
    {
        private const int MaxBlocks = LargeFileMode.MaxReferenceMapPointers; // 513
        private readonly Lock _lock = new();
        private readonly byte[] _fullBlocks = new byte[(MaxBlocks + 7) / 8]; // 65 bytes
        private readonly uint[] _bitmapPages = new uint[MaxBlocks];
        private readonly ImageId[] _bitmapImages = new ImageId[MaxBlocks];
        private ImageId _page1Image;
        private ulong _verifiedSerial = ulong.MaxValue;
        private int _firstFreeBlockHint;
        private bool _hasCachedMaxPages;
        private ImageId _page0Image;
        private ulong _page0StructuralSerial;
        private FormatDescriptor? _page0Format;
        private ulong _cachedMaxPages;

        public ulong ResolveDefaultMaxPages(PageCache cache, FormatDescriptor d)
        {
            ImageId page0Id = cache.CurrentImage(0);
            ulong page0Serial = cache.StructuralCommitSerial(0);
            lock (_lock)
            {
                if (_hasCachedMaxPages
                    && _page0Image == page0Id
                    && _page0StructuralSerial == page0Serial
                    && ReferenceEquals(_page0Format, d))
                {
                    return _cachedMaxPages;
                }
            }
            ulong serialBefore = cache.StructuralCommitSerial(0);
            using PinLeaseResult page0 = cache.PinLease(0);
            if (!page0.Succeeded)
            {
                return LargeFileMode.StandardMaxPages;
            }
            ulong resolved = ProfileSelector.Select(page0.Bytes, out FileProfile? profile, d) == ProfileRefusal.None
                && profile is { IsAce: true, IsLargeFileSealed: true }
                    ? LargeFileMode.LargeFileMaxPages
                    : LargeFileMode.StandardMaxPages;
            ulong serialAfter = cache.StructuralCommitSerial(0);
            if (serialBefore == serialAfter && cache.CurrentImage(0) == page0.Image)
            {
                lock (_lock)
                {
                    _page0Image = page0.Image;
                    _page0StructuralSerial = serialAfter;
                    _page0Format = d;
                    _cachedMaxPages = resolved;
                    _hasCachedMaxPages = true;
                }
            }
            return resolved;
        }

        public int ResolveStartBlock(
            PageCache cache,
            MapDeclaration decl,
            ImageId page1Image,
            PrivateOverlay? seen,
            Dictionary<uint, byte[]> pendingBitmaps)
        {
            lock (_lock)
            {
                if (_page1Image != page1Image)
                {
                    ResetLocked(page1Image);
                    return 0;
                }
                int limit = Math.Min(_firstFreeBlockHint, decl.BitmapPages.Count);
                if (limit == 0)
                {
                    return 0;
                }
                ulong serial = cache.PublishedSerial;
                bool serialChanged = serial != _verifiedSerial;
                for (int b = 0; b < limit; b++)
                {
                    uint bmp = decl.BitmapPages[b];
                    if (bmp == 0 || bmp != _bitmapPages[b] || pendingBitmaps.ContainsKey(bmp) || (seen is not null && seen.ContainsChangedPage(bmp)))
                    {
                        ClearBlockLocked(b);
                        return b;
                    }
                    if (serialChanged && cache.CurrentImage(bmp) != _bitmapImages[b])
                    {
                        ClearBlockLocked(b);
                        return b;
                    }
                }
                if (serialChanged)
                {
                    _verifiedSerial = serial;
                }
                return limit;
            }
        }

        public void MarkBlockFull(int block, uint bitmapPage, ImageId bitmapImage, ImageId page1Image)
        {
            if ((uint)block >= MaxBlocks)
            {
                return;
            }
            lock (_lock)
            {
                if (_page1Image != page1Image)
                {
                    ResetLocked(page1Image);
                }
                _bitmapPages[block] = bitmapPage;
                _bitmapImages[block] = bitmapImage;
                _fullBlocks[block >> 3] |= (byte)(1 << (block & 7));
                // Never stamp _verifiedSerial here: only ResolveStartBlock advances _verifiedSerial after checking 0..limit-1.
                while (_firstFreeBlockHint < MaxBlocks && (_fullBlocks[_firstFreeBlockHint >> 3] & (1 << (_firstFreeBlockHint & 7))) != 0)
                {
                    _firstFreeBlockHint++;
                }
            }
        }

        public void NotifyBlockMayHaveFree(int block)
        {
            if ((uint)block >= MaxBlocks)
            {
                return;
            }
            lock (_lock)
            {
                ClearBlockLocked(block);
            }
        }

        private void ClearBlockLocked(int block)
        {
            _fullBlocks[block >> 3] &= (byte)~(1 << (block & 7));
            if (block < _firstFreeBlockHint)
            {
                _firstFreeBlockHint = block;
            }
        }

        private void ResetLocked(ImageId page1Image)
        {
            Array.Clear(_fullBlocks);
            _page1Image = page1Image;
            _verifiedSerial = ulong.MaxValue;
            _firstFreeBlockHint = 0;
        }
    }
}

/// <summary>
/// Rebase-checked multi-byte bitmap delta applying set/clear bitmasks across one contiguous slice of a usage-map or
/// <c>0x05</c> bitmap page in a single <see cref="PageEdit"/> (A-04 §6.3, O2, P15: <c>&lt;= 513</c> edits across 64 GiB).
/// </summary>
public sealed class BulkBitDelta : IPageDelta
{
    public BulkBitDelta(int startOffset, byte[] setMasks, byte[]? clearMasks = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startOffset);
        ArgumentNullException.ThrowIfNull(setMasks);
        if (setMasks.Length == 0)
        {
            throw new ArgumentException("BulkBitDelta requires at least one byte.", nameof(setMasks));
        }
        if (clearMasks is not null && clearMasks.Length != setMasks.Length)
        {
            throw new ArgumentException("ClearMasks length must match SetMasks length.", nameof(clearMasks));
        }
        StartOffset = startOffset;
        SetMasks = setMasks;
        ClearMasks = clearMasks;
    }

    public int StartOffset { get; }

    public byte[] SetMasks { get; }

    public byte[]? ClearMasks { get; }

    public DeltaFootprint Footprint => new(StartOffset, SetMasks.Length);

    public void Apply(Span<byte> decodedPage)
    {
        byte[] set = SetMasks;
        byte[]? clear = ClearMasks;
        for (int i = 0; i < set.Length; i++)
        {
            byte s = set[i];
            byte c = clear is null ? (byte)0 : clear[i];
            if ((s | c) != 0)
            {
                decodedPage[StartOffset + i] = (byte)((decodedPage[StartOffset + i] & ~c) | s);
            }
        }
    }
}

/// <summary>
/// Bounded-memory page deduplicator (A-04 §6.3, O2, P15): starts as a small <see cref="HashSet{T}"/> for normal
/// workloads and promotes automatically to a flat 2 MiB bitset (<c>ulong[262_144]</c>, covering all 16,777,216 pages
/// of 64 GiB Large-File Mode) when cardinality exceeds 4,096 pages, eliminating <c>O(N^2)</c> linear deduplication
/// and multi-hundred-MB hash-set spills.
/// </summary>
internal struct PageDedupSet
{
    private const int BitsetThreshold = 4096;
    private const int BitsetWords = (int)(LargeFileMode.LargeFileMaxPages / 64); // 262,144 ulongs = 2 MiB

    private HashSet<uint>? _small;
    private ulong[]? _bitset;

    public PageDedupSet(IReadOnlyCollection<uint>? initial)
    {
        _small = null;
        _bitset = null;
        if (initial is { Count: > 0 })
        {
            if (initial.Count > BitsetThreshold)
            {
                _bitset = new ulong[BitsetWords];
                foreach (uint p in initial)
                {
                    AddBitset(p);
                }
            }
            else
            {
                _small = new HashSet<uint>(initial);
            }
        }
    }

    public bool Add(uint page)
    {
        if (_bitset is not null)
        {
            return AddBitset(page);
        }
        _small ??= [];
        if (!_small.Add(page))
        {
            return false;
        }
        if (_small.Count > BitsetThreshold && page < LargeFileMode.LargeFileMaxPages)
        {
            PromoteToBitset();
        }
        return true;
    }

    public readonly bool Contains(uint page)
    {
        if (_bitset is not null)
        {
            if (page >= LargeFileMode.LargeFileMaxPages)
            {
                return _small?.Contains(page) ?? false;
            }
            return (_bitset[page >> 6] & (1UL << (int)(page & 63))) != 0;
        }
        return _small?.Contains(page) ?? false;
    }

    private bool AddBitset(uint page)
    {
        if (page >= LargeFileMode.LargeFileMaxPages)
        {
            _small ??= [];
            return _small.Add(page);
        }
        int word = (int)(page >> 6);
        ulong mask = 1UL << (int)(page & 63);
        ulong prev = _bitset![word];
        if ((prev & mask) != 0)
        {
            return false;
        }
        _bitset[word] = prev | mask;
        return true;
    }

    private void PromoteToBitset()
    {
        ulong[] bits = new ulong[BitsetWords];
        HashSet<uint>? overflow = null;
        foreach (uint p in _small!)
        {
            if (p < LargeFileMode.LargeFileMaxPages)
            {
                bits[p >> 6] |= 1UL << (int)(p & 63);
            }
            else
            {
                (overflow ??= []).Add(p);
            }
        }
        _bitset = bits;
        _small = overflow;
    }
}
