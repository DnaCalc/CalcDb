using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam;

/// <summary>
/// The pages as one reader sees them (II-09 private change sets; II-03 §5.1): two kinds of source over a
/// <see cref="PageCache"/> — either a fixed private overlay (null for the committed images) or a
/// <see cref="TransactionCoordinator"/> whose current overlay for the file is resolved on each read (task hm8k).
/// A Workspace reads its own unpublished rows, keys and maps through its overlay (<c>TransactionCoordinator.OverlayOf</c>;
/// W-05/edit-frames, tasks rf2n, hm8k) while a level has changed the file, and the committed images before the first
/// change and after the level ends. A <see cref="PageCache"/> converts to its committed view.
/// </summary>
public readonly struct PageSource
{
    private readonly object? _overlaySource;

    public PageSource(PageCache cache, PrivateOverlay? overlay = null)
    {
        Cache = cache;
        _overlaySource = overlay;
    }

    public PageSource(PageCache cache, TransactionCoordinator coordinator)
    {
        Cache = cache;
        _overlaySource = coordinator;
    }

    internal PageSource(PageCache cache, IReadOnlyDictionary<ulong, byte[]> workingPages)
    {
        Cache = cache;
        _overlaySource = workingPages;
    }

    public PageCache Cache { get; }

    /// <summary>True when the overlay is resolved on each read from a <see cref="TransactionCoordinator"/> rather than fixed at construction.</summary>
    public bool IsDynamic => _overlaySource is TransactionCoordinator;

    /// <summary>The Workspace transaction coordinator this source resolves dynamic overlays from, or null.</summary>
    internal TransactionCoordinator? Coordinator => _overlaySource as TransactionCoordinator;

    /// <summary>The locker's current overlay whose revisions this source reads, or null for the committed images.</summary>
    public PrivateOverlay? Overlay => _overlaySource is TransactionCoordinator coordinator
        ? coordinator.OverlayOf(Cache)
        : _overlaySource as PrivateOverlay;

    /// <summary>True when backed by an in-flight rebased working-page dictionary rather than cache/overlay pins.</summary>
    internal bool HasWorkingPages => _overlaySource is IReadOnlyDictionary<ulong, byte[]>;

    /// <summary>Try reading an in-flight rebased working page overlaid above <see cref="Cache"/>.</summary>
    internal bool TryGetWorkingPage(ulong page, out byte[]? bytes)
    {
        if (_overlaySource is IReadOnlyDictionary<ulong, byte[]> working && working.TryGetValue(page, out bytes))
        {
            return true;
        }
        bytes = null;
        return false;
    }

    /// <summary>Whether two page sources refer to the same cache and overlay source.</summary>
    public bool SameSource(PageSource other) =>
        ReferenceEquals(Cache, other.Cache) && ReferenceEquals(_overlaySource, other._overlaySource);

    /// <summary>Pin the page as this source sees it.</summary>
    public PinResult Pin(ulong page, AdmissionClass admission = AdmissionClass.ReuseCandidate) =>
        Overlay is { } overlay ? overlay.Pin(page, admission) : Cache.Pin(page, admission);

    /// <summary>Zero-allocation value-type pin for the page as this source sees it (II-03 §3.3, perf-pagepin-struct).</summary>
    public PinLeaseResult PinLease(ulong page, AdmissionClass admission = AdmissionClass.ReuseCandidate) =>
        Overlay is { } overlay ? overlay.PinLease(page, admission) : Cache.PinLease(page, admission);

    /// <summary>
    /// The image a pin of the page gives now: the overlay's private revision, else the current image; null when that is
    /// not known without a pin (an overlay over a registered read view), so a holder pins again.
    /// </summary>
    public ImageId? CurrentImage(ulong page) =>
        Overlay is not { } overlay ? Cache.CurrentImage(page) : CurrentImage(overlay, page);

    /// <summary>The image a pin of the page gives under a specific already-resolved overlay.</summary>
    internal ImageId? CurrentImage(PrivateOverlay overlay, ulong page) =>
        overlay.PrivateImage(page) ?? (overlay.View is null ? Cache.CurrentImage(page) : null);

    /// <summary>A file's committed images.</summary>
    public static implicit operator PageSource(PageCache cache) => new(cache);
}

/// <summary>
/// One page kept pinned for an owner that stays on it (II-03 §3.3; task 6p9q, perf-pagepin-struct), over a
/// <see cref="PageSource"/>: each use revalidates the held image against the page's current overlay and image in the
/// source, so neither a publication, a private revision, nor an overlay appearing or ending (task hm8k) is read
/// through an old pin. Uses a value-type <see cref="PagePinLease"/> so page transitions allocate zero managed bytes.
/// </summary>
internal sealed class SourceHold(PageSource source) : IDisposable
{
    private PageSource _source = source;
    private PagePinLease _lease;
    private ulong _heldPage;
    private PrivateOverlay? _heldOverlay;
    private ulong _validatedSerial;
    private bool _hasValidatedSerial;
    private long _generation = 1;

