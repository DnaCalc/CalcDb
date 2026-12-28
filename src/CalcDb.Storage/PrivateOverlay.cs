using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CalcDb.Storage;

/// <summary>A local locker (a Workspace or Connection, II-09 §1). Private overlays belong to it, not to the file session (II-03 §5.1).</summary>
public readonly record struct LockerId(ulong Value);

/// <summary>
/// An accepted change of one page, kept so publication can rebuild the page over the latest committed base without
/// replaying semantic effects (II-03 §5.1, II-09 §23). It applies to the <b>decoded</b> page. The pager knows only byte
/// deltas; row, index and map deltas of the format layer (W-04/private-codecs, W-05) implement this interface.
/// </summary>
public interface IPageDelta
{
    /// <summary>Whether the delta defines the whole page, so the result does not depend on the base it applies to.</summary>
    bool ReplacesPage => false;

    /// <summary>
    /// The bytes and bits whose value in the base the delta was accepted over (W-05/local-lockers-rebase, II-09 §23
    /// "revalidate the affected native conflict conditions"). A rebase over a newer committed page is valid only where
    /// another locker's publication left them as they were; otherwise the publication stops before any effect with a
    /// <see cref="RebaseConflict"/>. A delta that does not say is checked over the whole page.
    /// </summary>
    DeltaFootprint Footprint => DeltaFootprint.WholePage;

    /// <summary>
    /// Whether applying this delta on a TableDef segment page leaves all TableDef structure and UsageMap locators
    /// unchanged (for example, in-place row/index/AutoNumber counter updates). Callers that only need to detect
    /// relocated UsageMap locators can skip re-decoding the TableDef stream when every overlay delta on its segment
    /// pages reports <see langword="true"/>.
    /// </summary>
    bool PreservesTableDefMapLocators => false;

    /// <summary>
    /// Whether this delta has an immutable payload, stable <see cref="ReplacesPage"/> and <see cref="Footprint"/>
    /// metadata, and purely deterministic <see cref="Apply"/> behavior, allowing <see cref="PrivateOverlay"/> to
    /// derive consecutive <see cref="DeltaFootprint.WholePage"/> footprints from one page-scope anchor.
    /// </summary>
    bool IsDeterministicWholePageCompactable => false;

    void Apply(Span<byte> decodedPage);
}

/// <summary>
/// The part of a decoded page a delta depends on (<see cref="IPageDelta.Footprint"/>): <see cref="Length"/> bytes at
/// <see cref="Offset"/>, and within a single byte only the bits of <see cref="Mask"/>. A length of -1 is the whole page;
/// <see cref="None"/> reads nothing of the base.
/// </summary>
public readonly record struct DeltaFootprint(int Offset, int Length, byte Mask = 0xFF)
{
    public static DeltaFootprint WholePage { get; } = new(0, -1);

    public static DeltaFootprint None { get; } = new(0, 0);

    public bool IsNone => Length == 0;

    internal int LengthIn(int pageSize) => Length < 0 ? pageSize : Length;

    /// <summary>Whether the footprint's bytes (masked) are equal in the two images.</summary>
    internal bool Same(ReadOnlySpan<byte> captured, ReadOnlySpan<byte> current)
    {
        ReadOnlySpan<byte> now = current.Slice(Offset, captured.Length);
        if (Mask == 0xFF)
        {
            return now.SequenceEqual(captured);
        }
        for (int i = 0; i < captured.Length; i++)
        {
            if (((now[i] ^ captured[i]) & Mask) != 0)
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// Why a publication refused to rebase (II-09 §23): another locker's commit changed bytes that
/// <paramref name="Delta"/> was accepted over, so writing it over the newer page would lose that commit or apply a stale
/// decision. The local lock footprint (II-09 §24) normally excludes this; reaching it means a footprint missed the page.
/// </summary>
public readonly record struct RebaseConflict(ulong Page, int DeltaIndex, DeltaFootprint Footprint);

/// <summary>Write <see cref="Bytes"/> at <see cref="Offset"/>: a field whose new value does not depend on the base (a row's Long, F-76).</summary>
public sealed record BytePatch(int Offset, byte[] Bytes) : IPageDelta
{
    /// <summary>The bytes it overwrites: a sibling's change of the same bytes would be lost (F-76 compares by row, not by page).</summary>
    public DeltaFootprint Footprint => new(Offset, Bytes.Length);

    public void Apply(Span<byte> decodedPage) => Bytes.CopyTo(decodedPage[Offset..]);
}

/// <summary>
/// Set and clear bits of one byte: an allocation-map change. Applied to a fresh base it composes with a sibling's
/// committed bits (F-76: B's FD and A's clear of 01 give FC, not a stale FE).
/// </summary>
public sealed record BitDelta(int Offset, byte Set, byte Clear) : IPageDelta
{
    /// <summary>Only its own bits: a sibling that changed the same bits allocated or freed the same page (II-09 §23).</summary>
    public DeltaFootprint Footprint => new(Offset, 1, (byte)(Set | Clear));

    public bool IsDeterministicWholePageCompactable => true;

    public void Apply(Span<byte> decodedPage) => decodedPage[Offset] = (byte)((decodedPage[Offset] & ~Clear) | Set);
}

/// <summary>
/// A complete decoded page (for example a page rewritten whole after reuse): the base is not read. The allocation claim
/// that made the page this locker's excludes other lockers from it (II-09 §24), so the rebase checks nothing.
/// </summary>
public sealed record WholePage(byte[] Bytes) : IPageDelta
{
    public bool ReplacesPage => true;

    public DeltaFootprint Footprint => DeltaFootprint.None;

    public void Apply(Span<byte> decodedPage)
    {
        if (Bytes.Length != decodedPage.Length)
        {
            throw new ArgumentException($"A whole-page delta is {decodedPage.Length} bytes, not {Bytes.Length}.");
        }
        Bytes.CopyTo(decodedPage);
    }
}

/// <summary>The private revision an edit produced, or why there is none (the overlay is then unchanged).</summary>
public readonly record struct EditResult(ImageId? Image, PinFailureKind? Failure, string? Detail = null)
{
    public bool Succeeded => Image is not null;
}

/// <summary>
/// One locker's private overlay (II-03 §5.1): for each page it changed, the base it was built from, its current private
/// revision, the accepted deltas and the scope-before restore points. Different lockers have separate overlays
/// of the same page. Private images live in cache frames with no native source; eviction never writes them to the
/// file: under pressure they spill (II-03 §5.2). Used by its locker's one caller at a time.
/// </summary>
public sealed class PrivateOverlay : IDisposable
{
    private readonly PageCache _cache;
    private int _busy;

    internal PrivateOverlay(PageCache cache, LockerId locker, ReadView? view)
    {
        _cache = cache;
        Locker = locker;
        View = view;
    }

    public LockerId Locker { get; }

    /// <summary>The locker's registered private-read view for pages it has not changed; null reads the current images.</summary>
    public ReadView? View { get; }

    /// <summary>The open scope: 0 is the transaction, each nested statement or transaction scope adds one.</summary>
    public int Depth { get; internal set; }

    internal Dictionary<ulong, OverlayPage> Pages { get; } = [];

    /// <summary>
    /// Pages that have a <see cref="ScopeBefore"/> at each nested scope depth (index <c>scope - 1</c>), with no
    /// duplicates. Maintained in lockstep with <see cref="OverlayPage.Befores"/> so commit and rollback touch only the
    /// ending scope's own pages, and cleared-in-place so steady-state scope cycles allocate nothing.
    /// </summary>
    internal List<List<ulong>> ScopePages { get; } = [];

    internal bool Publishing { get; set; }

    internal ulong PublicationEpoch { get; set; }

    internal bool Disposed { get; set; }

    internal ulong MaxPagePlusOneCache { get; set; }

    internal bool MaxPagePlusOneValid { get; set; } = true;

    internal ulong MutationGenerationValue { get; set; }

    internal ulong CachedSnapshotGeneration { get; set; } = ulong.MaxValue;

    internal ImmutableArray<(ulong Page, ImageId Image)> CachedSnapshot { get; set; }

    /// <summary>Advance mutation generation and immediately drop any obsolete cached snapshot array (Astra Wave 20 #3).</summary>
    internal void AdvanceMutationGeneration()
    {
        MutationGenerationValue++;
        CachedSnapshot = default;
        CachedSnapshotGeneration = ulong.MaxValue;
    }

    internal PageCache Cache => _cache;

    internal void RecordScopePage(int scope, ulong pageNumber) => ScopePages[scope - 1].Add(pageNumber);

    /// <summary>Pages with a private revision (allocates a snapshot copy; prefer O(1) accessors below when not enumerating).</summary>
    public IReadOnlyCollection<ulong> ChangedPages => _cache.OverlayPages(this);

    /// <summary>Number of pages with a private revision (O(1), allocation-free).</summary>
    public int ChangedPageCount => _cache.OverlayPageCount(this);

    /// <summary>True when <paramref name="pageNumber"/> has a private revision in this overlay (O(1), allocation-free).</summary>
    public bool ContainsChangedPage(ulong pageNumber) => _cache.OverlayContainsPage(this, pageNumber);

    /// <summary>
    /// True when <paramref name="pageNumber"/> has at least one accepted delta in this overlay that may alter TableDef
    /// structure or UsageMap locators (i.e. <see cref="IPageDelta.PreservesTableDefMapLocators"/> is
    /// <see langword="false"/>). O(1) and allocation-free.
    /// </summary>
    public bool HasStructuralPageChange(ulong pageNumber) => _cache.OverlayHasStructuralPageChange(this, pageNumber);

    /// <summary>One past the highest page number in this overlay, or 0 when empty (O(1) cached; O(n) recomputation after highest-page removal).</summary>
    public ulong MaxChangedPagePlusOne => _cache.OverlayMaxPagePlusOne(this);

    /// <summary>Monotonic counter incremented whenever this overlay's pages or revisions change (O(1), allocation-free).</summary>
    public ulong MutationGeneration => _cache.OverlayMutationGeneration(this);

    /// <summary>The current private revision of <paramref name="pageNumber"/>, if this locker changed it.</summary>
    public ImageId? PrivateImage(ulong pageNumber) => _cache.OverlayImage(this, pageNumber);

    /// <summary>
    /// Atomically capture this overlay's <see cref="MutationGeneration"/> and every <c>(Page, PrivateImage)</c> pair
    /// under a single cache latch, reusing a generation-keyed cached <see cref="ImmutableArray{T}"/> when the overlay
    /// has not mutated since the previous snapshot (Wave 20C).
    /// </summary>
    public (ulong Generation, ImmutableArray<(ulong Page, ImageId Image)> Pages) SnapshotPageImages() =>
        _cache.OverlayPageImagesSnapshot(this);

    /// <summary>Apply an accepted delta in the open scope (BeginPageEdit, II-03 §5.1).</summary>
    public EditResult Edit(ulong pageNumber, IPageDelta delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        Enter();
        try
        {
            return _cache.EditOverlay(this, pageNumber, delta);
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Pin the page as this locker sees it: its private revision (sealed by the pin) or its view's image.</summary>
    public PinResult Pin(ulong pageNumber, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default) =>
        _cache.PinThroughOverlay(this, pageNumber, admission, cancellation);

    /// <summary>Zero-allocation value-type pin for the page as this locker sees it (II-03 §5.1, perf-pagepin-struct).</summary>
    public PinLeaseResult PinLease(ulong pageNumber, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default) =>
        _cache.PinLeaseThroughOverlay(this, pageNumber, admission, cancellation);

    /// <summary>Open a nested scope; returns its depth.</summary>
    public int BeginScope()
    {
        Enter();
        try
        {
            return _cache.BeginOverlayScope(this);
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Merge the innermost scope into its parent.</summary>
    public void CommitScope()
    {
        Enter();
        try
        {
            _cache.EndOverlayScope(this, commit: true);
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Remove the innermost scope's deltas and restore its scope-before images; no native write, no sibling change.</summary>
    public void RollbackScope()
    {
        Enter();
        try
        {
            _cache.EndOverlayScope(this, commit: false);
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Remove <paramref name="pageNumber"/> from this overlay after publishing its page changes externally.</summary>
    public bool DiscardPage(ulong pageNumber)
    {
        Enter();
        try
        {
            return _cache.DiscardOverlayPage(this, pageNumber);
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Discard every scope: the locker sees committed images again. No native page is restored or written.</summary>
    public void Rollback()
    {
        Enter();
        try
        {
            _cache.RollbackOverlay(this);
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Roll back and leave the cache.</summary>
    public void Dispose()
    {
        Enter();
        try
        {
            _cache.DisposeOverlay(this);
        }
        finally
        {
            Leave();
        }
    }

    private void Enter()
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            throw new InvalidOperationException("A private overlay is used by one caller at a time.");
        }
    }

    private void Leave() => Volatile.Write(ref _busy, 0);
}

/// <summary>
/// A nested scope's restore point for one page: the revision before <see cref="Scope"/> first touched the page (null
/// when the page had no private revision then) and the count of deltas on the page when <see cref="Scope"/> first
/// touched it. Because scopes are strictly LIFO, <see cref="OverlayPage.Befores"/> stays strictly ascending in
/// <see cref="Scope"/> and rolling back <see cref="Scope"/> truncates <see cref="OverlayPage.Deltas"/> to
/// <see cref="DeltaStart"/>.
/// </summary>
internal readonly record struct ScopeBefore(int Scope, ImageId? Before, int DeltaStart, int StructuralDeltaStart, int WholePageAnchorStart);

/// <summary>One page of an overlay.</summary>
internal sealed class OverlayPage(ImageId baseImage, ImageId current)
{
    /// <summary>
    /// Sentinel stored in <see cref="Deltas"/> when a <see cref="DeltaFootprint.WholePage"/> delta follows an
    /// existing concrete full-page anchor after the last <see cref="IPageDelta.ReplacesPage"/> delta on this page
    /// (W-01/perf Wave 14). Rebase revalidation verifies the concrete anchor and deterministic replay guarantees exact
    /// equality for subsequent derived deltas without copying 4 KiB per row.
    /// </summary>
    internal static readonly byte[] DerivedWholePageSeen = [];

    /// <summary>The committed image the first revision was built from (rebase does not depend on it, II-09 §23).</summary>
    public ImageId Base { get; } = baseImage;

    public ImageId Current { get; set; } = current;

    /// <summary>
    /// Accepted deltas in acceptance order, each with the bytes of its footprint as it saw them when accepted (null for
    /// an empty footprint, or <see cref="DerivedWholePageSeen"/> when derived from an earlier concrete whole-page
    /// anchor): the publication's revalidation compares them with the rebuilt page at that delta (II-09 §23).
    /// </summary>
    public List<(IPageDelta Delta, byte[]? Seen)> Deltas { get; } = [];

    /// <summary>
    /// Number of accepted deltas in <see cref="Deltas"/> whose <see cref="IPageDelta.PreservesTableDefMapLocators"/> is
    /// <see langword="false"/>. Maintained in O(1) on append and scope rollback.
    /// </summary>
    public int StructuralDeltaCount { get; set; }

    /// <summary>
    /// Index in <see cref="Deltas"/> of the concrete full-page <see cref="DeltaFootprint.WholePage"/> anchor after
    /// the last <see cref="IPageDelta.ReplacesPage"/> delta, or <c>-1</c> when none exists yet.
    /// </summary>
    public int WholePageAnchorIndex { get; set; } = -1;

    /// <summary>
    /// For each nested scope that touched the page after the transaction scope, in strictly ascending scope order: the
    /// revision and delta count before it. The transaction scope needs none: rolling it back removes the page.
    /// </summary>
    public List<ScopeBefore> Befores { get; } = [];
}

public sealed partial class PageCache
{
    private readonly List<PrivateOverlay> _overlays = [];
    private readonly List<PrivateOverlay> _transientOverlays = [];

    /// <summary>Create <paramref name="locker"/>'s private overlay; one per locker.</summary>
    public PrivateOverlay CreateOverlay(LockerId locker, ReadView? view = null)
    {
        if (locker.Value == 0)
        {
            throw new ArgumentException("Locker 0 is reserved for reader history.", nameof(locker));
        }
        lock (_latch)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_overlays.Exists(o => o.Locker == locker))
            {
                throw new InvalidOperationException($"Locker {locker.Value} already has an overlay.");
            }
            var overlay = new PrivateOverlay(this, locker, view);
            _overlays.Add(overlay);
            return overlay;
        }
    }

    public PrivateOverlay CreateTransientOverlay(LockerId locker, ReadView? view = null)
    {
        if (locker.Value == 0)
        {
            throw new ArgumentException("Locker 0 is reserved for reader history.", nameof(locker));
        }
        lock (_latch)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var overlay = new PrivateOverlay(this, locker, view);
            _transientOverlays.Add(overlay);
            return overlay;
        }
    }

    internal IReadOnlyCollection<ulong> OverlayPages(PrivateOverlay overlay)
    {
        lock (_latch)
        {
            return [.. overlay.Pages.Keys];
        }
    }

    internal int OverlayPageCount(PrivateOverlay overlay)
    {
        lock (_latch)
        {
            return overlay.Pages.Count;
        }
    }

    internal bool OverlayContainsPage(PrivateOverlay overlay, ulong pageNumber)
    {
        lock (_latch)
        {
            return overlay.Pages.ContainsKey(pageNumber);
        }
    }

    internal bool OverlayHasStructuralPageChange(PrivateOverlay overlay, ulong pageNumber)
    {
        lock (_latch)
        {
            return overlay.Pages.TryGetValue(pageNumber, out OverlayPage? page) && page.StructuralDeltaCount > 0;
        }
    }

    internal ulong OverlayMaxPagePlusOne(PrivateOverlay overlay)
    {
        lock (_latch)
        {
            if (!overlay.MaxPagePlusOneValid)
            {
                ulong max = 0;
                foreach (ulong page in overlay.Pages.Keys)
                {
                    ulong extent = page + 1UL;
                    if (extent > max)
                    {
                        max = extent;
                    }
                }
                overlay.MaxPagePlusOneCache = max;
                overlay.MaxPagePlusOneValid = true;
            }
            return overlay.MaxPagePlusOneCache;
        }
    }

    internal ulong OverlayMutationGeneration(PrivateOverlay overlay)
    {
        lock (_latch)
        {
            return overlay.MutationGenerationValue;
        }
    }

    internal ImageId? OverlayImage(PrivateOverlay overlay, ulong pageNumber)
    {
        lock (_latch)
        {
            return overlay.Pages.TryGetValue(pageNumber, out OverlayPage? page) ? page.Current : null;
        }
    }

    internal (ulong Generation, ImmutableArray<(ulong Page, ImageId Image)> Pages) OverlayPageImagesSnapshot(PrivateOverlay overlay)
    {
        lock (_latch)
        {
            ulong gen = overlay.MutationGenerationValue;
            if (overlay.CachedSnapshotGeneration == gen && !overlay.CachedSnapshot.IsDefault)
            {
                return (gen, overlay.CachedSnapshot);
            }
            int count = overlay.Pages.Count;
            ImmutableArray<(ulong Page, ImageId Image)> snapshot;
            if (count == 0)
            {
                snapshot = [];
            }
            else
            {
                var arr = new (ulong Page, ImageId Image)[count];
                int i = 0;
                foreach (KeyValuePair<ulong, OverlayPage> kv in overlay.Pages)
                {
                    arr[i++] = (kv.Key, kv.Value.Current);
                }
                snapshot = ImmutableCollectionsMarshal.AsImmutableArray(arr);
            }
            overlay.CachedSnapshot = snapshot;
            overlay.CachedSnapshotGeneration = gen;
            return (gen, snapshot);
        }
    }

    internal EditResult EditOverlay(PrivateOverlay overlay, ulong pageNumber, IPageDelta delta)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(pageNumber, ulong.MaxValue);
        bool preservesMapLocators = delta.PreservesTableDefMapLocators;
        bool replacesPage = delta.ReplacesPage;
        DeltaFootprint footprint = delta.Footprint;
        bool isCompactable = delta.IsDeterministicWholePageCompactable;
        bool isWholePageFootprint = isCompactable && !replacesPage && footprint == DeltaFootprint.WholePage;
        bool omitWholePageSeen = false;
        ImageId? copyFrom = null;
        bool copyFromCurrentPage = false;
        ImageId baseImage;
        ImageId leasedImage = default;
        ImageId copySourceLeasedImage = default;
        ulong publicationEpoch;
        bool create;
        bool pushScopeBefore = false;
        int scopeDepth = 0;
        Memory<byte>? lease = null;
        Memory<byte>? copySourceLease = null;
        lock (_latch)
        {
            ThrowIfUnusable(overlay);
            publicationEpoch = overlay.PublicationEpoch;
            if (!overlay.Pages.TryGetValue(pageNumber, out OverlayPage? page))
            {
                create = true;
                ImageId? selected = overlay.View is { } view ? ResolveAt(view, pageNumber) : CurrentImageUnderLatch(pageNumber);
                if (selected is null)
                {
                    _noSource++;
                    return new EditResult(null, PinFailureKind.NoSource, $"Page {pageNumber} has no image in the locker's view.");
                }
                baseImage = selected.Value;
                if (!replacesPage)
                {
                    if (overlay.View is null)
                    {
                        copyFromCurrentPage = true;
                    }
                    else
                    {
                        copyFrom = baseImage;
                    }
                }
            }
            else
            {
                create = false;
                baseImage = page.Base;
                omitWholePageSeen = isWholePageFootprint && page.WholePageAnchorIndex >= 0;
                pushScopeBefore = overlay.Depth > 0 && (page.Befores.Count == 0 || page.Befores[^1].Scope != overlay.Depth);
                if (pushScopeBefore)
                {
                    // Defer ScopeBefore/ScopePages/Seal mutation until after Pin/ReserveWithPressure/AcceptDelta and
                    // final state checks succeed so a failed edit leaves the overlay and parent image unchanged
                    // (II-03 §5.1). Skipping in-place lease forces a copy; holding a read-only IoReferences lease when
                    // resident avoids prematurely sealing MutablePrivate via Pin(from).
                    scopeDepth = overlay.Depth;
                    copySourceLease = TryLease(page.Current);
                    if (copySourceLease is not null)
                    {
                        copySourceLeasedImage = page.Current;
                        copyFrom = null;
                    }
                    else
                    {
                        copyFrom = page.Current;
                    }
                }
                else
                {
                    lease = TryLease(page.Current);
                    if (lease is not null)
                    {
                        leasedImage = page.Current;
                    }
                    copyFrom = lease is null ? page.Current : null;
                }
            }
        }

        if (lease is { } inPlace)
        {
            int length = inPlace.Length;
            byte[]? scratch = null;
            byte[]? seenInPlace;
            bool leaseReturned = false;
            try
            {
                scratch = ArrayPool<byte>.Shared.Rent(length);
                Span<byte> scratchSpan = scratch.AsSpan(0, length);
                inPlace.Span.CopyTo(scratchSpan);
                seenInPlace = AcceptDelta(pageNumber, scratchSpan, delta, footprint, omitWholePageSeen);
                lock (_latch)
                {
                    ReturnLease(leasedImage);
                    leaseReturned = true;
                    if (_closed)
                    {
                        return new EditResult(null, PinFailureKind.SessionClosed);
                    }
                    if (overlay.Disposed)
                    {
                        ObjectDisposedException.ThrowIf(true, overlay);
                    }
                    if (overlay.Publishing || overlay.PublicationEpoch != publicationEpoch)
                    {
                        throw new InvalidOperationException("The overlay is in a publication attempt.");
                    }
                    // Commit mutated bytes into the live MutablePrivate frame only after all state guards pass
                    // under _latch so a rejected concurrent edit never mutates the frame without updating Deltas.
                    scratchSpan.CopyTo(inPlace.Span);
                    OverlayPage page = overlay.Pages[pageNumber];
                    RecordOverlayDelta(page, delta, seenInPlace, preservesMapLocators, replacesPage, isCompactable, isWholePageFootprint);
                    overlay.AdvanceMutationGeneration();
                    return new EditResult(page.Current, null);
                }
            }
            catch
            {
                if (!leaseReturned)
                {
                    lock (_latch)
                    {
                        ReturnLease(leasedImage);
                    }
                }
                throw;
            }
            finally
            {
                if (scratch is not null)
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                }
            }
        }

        // Copy the complete visible image into owned private backing, so unknown bytes survive (II-03 §5.1).
        PagePin? source = null;
        int? slot;
        try
        {
            if (copyFromCurrentPage)
            {
                PinResult pinned = Pin(pageNumber);
                if (!pinned.Succeeded)
                {
                    return new EditResult(null, pinned.Failure, pinned.Detail);
                }
                source = pinned.Pin;
                baseImage = source!.Image;
            }
            else if (copyFrom is { } from)
            {
                PinResult pinned = Pin(from);
                if (!pinned.Succeeded)
                {
                    return new EditResult(null, pinned.Failure, pinned.Detail);
                }
                source = pinned.Pin;
            }
            slot = ReserveWithPressure(out string? failure);
            if (slot is null)
            {
                source?.Dispose();
                return new EditResult(null, PinFailureKind.NoFrame, failure);
            }
            Span<byte> outputCopy = _slots[slot.Value].Backing.Span;
            if (copySourceLease is { } leasedSource)
            {
                leasedSource.Span.CopyTo(outputCopy);
            }
            else if (source is not null)
            {
                source.Bytes.CopyTo(outputCopy);
                source.Dispose();
                source = null;
            }
            else
            {
                outputCopy.Clear();
            }
        }
        finally
        {
            source?.Dispose();
            if (copySourceLease is not null)
            {
                lock (_latch)
                {
                    ReturnLease(copySourceLeasedImage);
                }
                copySourceLease = null;
            }
        }
        Span<byte> output = _slots[slot.Value].Backing.Span;
        byte[]? seen;
        try
        {
            seen = AcceptDelta(pageNumber, output, delta, footprint, omitWholePageSeen);
        }
        catch
        {
            lock (_latch)
            {
                Unreserve(slot.Value);
            }
            throw;
        }
        lock (_latch)
        {
            if (_closed)
            {
                Unreserve(slot.Value);
                return new EditResult(null, PinFailureKind.SessionClosed);
            }
            if (overlay.Disposed)
            {
                Unreserve(slot.Value);
                ObjectDisposedException.ThrowIf(true, overlay);
            }
            if (overlay.Publishing || overlay.PublicationEpoch != publicationEpoch)
            {
                Unreserve(slot.Value);
                throw new InvalidOperationException("The overlay is in a publication attempt.");
            }
            ImageId revision = BindPrivate(slot.Value, baseImage.Page, overlay.Locker);
            if (create)
            {
                var page = new OverlayPage(baseImage, revision);
                if (overlay.Depth > 0)
                {
                    page.Befores.Add(new ScopeBefore(overlay.Depth, null, 0, 0, -1));
                    overlay.RecordScopePage(overlay.Depth, pageNumber);
                }
                RecordOverlayDelta(page, delta, seen, preservesMapLocators, replacesPage, isCompactable, isWholePageFootprint);
                overlay.Pages[pageNumber] = page;
                if (overlay.MaxPagePlusOneValid && pageNumber + 1UL > overlay.MaxPagePlusOneCache)
                {
                    overlay.MaxPagePlusOneCache = pageNumber + 1UL;
                }
                overlay.AdvanceMutationGeneration();
            }
            else
            {
                OverlayPage page = overlay.Pages[pageNumber];
                if (pushScopeBefore)
                {
                    // Commit the scope-before restore point atomically with the new revision (II-03 §5.1):
                    // page.Current transfers its existing owner to ScopeBefore and is sealed only now.
                    page.Befores.Add(new ScopeBefore(scopeDepth, page.Current, page.Deltas.Count, page.StructuralDeltaCount, page.WholePageAnchorIndex));
                    overlay.RecordScopePage(scopeDepth, pageNumber);
                    Seal(page.Current);
                }
                else
                {
                    ReleaseOwner(page.Current);
                }
                page.Current = revision;
                RecordOverlayDelta(page, delta, seen, preservesMapLocators, replacesPage, isCompactable, isWholePageFootprint);
                overlay.AdvanceMutationGeneration();
            }
            return new EditResult(revision, null);
        }
    }

    private static void RecordOverlayDelta(
        OverlayPage page,
        IPageDelta delta,
        byte[]? seen,
        bool preservesMapLocators,
        bool replacesPage,
        bool isCompactable,
        bool isWholePageFootprint)
    {
        int index = page.Deltas.Count;
        page.Deltas.Add((delta, seen));
        if (!preservesMapLocators)
        {
            page.StructuralDeltaCount++;
        }
        if (replacesPage || !isCompactable)
        {
            page.WholePageAnchorIndex = -1;
        }
        else if (isWholePageFootprint
            && page.WholePageAnchorIndex < 0
            && seen is not null
            && !ReferenceEquals(seen, OverlayPage.DerivedWholePageSeen))
        {
            page.WholePageAnchorIndex = index;
        }
    }

    internal PinResult PinThroughOverlay(PrivateOverlay overlay, ulong pageNumber, AdmissionClass admission, CancellationToken cancellation)
    {
        ImageId? target;
        lock (_latch)
        {
            ObjectDisposedException.ThrowIf(overlay.Disposed, overlay);
            if (overlay.Pages.TryGetValue(pageNumber, out OverlayPage? page))
            {
                Seal(page.Current);
                target = page.Current;
            }
            else if (overlay.View is { } view)
            {
                target = ResolveAt(view, pageNumber);
                if (target is null)
                {
                    _noSource++;
                    return new PinResult(null, PinFailureKind.NoSource, $"Page {pageNumber} has no image in the locker's view.");
                }
            }
            else
            {
                target = null;
            }
        }
        return target is { } image ? Pin(image, admission, cancellation) : Pin(pageNumber, admission, cancellation);
    }

    internal PinLeaseResult PinLeaseThroughOverlay(PrivateOverlay overlay, ulong pageNumber, AdmissionClass admission, CancellationToken cancellation)
    {
        ImageId? target;
        lock (_latch)
        {
            ObjectDisposedException.ThrowIf(overlay.Disposed, overlay);
            if (overlay.Pages.TryGetValue(pageNumber, out OverlayPage? page))
            {
                Seal(page.Current);
                target = page.Current;
            }
            else if (overlay.View is { } view)
            {
                target = ResolveAt(view, pageNumber);
                if (target is null)
                {
                    _noSource++;
                    return new PinLeaseResult(PinFailureKind.NoSource, $"Page {pageNumber} has no image in the locker's view.");
                }
            }
            else
            {
                target = null;
            }
        }
        return target is { } image ? PinLease(image, admission, cancellation) : PinLease(pageNumber, admission, cancellation);
    }

    internal int BeginOverlayScope(PrivateOverlay overlay)
    {
        lock (_latch)
        {
            ThrowIfUnusable(overlay);
            int depth = ++overlay.Depth;
            if (overlay.ScopePages.Count < depth)
            {
                overlay.ScopePages.Add([]);
            }
            return depth;
        }
    }

    internal void EndOverlayScope(PrivateOverlay overlay, bool commit)
    {
        lock (_latch)
        {
            ThrowIfUnusable(overlay);
            if (overlay.Depth == 0)
            {
                throw new InvalidOperationException("No nested scope is open; the transaction scope ends by publication or Rollback.");
            }
            if (commit)
            {
                CommitScopeUnderLatch(overlay);
            }
            else
            {
                RollbackScopeUnderLatch(overlay);
            }
        }
    }

    internal void RollbackOverlay(PrivateOverlay overlay)
    {
        lock (_latch)
        {
            ThrowIfUnusable(overlay);
            DiscardOverlayUnderLatch(overlay);
        }
    }

    internal bool DiscardOverlayPage(PrivateOverlay overlay, ulong pageNumber)
    {
        lock (_latch)
        {
            ThrowIfUnusable(overlay);
            if (!overlay.Pages.Remove(pageNumber, out OverlayPage? page))
            {
                return false;
            }
            ReleaseOwner(page.Current);
            foreach (ScopeBefore before in page.Befores)
            {
                if (before.Before is { } owner)
                {
                    ReleaseOwner(owner);
                }
            }
            foreach (List<ulong> scopePages in overlay.ScopePages)
            {
                scopePages.Remove(pageNumber);
            }
            if (overlay.MaxPagePlusOneValid && pageNumber + 1UL == overlay.MaxPagePlusOneCache)
            {
                overlay.MaxPagePlusOneValid = false;
            }
            overlay.AdvanceMutationGeneration();
            return true;
        }
    }

    internal void DisposeOverlay(PrivateOverlay overlay)
    {
        lock (_latch)
        {
            if (overlay.Disposed)
            {
                return;
            }
            if (overlay.Publishing)
            {
                throw new InvalidOperationException("The overlay is in a publication attempt.");
            }
            DiscardOverlayUnderLatch(overlay);
            overlay.Disposed = true;
            if (!_overlays.Remove(overlay))
            {
                _transientOverlays.Remove(overlay);
            }
        }
    }

    private void DiscardOverlayUnderLatch(PrivateOverlay overlay)
    {
        while (overlay.Depth > 0)
        {
            RollbackScopeUnderLatch(overlay);
        }
        foreach (OverlayPage page in overlay.Pages.Values)
        {
            ReleaseOwner(page.Current);
        }
        if (overlay.Pages.Count > 0)
        {
            overlay.Pages.Clear();
            overlay.AdvanceMutationGeneration();
        }
        overlay.MaxPagePlusOneCache = 0;
        overlay.MaxPagePlusOneValid = true;
        overlay.CachedSnapshot = default;
        overlay.CachedSnapshotGeneration = ulong.MaxValue;
    }

    /// <summary>Remove the innermost scope (II-03 §5.1): its deltas go, its pages return to their scope-before revision.</summary>
    private void RollbackScopeUnderLatch(PrivateOverlay overlay)
    {
        int scope = overlay.Depth;
        List<ulong> touched = overlay.ScopePages[scope - 1];
        for (int i = 0; i < touched.Count; i++)
        {
            ulong pageNumber = touched[i];
            OverlayPage page = overlay.Pages[pageNumber];
            int last = page.Befores.Count - 1;
            Debug.Assert(last >= 0 && page.Befores[last].Scope == scope);
            ScopeBefore entry = page.Befores[last];
            page.Befores.RemoveAt(last);
            ReleaseOwner(page.Current);
            if (entry.Before is { } restored)
            {
                int added = page.Deltas.Count - entry.DeltaStart;
                if (added > 0)
                {
                    page.Deltas.RemoveRange(entry.DeltaStart, added);
                }
                page.StructuralDeltaCount = entry.StructuralDeltaStart;
                page.WholePageAnchorIndex = entry.WholePageAnchorStart;
                page.Current = restored; // the scope-before owner becomes the current-revision owner
            }
            else
            {
                overlay.Pages.Remove(pageNumber);
                if (overlay.MaxPagePlusOneValid && pageNumber + 1UL == overlay.MaxPagePlusOneCache)
                {
                    overlay.MaxPagePlusOneValid = false;
                }
            }
        }
        if (touched.Count > 0)
        {
            overlay.AdvanceMutationGeneration();
        }
        touched.Clear();
        overlay.Depth--;
    }

    /// <summary>Merge the innermost scope into its parent: deltas stay in place; a before image the parent needs is kept.</summary>
    private void CommitScopeUnderLatch(PrivateOverlay overlay)
    {
        int scope = overlay.Depth;
        int parent = scope - 1;
        List<ulong> touched = overlay.ScopePages[scope - 1];
        List<ulong>? parentTouched = parent > 0 ? overlay.ScopePages[parent - 1] : null;
        for (int i = 0; i < touched.Count; i++)
        {
            ulong pageNumber = touched[i];
            OverlayPage page = overlay.Pages[pageNumber];
            int last = page.Befores.Count - 1;
            Debug.Assert(last >= 0 && page.Befores[last].Scope == scope);
            ScopeBefore entry = page.Befores[last];
            if (parent == 0 || (last > 0 && page.Befores[last - 1].Scope == parent))
            {
                page.Befores.RemoveAt(last);
                if (entry.Before is { } dropped)
                {
                    ReleaseOwner(dropped);
                }
            }
            else
            {
                page.Befores[last] = entry with { Scope = parent };
                parentTouched!.Add(pageNumber);
            }
        }
        touched.Clear();
        overlay.Depth--;
    }

    private void ThrowIfUnusable(PrivateOverlay overlay)
    {
        ObjectDisposedException.ThrowIf(overlay.Disposed, overlay);
        ObjectDisposedException.ThrowIf(_closed, this);
        if (overlay.Publishing)
        {
            throw new InvalidOperationException("The overlay is in a publication attempt.");
        }
    }

    /// <summary>Accept a delta: keep the footprint's bytes as the delta sees them (or sentinel when derived from a prior whole-page anchor), then apply it (II-09 §23).</summary>
    private byte[]? AcceptDelta(ulong pageNumber, Span<byte> stored, IPageDelta delta, DeltaFootprint footprint, bool omitWholePageSeen)
    {
        if (omitWholePageSeen)
        {
            ApplyDeltaWithFootprint(pageNumber, stored, delta, footprint, captureSeen: false, out _);
            return OverlayPage.DerivedWholePageSeen;
        }
        ApplyDeltaWithFootprint(pageNumber, stored, delta, footprint, captureSeen: !footprint.IsNone, out byte[]? seen);
        return seen;
    }

    private void ApplyDeltaWithFootprint(ulong pageNumber, Span<byte> stored, IPageDelta delta, DeltaFootprint footprint, bool captureSeen, out byte[]? seen)
    {
        seen = null;
        if (!Codec.Transforms(pageNumber))
        {
            if (captureSeen)
            {
                seen = stored.Slice(footprint.Offset, footprint.LengthIn(stored.Length)).ToArray();
            }
            delta.Apply(stored);
            return;
        }
        byte[] rented = ArrayPool<byte>.Shared.Rent(PageSize);
        try
        {
            Span<byte> decoded = rented.AsSpan(0, PageSize);
            Codec.Decode(pageNumber, stored, decoded);
            if (captureSeen)
            {
                seen = decoded.Slice(footprint.Offset, footprint.LengthIn(decoded.Length)).ToArray();
            }
            delta.Apply(decoded);
            Codec.Encode(pageNumber, decoded, stored);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Apply a decoded-domain delta to a stored-domain frame: decode into owned scratch, apply, encode back (T-PAGER-14).
    /// <paramref name="before"/>, when given, sees the decoded page and the delta's footprint first; false leaves the frame
    /// as it was and is returned.
    /// </summary>
    private bool ApplyDelta(ulong pageNumber, Span<byte> stored, IPageDelta delta, FootprintCheck? before = null)
    {
        DeltaFootprint footprint = delta.Footprint;
        if (!Codec.Transforms(pageNumber))
        {
            if (before is not null && !footprint.IsNone && !before(stored, footprint))
            {
                return false;
            }
            delta.Apply(stored);
            return true;
        }
        byte[] rented = ArrayPool<byte>.Shared.Rent(PageSize);
        try
        {
            Span<byte> decoded = rented.AsSpan(0, PageSize);
            Codec.Decode(pageNumber, stored, decoded);
            if (before is not null && !footprint.IsNone && !before(decoded, footprint))
            {
                return false;
            }
            delta.Apply(decoded);
            Codec.Encode(pageNumber, decoded, stored);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private delegate bool FootprintCheck(Span<byte> decoded, DeltaFootprint footprint);

    /// <summary>Bind a reserved, filled frame as a new private revision owned by its overlay. Under the latch.</summary>
    private ImageId BindPrivate(int slot, PageObject page, LockerId locker)
    {
        FrameSlot frame = _slots[slot];
        _reserved--;
        var id = new ImageId(page, ++_nextImageSerial);
        ImageRecord record = RentImageRecord(id, ImageSource.ResidentOnly, locker.Value);
        record.Owners = 1;
        record.Ready = new FrameHandle(slot, frame.Generation);
        _directory[id] = record;
        frame.Record = record;
        SetFrameStateAndClass(frame, FrameState.MutablePrivate, AdmissionClass.ReuseCandidate);
        frame.ReferenceBit = true;
        return id;
    }

    /// <summary>
    /// The exclusive mutable lease of a private revision, if mutation is safe: unsealed, resident, unpinned, not in
    /// I/O and owned only as the current revision (II-03 §5.1 uniqueness includes rollback owners). Under the latch.
    /// </summary>
    private Memory<byte>? TryLease(ImageId image)
    {
        if (!_directory.TryGetValue(image, out ImageRecord? record) || record.Ready is not { } ready || record.Owners != 1)
        {
            return null;
        }
        FrameSlot frame = _slots[ready.Slot];
        if (frame.State != FrameState.MutablePrivate || frame.Pins != 0 || frame.IoReferences != 0 || frame.Handoff != 0)
        {
            return null;
        }
        frame.IoReferences++;
        return frame.Backing;
    }

    private void ReturnLease(ImageId image)
    {
        FrameSlot frame = _slots[_directory[image].Ready!.Value.Slot];
        frame.IoReferences--;
        if (frame.IoReferences == 0)
        {
            MarkClockCandidateIfEligible(frame.SlotIndex, frame);
        }
    }

    private void Seal(ImageId image)
    {
        if (_directory.TryGetValue(image, out ImageRecord? record) && record.Ready is { } ready && _slots[ready.Slot].State == FrameState.MutablePrivate)
        {
            SetFrameState(_slots[ready.Slot], FrameState.Immutable);
        }
    }

    private ImageId CurrentImageUnderLatch(ulong pageNumber) => _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
}