    public PageSource Source => _source;

    /// <summary>Increments whenever the held lease is replaced or released so a borrower can detect invalidation.</summary>
    public long Generation => _generation;

    /// <summary>Rebind this hold to a new page source, releasing any held lease.</summary>
    public void Rebind(PageSource source)
    {
        if (!_source.SameSource(source))
        {
            Release();
            _source = source;
        }
    }

    /// <summary>
    /// Borrow the already-pinned image bytes of <paramref name="page"/> if this hold currently keeps its latest image
    /// pinned (zero allocations, zero extra cache pin). The caller checks <see cref="Generation"/> before reusing them.
    /// </summary>
    public bool TryGetHeld(ulong page, out ReadOnlyMemory<byte> bytes, out long generation)
    {
        PrivateOverlay? overlay = _source.Overlay;
        if (overlay is null)
        {
            if (_lease.IsHeld && _heldOverlay is null && _heldPage == page)
            {
                ulong serialBefore = _source.Cache.PublishedSerial;
                if (_hasValidatedSerial && serialBefore == _validatedSerial)
                {
                    bytes = _lease.Memory;
                    generation = _generation;
                    return true;
                }
                if (_lease.Image == _source.Cache.CurrentImage(page))
                {
                    _validatedSerial = serialBefore;
                    _hasValidatedSerial = true;
                    bytes = _lease.Memory;
                    generation = _generation;
                    return true;
                }
            }
            bytes = default;
            generation = 0;
            return false;
        }
        if (_lease.IsHeld && ReferenceEquals(overlay, _heldOverlay) && _heldPage == page && _source.CurrentImage(overlay, page) is { } current && _lease.Image == current)
        {
            bytes = _lease.Memory;
            generation = _generation;
            return true;
        }
        bytes = default;
        generation = 0;
        return false;
    }

    /// <summary>
    /// The page as the source shows it, held by this hold's zero-allocation <see cref="PagePinLease"/>; returns false
    /// with the failure reason and nothing held on failure.
    /// </summary>
    public bool TryGetBytes(
        ulong page,
        out ReadOnlyMemory<byte> bytes,
        out PinFailureKind? failure,
        out string? detail,
        AdmissionClass admission = AdmissionClass.ReuseCandidate)
    {
        PrivateOverlay? overlay = _source.Overlay;
        if (overlay is null)
        {
            ulong serialBefore = _source.Cache.PublishedSerial;
            if (_lease.IsHeld && _heldOverlay is null && _heldPage == page)
            {
                if (_hasValidatedSerial && serialBefore == _validatedSerial)
                {
                    bytes = _lease.Memory;
                    failure = null;
                    detail = null;
                    return true;
                }
                if (_lease.Image == _source.Cache.CurrentImage(page))
                {
                    _validatedSerial = serialBefore;
                    _hasValidatedSerial = true;
                    bytes = _lease.Memory;
                    failure = null;
                    detail = null;
                    return true;
                }
            }
            Release();
            PinLeaseResult pinned = _source.Cache.PinLease(page, admission);
            if (!pinned.Succeeded)
            {
                bytes = default;
                failure = pinned.Failure;
                detail = pinned.Detail;
                return false;
            }
            _lease = pinned.TakeLease();
            _heldPage = page;
            _heldOverlay = null;
            _validatedSerial = serialBefore;
            _hasValidatedSerial = true;
            _generation++;
            bytes = _lease.Memory;
            failure = null;
            detail = null;
            return true;
        }
        if (_lease.IsHeld && ReferenceEquals(overlay, _heldOverlay) && _heldPage == page && _source.CurrentImage(overlay, page) is { } overlayCurrent && _lease.Image == overlayCurrent)
        {
            bytes = _lease.Memory;
            failure = null;
            detail = null;
            return true;
        }
        Release();
        PinLeaseResult overlayPinned = overlay.PinLease(page, admission);
        if (!overlayPinned.Succeeded)
        {
            bytes = default;
            failure = overlayPinned.Failure;
            detail = overlayPinned.Detail;
            return false;
        }
        _lease = overlayPinned.TakeLease();
        _heldPage = page;
        _heldOverlay = overlay;
        _hasValidatedSerial = false;
        _validatedSerial = 0;
        _generation++;
        bytes = _lease.Memory;
        failure = null;
        detail = null;
        return true;
    }

    public void Release()
    {
        if (_lease.IsHeld)
        {
            _generation++;
            _lease.Dispose();
        }
        _heldPage = 0;
        _heldOverlay = null;
        _validatedSerial = 0;
        _hasValidatedSerial = false;
    }

    public void Dispose() => Release();
}
