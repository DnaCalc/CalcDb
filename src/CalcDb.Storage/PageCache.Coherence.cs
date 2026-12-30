using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CalcDb.Storage;

public enum ViewFailureKind
{
    /// <summary>This caller's cancellation while waiting for a ViewAdmissionHold; only this waiter is removed.</summary>
    Cancelled,

    SessionClosed,

    /// <summary>The caller is the attempt holding the admission hold: waiting would wait for itself (II-09 §12).</summary>
    SelfWait,

    /// <summary>A publication's outcome is uncertain: admission stays restricted until its resolution owner settles it.</summary>
    Restricted,
}

/// <summary>A registered view, or why there is none.</summary>
public readonly record struct ViewResult(ReadView? View, ViewFailureKind? Failure, string? Detail = null)
{
    public bool Succeeded => View is not null;
}

/// <summary>
/// A registered read view (II-03 §3.1, II-09 §§10–12): it selects the committed bindings of one publication serial,
/// and the cache keeps every image it can still resolve, whether or not it ever pinned the page (T-PAGER-18). Which
/// cursor or operation retains which view is the caller's policy (R-CURSOR-1, R-TXN-1); the cache invents none.
/// </summary>
public sealed class ReadView : IDisposable
{
    private readonly PageCache _cache;

    internal ReadView(PageCache cache, ulong serial)
    {
        _cache = cache;
        Serial = serial;
    }

    /// <summary>The publication serial whose bindings this view selects.</summary>
    public ulong Serial { get; }

    internal bool Released { get; set; }

    /// <summary>The image this view selects for <paramref name="pageNumber"/>; null only if its history was lost (a coherence failure).</summary>
    public ImageId? Resolve(ulong pageNumber) => _cache.ResolveView(this, pageNumber);

    public PinResult Pin(ulong pageNumber, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default) =>
        Resolve(pageNumber) is { } image
            ? _cache.Pin(image, admission, cancellation)
            : new PinResult(null, PinFailureKind.NoSource, $"View {Serial} has no image of page {pageNumber}.");

    /// <summary>Zero-allocation value-type pin for the image this view selects (II-03 §3.1, perf-pagepin-struct).</summary>
    public PinLeaseResult PinLease(ulong pageNumber, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default) =>
        Resolve(pageNumber) is { } image
            ? _cache.PinLease(image, admission, cancellation)
            : new PinLeaseResult(PinFailureKind.NoSource, $"View {Serial} has no image of page {pageNumber}.");

    /// <summary>Extend this registered view to another owner (a clone or child, T-LOCK-21); allowed while fresh admission is held.</summary>
    public ReadView Clone() => _cache.CloneView(this);

    public void Dispose() => _cache.ReleaseView(this);
}

/// <summary>
/// A page and byte span transferred twice per publication — once before the unit's other existing pages (after any
/// appended pages) and once after them — when that page is part of the publication (R-CRASH-1 CRASH-ORDER; the cache
/// stays format-agnostic and takes the coordinates from the caller).
/// </summary>
public readonly record struct PageBracket(ulong PageNumber, PageSpan Span);

/// <summary>
/// How a publication writes its final images (W-03/native-program-executor): the program policy, the page roles the
/// caller knows (the cache knows none), an optional page-span bracket, and the cancellation classifier and request the
/// executor observes at its checkpoints.
/// </summary>
public sealed record PublicationOptions
{
    public static PublicationOptions Default { get; } = new();

    public ProgramPolicy Policy { get; init; } = ProgramPolicy.CrashOrderData;

    public IReadOnlyDictionary<ulong, PageRole>? Roles { get; init; }

    public PageBracket? Bracket { get; init; }

    public CancellationClassifier? Classify { get; init; }

    public CancellationToken Cancellation { get; init; }

    /// <summary>Preserve existing pages' before-images before overwrite even without a registered ReadView so live rollback can compile (II-08 §16).</summary>
    public bool RetainBeforeImages { get; init; }
}

public enum PublicationStep
{
    InputsRetained,
    AdmissionHeld,
    Selected,
    Prepared,
    Frozen,
    Drained,
    Preserved,
    Detached,
    Written,
    Published,

    /// <summary>Settled before any native effect: bindings, sources and the overlay are as they were (T-LOCK-24).</summary>
    Abandoned,

    /// <summary>
    /// The program stopped after a native effect (a known failure, an uncertain effect or a hand-off): the attempt keeps
    /// the gate and restricted admission as resolution owner, with its program, receipts and exact page outcomes.
    /// </summary>
    NeedsResolution,

    /// <summary>A compiled live rollback completed cleanly after <see cref="NeedsResolution"/> and lifted the restriction (T-TXN-31).</summary>
    RolledBack,
}

/// <summary>A publication step's outcome; <see cref="Conflict"/> names a revalidation refusal of the rebase (settled before any effect).</summary>
public readonly record struct PublicationOutcome(bool Succeeded, string? Failure = null, RebaseConflict? Conflict = null)
{
    public static PublicationOutcome Ok { get; } = new(true);
}

public readonly record struct PublicationStart(PublicationAttempt? Attempt, string? Failure)
{
    public bool Succeeded => Attempt is not null;
}

/// <summary>
/// One publication of a locker's overlay (II-03 §4.2 F-21; II-09 §§12, 23). It owns the per-file publication gate from
/// its start. Its steps run in order: retain the latest committed inputs; claim the ViewAdmissionHold; select the
/// registered obligations and reserve preservation and final-image capacity; rebuild each final image from the latest
/// committed base and the overlay's retained deltas; freeze, drain, preserve and detach the old native sources; write
/// through the effect seam; publish every binding together. A test may run the steps one by one to inject events
/// between them; <see cref="Run"/> runs the rest.
/// </summary>
public sealed class PublicationAttempt : IDisposable
{
    private readonly PageCache _cache;

    internal PublicationAttempt(PageCache cache, PrivateOverlay overlay, List<AttemptPage> pages)
    {
        _cache = cache;
        Overlay = overlay;
        Pages = pages;
    }

    public PrivateOverlay Overlay { get; }

    public PublicationStep Step { get; internal set; }

    public string? Failure { get; internal set; }

    /// <summary>The pages this attempt publishes, in deterministic order.</summary>
    public IEnumerable<ulong> PageNumbers => Pages.Select(p => p.PageNumber);

    internal List<AttemptPage> Pages { get; }

    internal bool SpillBacked { get; set; }

    internal bool RetainBeforeImages { get; set; }

    internal ulong? TargetFileExtentPages { get; set; }

    internal bool ContinuationTaken { get; set; }

    internal bool RollbackInFlight { get; set; }

    public bool CloseHandedOff { get; set; }

    internal ManualResetEventSlim AdmissionReleased { get; } = new(false);

    /// <summary>
    /// Pre-reserved queue of obsolete owners drained on successful publication after ViewAdmissionHold, gate, and
    /// latches are released (II-08 §19, T-TXN-36, T-LOCK-65).
    /// </summary>
    public DeferredReleaseQueue DeferredReleases { get; } = new();

    /// <summary>The native program the write step compiled and ran, with its receipts (null before the write step).</summary>
    public NativeProgram? Program { get; internal set; }

    /// <summary>The executor's outcome, including a handed-off continuation.</summary>
    public NativeOutcome? Outcome { get; internal set; }

    /// <summary>The exact native outcome of each page after a stopped program (II-03 §6.2); empty until then.</summary>
    public IReadOnlyList<PageEffectOutcome> PageOutcomes { get; internal set; } = [];

    /// <summary>The latest compiled live rollback program run for this attempt, if any (T-TXN-31).</summary>
    public NativeProgram? LatestRollbackProgram { get; internal set; }

    public NativeOutcome? LatestRollbackOutcome { get; internal set; }

    public IReadOnlyList<PageEffectOutcome> RollbackPageOutcomes { get; internal set; } = [];

    internal List<NativeProgram> RollbackHistory { get; } = [];

    public PublicationOutcome ClaimAdmission() => _cache.ClaimAdmission(this);

    public PublicationOutcome SelectAndReserve() => _cache.SelectAndReserve(this);

    public PublicationOutcome Prepare() => _cache.Prepare(this);

    public PublicationOutcome Freeze() => _cache.Freeze(this);

    public PublicationOutcome Drain(CancellationToken cancellation = default) => _cache.Drain(this, cancellation);

    public PublicationOutcome Preserve() => _cache.Preserve(this);

    public PublicationOutcome Detach() => _cache.Detach(this);

    /// <summary>Compile the final images into a native program under the options' policy and run it on <paramref name="file"/>.</summary>
    public PublicationOutcome Write(IPositionedFile file, PublicationOptions? options = null) => _cache.WriteEffects(this, file, options ?? PublicationOptions.Default);

    public PublicationOutcome Publish() => _cache.PublishBindings(this);

    public PublicationOutcome Publish(ICollection<Exception>? secondaryErrors) => _cache.PublishBindings(this, secondaryErrors);

    /// <summary>Run preparation steps up to <see cref="PublicationStep.Detached"/> without submitting any native write.</summary>
    public PublicationOutcome PrepareToDetached(bool retainBeforeImages = false, CancellationToken cancellation = default)
    {
        if (retainBeforeImages)
        {
            RetainBeforeImages = true;
        }
        PublicationOutcome outcome = PublicationOutcome.Ok;
        while (outcome.Succeeded && Step < PublicationStep.Detached)
        {
            outcome = Step switch
            {
                PublicationStep.InputsRetained => ClaimAdmission(),
                PublicationStep.AdmissionHeld => SelectAndReserve(),
                PublicationStep.Selected => Prepare(),
                PublicationStep.Prepared => Freeze(),
                PublicationStep.Frozen => Drain(cancellation),
                PublicationStep.Drained => Preserve(),
                _ => Detach(),
            };
        }
        return outcome;
    }

    /// <summary>Run every remaining step.</summary>
    public PublicationOutcome Run(IPositionedFile file, PublicationOptions? options = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        options ??= PublicationOptions.Default;
        if (options.RetainBeforeImages)
        {
            RetainBeforeImages = true;
        }
        if (RetainBeforeImages && TargetFileExtentPages is null)
        {
            try
            {
                TargetFileExtentPages = file.GetExtent() / (ulong)_cache.PageSize;
            }
            catch (IOException)
            {
            }
        }
        using CancellationTokenSource? linkedDrainCts = cancellation.CanBeCanceled
            && options.Cancellation.CanBeCanceled
            && cancellation != options.Cancellation
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellation, options.Cancellation)
            : null;
        CancellationToken drainCancellation = linkedDrainCts?.Token
            ?? (cancellation.CanBeCanceled ? cancellation : options.Cancellation);
        PublicationOutcome outcome = PublicationOutcome.Ok;
        while (outcome.Succeeded && Step < PublicationStep.Published)
        {
            outcome = Step switch
            {
                PublicationStep.InputsRetained => ClaimAdmission(),
                PublicationStep.AdmissionHeld => SelectAndReserve(),
                PublicationStep.Selected => Prepare(),
                PublicationStep.Prepared => Freeze(),
                PublicationStep.Frozen => Drain(drainCancellation),
                PublicationStep.Drained => Preserve(),
                PublicationStep.Preserved => Detach(),
                PublicationStep.Detached => Write(file, options),
                _ => Publish(),
            };
        }
        return outcome;
    }

    /// <summary>Abandon the attempt if no native source was detached yet; after a native effect it stays the resolution owner.</summary>
    public void Dispose() => _cache.DisposeAttempt(this);
}

/// <summary>One page of a publication attempt.</summary>
internal sealed class AttemptPage(ulong pageNumber, bool needsBase)
{
    public ulong PageNumber { get; } = pageNumber;

    /// <summary>The rebase reads the latest committed page (no delta defines the whole page).</summary>
    public bool NeedsBase { get; } = needsBase;

    /// <summary>The latest committed image when the attempt started: the base of the rebase and the image the overwrite replaces.</summary>
    public ImageId Old { get; set; }

    public PagePin? Input { get; set; }

    /// <summary>A registered view selects <see cref="Old"/>: it must have retained backing before the overwrite.</summary>
    public bool ViewsNeedOld { get; set; }

    /// <summary>The attempt holds a preservation owner on <see cref="Old"/>.</summary>
    public bool OwnsOld { get; set; }

    /// <summary>A frame reserved for a preservation read of <see cref="Old"/>.</summary>
    public int? ReadSlot { get; set; }

    public int? FinalSlot { get; set; }

    /// <summary>A prepared final image owned by the attempt when capacity spills beyond the RAM frame count.</summary>
    public ImageId? FinalImage { get; set; }

    /// <summary>
    /// Stored-byte range <c>[Start, End)</c> that differs from <see cref="Old"/> after <see cref="PageCache.Prepare"/>
    /// (empty when unchanged; <c>[0, PageSize)</c> when the base was not read, e.g. a whole-page delta).
    /// </summary>
    public PageSpan ChangedSpan { get; set; }
}

public sealed partial class PageCache
{
    private readonly SortedList<ulong, int> _viewSerials = [];
    private readonly HashSet<ulong> _historyPages = [];
    private int _viewCount;
    private ulong _published;
    private PublicationAttempt? _gate;
    private PublicationAttempt? _hold;
    private string? _restriction;

    /// <summary>
    /// Test-only mutation: register fresh views even while a ViewAdmissionHold is held. T-LOCK-20 requires that the
    /// implementation with the hold omitted fails its check; this switch is how the test shows the hold is load-bearing.
    /// </summary>
    internal bool OmitViewAdmissionHoldForTest { get; set; }

    /// <summary>The latest publication serial: written under the latch, read without it (a holder's cheap staleness check).</summary>
    public ulong PublishedSerial => Environment.Is64BitProcess ? Volatile.Read(ref _published) : Interlocked.Read(ref _published);

    /// <summary>
    /// SelectAndRegisterReadView (II-09 §12): register a view of the published bindings. While a publication holds the
    /// ViewAdmissionHold, a fresh registration waits outside the latch for that exact attempt and then selects the
    /// bindings it published. <paramref name="within"/> names the caller's own attempt, which is refused as a self-wait.
    /// </summary>
    public ViewResult RegisterView(PublicationAttempt? within = null, CancellationToken cancellation = default)
    {
        while (true)
        {
            ManualResetEventSlim released;
            lock (_latch)
            {
                if (_closed || _ordinaryClosed)
                {
                    return new ViewResult(null, ViewFailureKind.SessionClosed);
                }
                if (_restriction is { } restriction)
                {
                    return new ViewResult(null, ViewFailureKind.Restricted, restriction);
                }
                if (_hold is null || OmitViewAdmissionHoldForTest)
                {
                    return new ViewResult(RegisterAt(_published), null);
                }
                if (within is not null && ReferenceEquals(within, _hold))
                {
                    return new ViewResult(null, ViewFailureKind.SelfWait, "The caller's own publication holds fresh view admission.");
                }
                released = _hold.AdmissionReleased;
                _admissionWaits++;
            }
            try
            {
                released.Wait(cancellation);
            }
            catch (OperationCanceledException)
            {
                return new ViewResult(null, ViewFailureKind.Cancelled);
            }
        }
    }

    private ReadView RegisterAt(ulong serial)
    {
        _viewSerials[serial] = _viewSerials.TryGetValue(serial, out int count) ? count + 1 : 1;
        _viewCount++;
        return new ReadView(this, serial);
    }

    internal ReadView CloneView(ReadView view)
    {
        lock (_latch)
        {
            ObjectDisposedException.ThrowIf(view.Released, view);
            return RegisterAt(view.Serial);
        }
    }

    internal void ReleaseView(ReadView view)
    {
        lock (_latch)
        {
            if (view.Released)
            {
                return;
            }
            view.Released = true;
            int count = _viewSerials[view.Serial] - 1;
            if (count == 0)
            {
                _viewSerials.Remove(view.Serial);
            }
            else
            {
                _viewSerials[view.Serial] = count;
            }
            _viewCount--;
            PruneHistory();
        }
    }

    /// <summary>Snapshot of active reader/history retention preventing reclamation, distinct from cache residency (II-09 §34, T-LOCK-60).</summary>
    public readonly record struct CacheRetentionSnapshot(
        int HistoryPages,
        int RetainedHistoryImages,
        long RetainedHistoryBytes,
        int OwnedDistinctImages,
        long OwnedDistinctImageBytes,
        int OwnedResidentFrames,
        int RegisteredViews,
        int VisibleIntervals,
        int PendingLoads,
        int PinnedFrames,
        long ResidentImageBytes,
        long SpillWrites);

    /// <summary>
    /// Measure images currently kept alive by registered views, visible intervals, or active owners separately from
    /// ordinary cache residency in one atomic latch acquisition (II-09 §34, T-LOCK-60).
    /// </summary>
    public CacheRetentionSnapshot CaptureRetentionAccounting()
    {
        lock (_latch)
        {
            int historyImages = 0;
            foreach (ulong pageNumber in _historyPages)
            {
                if (_pages.TryGetValue(pageNumber, out PageEntry? entry) && entry.Versions is { Count: > 1 } versions)
                {
                    historyImages += versions.Count - 1;
                }
            }

            int ownedDistinct = 0;
            foreach (ImageRecord rec in _directory.Values)
            {
                if (rec.Owners > 0)
                {
                    ownedDistinct++;
                }
            }

            int resident = 0;
            int ownedResident = 0;
            int pendingLoads = 0;
            int pinnedFrames = 0;
            for (int i = 0; i < _allocatedSlots; i++)
            {
                FrameSlot s = _slots[i];
                if (s.State is FrameState.Immutable or FrameState.MutablePrivate or FrameState.SpillInFlight)
                {
                    resident++;
                }
                if (s.Pins > 0)
                {
                    pinnedFrames++;
                }
                if (s.State == FrameState.Loading)
                {
                    pendingLoads++;
                }
                else if (s.Record is { Owners: > 0 })
                {
                    ownedResident++;
                }
            }

            return new CacheRetentionSnapshot(
                HistoryPages: _historyPages.Count,
                RetainedHistoryImages: historyImages,
                RetainedHistoryBytes: checked((long)historyImages * PageSize),
                OwnedDistinctImages: ownedDistinct,
                OwnedDistinctImageBytes: checked((long)ownedDistinct * PageSize),
                OwnedResidentFrames: ownedResident,
                RegisteredViews: _viewCount,
                VisibleIntervals: _viewSerials.Count,
                PendingLoads: pendingLoads,
                PinnedFrames: pinnedFrames,
                ResidentImageBytes: checked((long)resident * PageSize),
                SpillWrites: _spillWrites);
        }
    }

    internal ImageId? ResolveView(ReadView view, ulong pageNumber)
    {
        lock (_latch)
        {
            return ResolveAt(view, pageNumber);
        }
    }

    /// <summary>The image the view's serial selects: the latest retained version published at or before it. Under the latch.</summary>
    private ImageId? ResolveAt(ReadView view, ulong pageNumber)
    {
        ObjectDisposedException.ThrowIf(view.Released, view);
        if (IsLostForViewUnderLatch(pageNumber, view.Serial))
        {
            return null;
        }
        if (!_pages.TryGetValue(pageNumber, out PageEntry? entry))
        {
            return DefaultImage(pageNumber);
        }
        if (entry.Versions is null)
        {
            return entry.CurrentFrom <= view.Serial ? entry.Current : null;
        }
        for (int i = entry.Versions.Count - 1; i >= 0; i--)
        {
            if (entry.Versions[i].From <= view.Serial)
            {
                return entry.Versions[i].Image;
            }
        }
        return null;
    }

    /// <summary>Whether a registered view has a serial in [<paramref name="from"/>, <paramref name="toExclusive"/>). Under the latch.</summary>
    private bool AnyView(ulong from, ulong toExclusive)
    {
        foreach (ulong serial in _viewSerials.Keys)
        {
            if (serial >= from && serial < toExclusive)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Release history versions no registered view can still select (II-09 §16). Under the latch.</summary>
    private void PruneHistory()
    {
        foreach (ulong pageNumber in _historyPages.ToList())
        {
            PageEntry entry = _pages[pageNumber];
            List<PageVersion> versions = entry.Versions!;
            for (int i = 0; i < versions.Count - 1; i++)
            {
                if (!AnyNonLostViewUnderLatch(pageNumber, versions[i].From, versions[i + 1].From))
                {
                    ReleaseOwner(versions[i].Image);
                    versions.RemoveAt(i);
                    i--;
                }
            }
            if (versions.Count == 1)
            {
                entry.Versions = null;
                _historyPages.Remove(pageNumber);
            }
        }
        PruneExternalInvalidationStateUnderLatch();
    }

    /// <summary>For a current-view pin that found no source: wait for the publication that holds the page, if one does.</summary>
    private bool WaitForPublication(ulong pageNumber, CancellationToken cancellation)
    {
        ManualResetEventSlim released;
        lock (_latch)
        {
            if (_restriction is not null || !_pages.TryGetValue(pageNumber, out PageEntry? entry) || entry.Publication is not { } attempt)
            {
                return false;
            }
            released = attempt.AdmissionReleased;
            _admissionWaits++;
        }
        try
        {
            released.Wait(cancellation);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Start publishing <paramref name="overlay"/>: take the per-file publication gate (one attempt at a time; other
    /// lockers keep their overlays) and retain the latest committed input of each page before any admission hold
    /// (II-09 §12).
    /// </summary>
    public PublicationStart BeginPublication(PrivateOverlay overlay) => BeginPublication(overlay, retainBeforeImages: false);

    public PublicationStart BeginPublication(PrivateOverlay overlay, bool retainBeforeImages)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        PublicationAttempt attempt;
        lock (_latch)
        {
            if (!ReferenceEquals(overlay.Cache, this))
            {
                throw new ArgumentException("The overlay belongs to another cache.", nameof(overlay));
            }
            ThrowIfUnusable(overlay);
            if (_ordinaryClosed)
            {
                return new PublicationStart(null, "Ordinary admission is closed.");
            }
            if (overlay.Depth != 0)
            {
                throw new InvalidOperationException("Nested scopes commit or roll back before the transaction publishes.");
            }
            if (_restriction is { } restriction)
            {
                return new PublicationStart(null, $"Admission is restricted: {restriction}");
            }
            if (_gate is not null)
            {
                return new PublicationStart(null, "Another attempt holds the per-file publication gate.");
            }
            List<AttemptPage> pages = [];
            foreach ((ulong pageNumber, OverlayPage page) in overlay.Pages.OrderBy(p => p.Key))
            {
                pages.Add(new AttemptPage(pageNumber, !page.Deltas.Exists(d => d.Delta.ReplacesPage)) { Old = CurrentImageUnderLatch(pageNumber) });
            }
            attempt = new PublicationAttempt(this, overlay, pages)
            {
                Step = PublicationStep.InputsRetained,
                RetainBeforeImages = retainBeforeImages,
            };
            _gate = attempt;
            overlay.Publishing = true;
            overlay.PublicationEpoch++;
        }
        int needsBaseCount = attempt.Pages.Count(p => p.NeedsBase);
        if (_spill is null || needsBaseCount <= _slots.Length / 2)
        {
            foreach (AttemptPage page in attempt.Pages.Where(p => p.NeedsBase))
            {
                PinResult input = Pin(page.Old);
                if (!input.Succeeded)
                {
                    if (_spill is not null && input.Failure == PinFailureKind.NoFrame)
                    {
                        List<PagePin> pinnedSoFar = [];
                        lock (_latch)
                        {
                            foreach (AttemptPage p in attempt.Pages)
                            {
                                if (p.Input is { } pin)
                                {
                                    pinnedSoFar.Add(pin);
                                    p.Input = null;
                                }
                            }
                        }
                        pinnedSoFar.ForEach(p => p.Dispose());
                        break;
                    }
                    Abandon(attempt, $"The latest committed page {page.PageNumber} could not be read: {input.Failure} {input.Detail}");
                    return new PublicationStart(null, attempt.Failure);
                }
                page.Input = input.Pin;
            }
        }
        return new PublicationStart(attempt, null);
    }

    /// <summary>Publish an overlay through every step (a commit with no injected events).</summary>
    public PublicationOutcome Publish(PrivateOverlay overlay, IPositionedFile file, PublicationOptions? options = null)
    {
        PublicationStart start = BeginPublication(overlay);
        if (start.Attempt is not { } attempt)
        {
            return new PublicationOutcome(false, start.Failure);
        }
        using (attempt)
        {
            return attempt.Run(file, options, options?.Cancellation ?? default);
        }
    }

    internal PublicationOutcome ClaimAdmission(PublicationAttempt attempt)
    {
        lock (_latch)
        {
            Expect(attempt, PublicationStep.InputsRetained);
            // ViewAdmissionHold (II-03 §4.2, II-09 §12): fresh views now wait; registered views and their clones continue.
            _hold = attempt;
            attempt.Step = PublicationStep.AdmissionHeld;
            return PublicationOutcome.Ok;
        }
    }

    /// <summary>Query the backing source/file's committed extent in pages without taking the cache latch (BUG-CRB-080).</summary>
    public bool TryGetSourceExtentPages(out ulong extentPages)
    {
        if (_source.TryGetExtentPages(out extentPages))
        {
            return true;
        }
        if (_source is IPositionedFile positioned)
        {
            try
            {
                extentPages = positioned.GetExtent() / (ulong)PageSize;
                return true;
            }
            catch (IOException)
            {
            }
        }
        extentPages = 0;
        return false;
    }

    private bool TryGetSourceExtentPages(PublicationAttempt attempt, out ulong extentPages)
    {
        if (TryGetSourceExtentPages(out extentPages))
        {
            return true;
        }
        if (attempt.TargetFileExtentPages is { } targetExtentPages)
        {
            extentPages = targetExtentPages;
            return true;
        }
        extentPages = 0;
        return false;
    }

    internal PublicationOutcome SelectAndReserve(PublicationAttempt attempt)
    {
        // BUG-CRB-102: determine existing-page eligibility from the backing source/file extent outside _latch so
        // RetainBeforeImages on WholePage overwrites does not drop preservation when KnownExtentPages == 0.
        bool hasSourceExtent = false;
        ulong sourceExtentPages = 0;
        if (attempt.RetainBeforeImages && attempt.Pages.Exists(static p => !p.NeedsBase))
        {
            hasSourceExtent = TryGetSourceExtentPages(attempt, out sourceExtentPages);
        }

        int needed;
        bool hasUnpinnedBase;
        lock (_latch)
        {
            Expect(attempt, PublicationStep.AdmissionHeld);
            foreach (AttemptPage page in attempt.Pages)
            {
                PageEntry entry = GetOrCreateEntry(page.PageNumber);
                entry.Publication = attempt;
                // The registered obligations: any view at or after the old image's serial selects it, whether or not it
                // ever requested the page (T-PAGER-18, T-LOCK-66).
                bool existingBeforeImage = attempt.RetainBeforeImages
                    && !page.NeedsBase
                    && (hasSourceExtent
                        ? page.PageNumber < sourceExtentPages
                        : (KnownExtentPages > 0
                            ? page.PageNumber < KnownExtentPages
                            : (_directory.TryGetValue(page.Old, out ImageRecord? cachedOld)
                                && (cachedOld.Ready is not null || cachedOld.Source == ImageSource.Spill))));
                page.ViewsNeedOld = AnyView(entry.CurrentFrom, ulong.MaxValue) || existingBeforeImage;
                if (page.ViewsNeedOld)
                {
                    TryOwnResident(page);
                }
            }
            needed = attempt.Pages.Count + attempt.Pages.Count(p => p.ViewsNeedOld && !p.OwnsOld);
            hasUnpinnedBase = attempt.Pages.Exists(static p => p.NeedsBase && p.Input is null);
        }
        // Reserve preservation and final-image capacity before any freeze, so loaders cannot hold every frame while
        // the writer waits for one (II-03 §4.2). When a spill store is present and the unit exceeds RAM capacity (or
        // BeginPublication deferred base pins under tight frame counts), verify at least one working frame is obtainable
        // and spill prepared/preserved images incrementally (II-03 §5.2).
        bool spillBacked = false;
        if (_spill is not null && (needed > _slots.Length || hasUnpinnedBase))
        {
            spillBacked = true;
        }
        else
        {
            List<int> reserved = [];
            for (int i = 0; i < needed; i++)
            {
                if (ReserveWithPressure(out string? failure) is not { } slot)
                {
                    lock (_latch)
                    {
                        reserved.ForEach(Unreserve);
                    }
                    if (_spill is not null && !IsHardReserveFailure(failure))
                    {
                        spillBacked = true;
                        break;
                    }
                    Abandon(attempt, $"Preservation capacity could not be reserved: {failure}");
                    return new PublicationOutcome(false, attempt.Failure);
                }
                reserved.Add(slot);
            }
            if (!spillBacked)
            {
                lock (_latch)
                {
                    int next = 0;
                    foreach (AttemptPage page in attempt.Pages)
                    {
                        page.FinalSlot = reserved[next++];
                        if (page.ViewsNeedOld && !page.OwnsOld)
                        {
                            page.ReadSlot = reserved[next++];
                        }
                    }
                    attempt.Step = PublicationStep.Selected;
                }
                return PublicationOutcome.Ok;
            }
        }

        // Release any pre-pinned base frames before probing spill-backed working capacity so our own Input pins do not
        // starve ReserveWithPressure on tight frame counts; Prepare re-pins each page.Old one at a time before Freeze.
        List<PagePin> prePinnedInputs = [];
        lock (_latch)
        {
            foreach (AttemptPage page in attempt.Pages)
            {
                if (page.Input is { } pin)
                {
                    prePinnedInputs.Add(pin);
                    page.Input = null;
                }
            }
        }
        prePinnedInputs.ForEach(static p => p.Dispose());

        if (needed > 0)
        {
            if (ReserveWithPressure(out string? probeFailure) is not { } probeSlot)
            {
                Abandon(attempt, $"Preservation capacity could not be reserved: {probeFailure}");
                return new PublicationOutcome(false, attempt.Failure);
            }
            lock (_latch)
            {
                Unreserve(probeSlot);
            }
        }
        lock (_latch)
        {
            attempt.SpillBacked = true;
            attempt.Step = PublicationStep.Selected;
        }
        return PublicationOutcome.Ok;
    }

    private static bool IsHardReserveFailure(string? failure) =>
        failure is not null
        && (failure.StartsWith("The session is closed", StringComparison.Ordinal)
            || failure.StartsWith("A retained image could not be spilled", StringComparison.Ordinal));

    /// <summary>Own a resident or spilled old image so eviction cannot take it as a reload promise (T-LOCK-23). Under the latch.</summary>
    private void TryOwnResident(AttemptPage page)
    {
        if (_directory.TryGetValue(page.Old, out ImageRecord? record) && (record.Ready is not null || record.Source == ImageSource.Spill))
        {
            record.Owners++;
            if (record.Source == ImageSource.Native)
            {
                record.Source = ImageSource.ResidentOnly;
            }
            page.OwnsOld = true;
        }
    }

    /// <summary>Rebuild each final image over the latest committed base from the overlay's retained deltas (II-09 §23).</summary>
    internal PublicationOutcome Prepare(PublicationAttempt attempt)
    {
        lock (_latch)
        {
            Expect(attempt, PublicationStep.Selected);
        }
        foreach (AttemptPage page in attempt.Pages)
        {
            int? dynamicSlot = null;
            int slot;
            byte[]? spilledBaseCopy = null;
            if (page.FinalSlot is { } reservedSlot)
            {
                if (page.NeedsBase && page.Input is null)
                {
                    PinResult input = Pin(page.Old);
                    if (!input.Succeeded)
                    {
                        Abandon(attempt, $"The latest committed page {page.PageNumber} could not be read: {input.Failure} {input.Detail}");
                        return new PublicationOutcome(false, attempt.Failure);
                    }
                    page.Input = input.Pin;
                }
                slot = reservedSlot;
            }
            else
            {
                // Spill-backed dynamic slot path: read and unpin page.Old BEFORE ReserveWithPressure so a tight cache
                // (including FrameCount == 1) never deadlocks against its own Input pin or leaks a pin on failure.
                if (page.NeedsBase)
                {
                    PagePin? basePin = page.Input;
                    page.Input = null;
                    if (basePin is null)
                    {
                        PinResult input = Pin(page.Old);
                        if (!input.Succeeded)
                        {
                            Abandon(attempt, $"The latest committed page {page.PageNumber} could not be read: {input.Failure} {input.Detail}");
                            return new PublicationOutcome(false, attempt.Failure);
                        }
                        basePin = input.Pin;
                    }
                    spilledBaseCopy = new byte[PageSize];
                    try
                    {
                        basePin!.Bytes.CopyTo(spilledBaseCopy);
                        if (attempt.RetainBeforeImages && !page.OwnsOld)
                        {
                            lock (_latch)
                            {
                                TryOwnResident(page);
                            }
                        }
                    }
                    finally
                    {
                        basePin!.Dispose();
                    }
                }
                if (ReserveWithPressure(out string? reserveFailure) is not { } allocated)
                {
                    Abandon(attempt, $"Preservation capacity could not be reserved: {reserveFailure}");
                    return new PublicationOutcome(false, attempt.Failure);
                }
                slot = allocated;
                dynamicSlot = allocated;
            }

            // The final frame is reserved and exclusive; the overlay refuses edits while it publishes.
            Span<byte> final = _slots[slot].Backing.Span;
            PagePin? inputPin = page.Input;
            page.Input = null;
            bool dynamicSlotCommitted = false;
            try
            {
                if (inputPin is not null && attempt.RetainBeforeImages && !page.OwnsOld)
                {
                    lock (_latch)
                    {
                        TryOwnResident(page);
                    }
                }
                // Non-rebased fast copy (II-09 §23, w195-speed): when no other publication advanced the page since the
                // overlay first edited it (overlayPage.Base == page.Old), overlayPage.Current already holds the exact
                // post-delta stored image (resident or spill-backed), including whole-page and Codec-transformed edits.
                // Rebased commits — or a fallback if a spilled current image fails validation — rebuild from the latest
                // committed base and revalidate each delta's footprint over the bytes another publication changed.
                // Deltas before the last whole-page delta are overwritten by it, so the rebuild starts there: they are
                // neither checked nor applied (no base is retained for such a page, and they would meet a cleared frame:
                // several index inserts, then a root split, in one statement or level; task sjws).
                OverlayPage overlayPage = attempt.Overlay.Pages[page.PageNumber];
                bool rebased = overlayPage.Base != page.Old;
                if (rebased || !TryCopyOverlayCurrent(overlayPage.Current, _slots[slot].Backing))
                {
                    if (spilledBaseCopy is not null)
                    {
                        spilledBaseCopy.AsSpan().CopyTo(final);
                    }
                    else if (inputPin is not null)
                    {
                        inputPin.Bytes.CopyTo(final);
                    }
                    else
                    {
                        final.Clear();
                    }
                    int checkFrom = overlayPage.Deltas.FindLastIndex(d => d.Delta.ReplacesPage);
                    for (int i = Math.Max(checkFrom, 0); i < overlayPage.Deltas.Count; i++)
                    {
                        (IPageDelta delta, byte[]? seen) = overlayPage.Deltas[i];
                        bool check = rebased && seen is not null && !ReferenceEquals(seen, OverlayPage.DerivedWholePageSeen);
                        if (!ApplyDelta(page.PageNumber, final, delta, check ? (decoded, footprint) => footprint.Same(seen!, decoded) : null))
                        {
                            inputPin?.Dispose();
                            inputPin = null;
                            if (dynamicSlot is { } unbind)
                            {
                                lock (_latch)
                                {
                                    Unreserve(unbind);
                                }
                                dynamicSlotCommitted = true;
                            }
                            var conflict = new RebaseConflict(page.PageNumber, i, delta.Footprint);
                            Abandon(attempt, $"Rebase conflict on page {page.PageNumber}: delta {i} ({delta.GetType().Name}, footprint {delta.Footprint}) was accepted over bytes another publication changed.");
                            return new PublicationOutcome(false, attempt.Failure, conflict);
                        }
                    }
                }
                page.ChangedSpan = spilledBaseCopy is not null
                    ? ComputeChangedSpan(spilledBaseCopy, final)
                    : inputPin is not null
                        ? ComputeChangedSpan(inputPin.Bytes, final)
                        : new PageSpan(0, PageSize);

                if (dynamicSlot is { } builtSlot)
                {
                    lock (_latch)
                    {
                        if (_closed)
                        {
                            Unreserve(builtSlot);
                            dynamicSlotCommitted = true;
                            Abandon(attempt, "The session is closed.");
                            return new PublicationOutcome(false, attempt.Failure);
                        }
                        FrameSlot frame = _slots[builtSlot];
                        _reserved--;
                        var finalImage = new ImageId(page.Old.Page, ++_nextImageSerial);
                        ImageRecord record = RentImageRecord(finalImage, ImageSource.ResidentOnly, attempt.Overlay.Locker.Value);
                        record.Owners = 1;
                        record.Ready = new FrameHandle(builtSlot, frame.Generation);
                        _directory[finalImage] = record;
                        frame.Record = record;
                        SetFrameStateAndClass(frame, FrameState.Immutable, AdmissionClass.ReuseCandidate);
                        frame.ReferenceBit = true;
                        page.FinalImage = finalImage;
                        dynamicSlotCommitted = true;
                    }
                }
            }
            finally
            {
                inputPin?.Dispose();
                if (dynamicSlot is { } leakedSlot && !dynamicSlotCommitted)
                {
                    lock (_latch)
                    {
                        Unreserve(leakedSlot);
                    }
                }
            }
        }
        lock (_latch)
        {
            attempt.Step = PublicationStep.Prepared;
        }
        return PublicationOutcome.Ok;
    }

    internal PublicationOutcome Freeze(PublicationAttempt attempt)
    {
        lock (_latch)
        {
            Expect(attempt, PublicationStep.Prepared);
            foreach (AttemptPage page in attempt.Pages)
            {
                _pages[page.PageNumber].State = PhysicalState.Freezing;
            }
            attempt.Step = PublicationStep.Frozen;
            return PublicationOutcome.Ok;
        }
    }

    /// <summary>Wait, outside the latch, for every native-source permit already granted on the frozen pages to settle.</summary>
    internal PublicationOutcome Drain(PublicationAttempt attempt, CancellationToken cancellation)
    {
        lock (_latch)
        {
            Expect(attempt, PublicationStep.Frozen);
        }
        foreach (AttemptPage page in attempt.Pages)
        {
            while (true)
            {
                ManualResetEventSlim drained;
                lock (_latch)
                {
                    PageEntry entry = _pages[page.PageNumber];
                    if (entry.ActiveLoads == 0)
                    {
                        break;
                    }
                    entry.Drained ??= new ManualResetEventSlim(false);
                    entry.Drained.Reset();
                    drained = entry.Drained;
                    _drainWaits++;
                }
                try
                {
                    drained.Wait(cancellation);
                }
                catch (OperationCanceledException)
                {
                    Abandon(attempt, $"Drain of active native loads on page {page.PageNumber} was cancelled before any native effect.");
                    return new PublicationOutcome(false, attempt.Failure);
                }
            }
        }
        lock (_latch)
        {
            attempt.Step = PublicationStep.Drained;
        }
        return PublicationOutcome.Ok;
    }

    /// <summary>
    /// Establish complete retained backing for every old image a registered view selects, and fill every pending
    /// target parked on a frozen page, with the writer's own preservation read (II-03 §4.2, T-PAGER-08, T-LOCK-22).
    /// </summary>
    internal PublicationOutcome Preserve(PublicationAttempt attempt)
    {
        lock (_latch)
        {
            Expect(attempt, PublicationStep.Drained);
        }
        if (PreserveRound(attempt) is { } failure)
        {
            Abandon(attempt, failure);
            return new PublicationOutcome(false, attempt.Failure);
        }
        lock (_latch)
        {
            attempt.Step = PublicationStep.Preserved;
        }
        return PublicationOutcome.Ok;
    }

    /// <summary>One round of preservation reads; null on success, else the failure.</summary>
    private string? PreserveRound(PublicationAttempt attempt)
    {
        List<(AttemptPage Page, LoadToken? Token, int? Slot)> reads = [];
        lock (_latch)
        {
            foreach (AttemptPage page in attempt.Pages)
            {
                if (page.ViewsNeedOld && !page.OwnsOld)
                {
                    TryOwnResident(page); // a load drained into a resident image
                }
                _directory.TryGetValue(page.Old, out ImageRecord? record);
                if (record?.Loading is { Kind: LoadKind.Parked } parked)
                {
                    reads.Add((page, parked, parked.Frame.Slot));
                }
                else if (page.ViewsNeedOld && !page.OwnsOld)
                {
                    reads.Add((page, null, page.ReadSlot));
                    continue;
                }
                if (page.OwnsOld && page.ReadSlot is { } unused)
                {
                    Unreserve(unused);
                    page.ReadSlot = null;
                }
            }
        }
        foreach ((AttemptPage page, LoadToken? token, int? initialSlot) in reads)
        {
            int? slot = initialSlot;
            bool dynamicSlot = false;
            if (slot is null)
            {
                slot = ReserveWithPressure(out string? reserveFailure);
                if (slot is null)
                {
                    return $"Preservation capacity could not be reserved: {reserveFailure}";
                }
                dynamicSlot = true;
            }
            // The writer's admitted preservation read of its own frozen page: no overwrite has been submitted.
            PageLoad load = _source.Load(page.Old, _slots[slot.Value].Backing, CancellationToken.None);
            LoadToken? wakeToken = token;
            lock (_latch)
            {
                _preservationReads++;
                if (token is not null)
                {
                    CompleteLoad(token, load, retainedOnly: true);
                    if (load.Succeeded && page.ViewsNeedOld && !page.OwnsOld)
                    {
                        TryOwnResident(page);
                    }
                    if (page.OwnsOld && page.ReadSlot is { } unused)
                    {
                        Unreserve(unused);
                        page.ReadSlot = null;
                    }
                }
                else if (load.Succeeded)
                {
                    if (_directory.TryGetValue(page.Old, out ImageRecord? existing) && existing.Ready is not null)
                    {
                        Unreserve(slot.Value);
                        if (page.ViewsNeedOld && !page.OwnsOld)
                        {
                            TryOwnResident(page);
                        }
                    }
                    else if (existing?.Loading is { Kind: LoadKind.Parked } parked)
                    {
                        _slots[slot.Value].Backing.CopyTo(_slots[parked.Frame.Slot].Backing);
                        CompleteLoad(parked, load, retainedOnly: true);
                        Unreserve(slot.Value);
                        wakeToken = parked;
                        if (page.ViewsNeedOld && !page.OwnsOld)
                        {
                            TryOwnResident(page);
                        }
                    }
                    else
                    {
                        FrameSlot frame = _slots[slot.Value];
                        _reserved--;
                        ImageRecord record;
                        if (existing is not null)
                        {
                            record = existing;
                            if (record.Source == ImageSource.Native)
                            {
                                record.Source = ImageSource.ResidentOnly;
                            }
                            record.Owners++;
                            record.Ready = new FrameHandle(slot.Value, frame.Generation);
                        }
                        else
                        {
                            record = RentImageRecord(page.Old, ImageSource.ResidentOnly);
                            record.Owners = 1;
                            record.Ready = new FrameHandle(slot.Value, frame.Generation);
                            _directory[page.Old] = record;
                        }
                        frame.Record = record;
                        SetFrameStateAndClass(frame, FrameState.Immutable, AdmissionClass.ReuseCandidate);
                        page.OwnsOld = true;
                    }
                    page.ReadSlot = null;
                }
                else if (dynamicSlot)
                {
                    Unreserve(slot.Value);
                }
            }
            wakeToken?.SignalDone();
            if (!load.Succeeded)
            {
                return $"The preservation read of page {page.PageNumber} failed: {load.Failure}";
            }
        }
        return null;
    }

    /// <summary>Detach the old native sources; only now may the page be overwritten (II-03 §4.2).</summary>
    internal PublicationOutcome Detach(PublicationAttempt attempt)
    {
        lock (_latch)
        {
            Expect(attempt, PublicationStep.Preserved);
        }
        while (true)
        {
            lock (_latch)
            {
                // A miss that parked after the preservation round still needs its old image before the source goes.
                if (!attempt.Pages.Exists(p => _directory.TryGetValue(p.Old, out ImageRecord? r) && r.Loading is { Kind: LoadKind.Parked }))
                {
                    foreach (AttemptPage page in attempt.Pages)
                    {
                        PageEntry entry = _pages[page.PageNumber];
                        entry.NativeSource = null;
                        entry.State = PhysicalState.Writing;
                        if (_directory.TryGetValue(page.Old, out ImageRecord? record) && record.Source == ImageSource.Native)
                        {
                            record.Source = ImageSource.ResidentOnly;
                        }
                    }
                    attempt.Step = PublicationStep.Detached;
                    return PublicationOutcome.Ok;
                }
            }
            if (PreserveRound(attempt) is { } failure)
            {
                Abandon(attempt, failure);
                return new PublicationOutcome(false, attempt.Failure);
            }
        }
    }

    /// <summary>
    /// The write step (W-03/native-program-executor): the final stored images, one revision per page, become a
    /// prepared unit; the policy compiles it against the file's extent and the executor runs it. A completed program
    /// leaves the attempt Written; a stopped one settles each page by its exact outcome.
    /// </summary>
    internal PublicationOutcome WriteEffects(PublicationAttempt attempt, IPositionedFile file, PublicationOptions options)
    {
        ArgumentNullException.ThrowIfNull(file);
        lock (_latch)
        {
            Expect(attempt, PublicationStep.Detached);
        }
        // Failures before the first native effect settle the attempt privately (T-TXN-35): nothing was written.
        if (file.Incarnation != FileIncarnation)
        {
            return SettleStopped(attempt, null, $"The cache is for file incarnation {FileIncarnation}, not {file.Incarnation}.");
        }
        ulong extent;
        try
        {
            extent = file.GetExtent();
        }
        catch (IOException exception)
        {
            return SettleStopped(attempt, null, "The file extent could not be read: " + exception.Message);
        }
        List<PreparedRevision> revisions = new(attempt.Pages.Count + 2);
        List<Dependency> dependencies = new(attempt.Pages.Count + 2);
        PageBracket? bracket = options.Bracket;
        int? bracketBeforeId = null;
        int? bracketBodyId = null;
        int? bracketAfterId = null;
        int nextId = 0;
        for (int i = 0; i < attempt.Pages.Count; i++)
        {
            AttemptPage page = attempt.Pages[i];
            ReadOnlyMemory<byte> image;
            if (page.FinalSlot is { } finalSlot)
            {
                image = _slots[finalSlot].Backing;
            }
            else
            {
                PinResult pinned = Pin(page.FinalImage!.Value);
                if (!pinned.Succeeded)
                {
                    return SettleStopped(attempt, null, $"The prepared image for page {page.PageNumber} could not be read: {pinned.Failure} {pinned.Detail}");
                }
                byte[] copy = new byte[PageSize];
                using (PagePin pin = pinned.Pin!)
                {
                    pin.Bytes.CopyTo(copy);
                }
                image = copy;
            }
            PageRole role = options.Roles is { } roles && roles.TryGetValue(page.PageNumber, out PageRole r) ? r : PageRole.Unclassified;
            if (bracket is { } b && page.PageNumber == b.PageNumber)
            {
                bool pageIsAppend = checked(((ulong)PageSize * page.PageNumber) + (ulong)PageSize) > extent;
                bool hasNonBracketChanges = pageIsAppend
                    || (page.ChangedSpan.Length > 0 && (page.ChangedSpan.Start < b.Span.Start || page.ChangedSpan.End > b.Span.End));
                int beforeId = nextId++;
                bracketBeforeId = beforeId;
                revisions.Add(new PreparedRevision(beforeId, page.PageNumber, image)
                {
                    Role = PageRole.NativeState,
                    Purpose = WritePurpose.NativeState,
                    Spans = [b.Span],
                    TransferSeparately = true,
                });
                int afterPrev = beforeId;
                if (hasNonBracketChanges)
                {
                    // Preserve all non-bracket bytes on the bracketed page durably between the opening and closing bracket spans.
                    int bodyId = nextId++;
                    bracketBodyId = bodyId;
                    revisions.Add(new PreparedRevision(bodyId, page.PageNumber, image)
                    {
                        Previous = beforeId,
                        Role = role,
                        TransferSeparately = true,
                    });
                    afterPrev = bodyId;
                }
                int afterId = nextId++;
                bracketAfterId = afterId;
                revisions.Add(new PreparedRevision(afterId, page.PageNumber, image)
                {
                    Previous = afterPrev,
                    Role = PageRole.NativeState,
                    Purpose = WritePurpose.NativeState,
                    Spans = [b.Span],
                    TransferSeparately = true,
                });
                continue;
            }
            // The reserved final frame is exclusive to the attempt until publication or resolution: immutable from here.
            revisions.Add(new PreparedRevision(nextId++, page.PageNumber, image) { Role = role });
        }
        if (bracket is { } requestedBracket && bracketBeforeId is null)
        {
            return SettleStopped(attempt, null, $"PublicationOptions.Bracket names page {requestedBracket.PageNumber}, which is not part of the publication attempt.");
        }
        if (bracketBeforeId is int before && bracketAfterId is int after)
        {
            foreach (PreparedRevision rev in revisions)
            {
                if (rev.Id == before || rev.Id == after || rev.Id == bracketBodyId)
                {
                    continue;
                }
                bool isAppend = checked(((ulong)PageSize * rev.PageNumber) + (ulong)PageSize) > extent;
                if (isAppend)
                {
                    dependencies.Add(new Dependency(rev.Id, before, DependencyKind.Transfer));
                }
                else
                {
                    dependencies.Add(new Dependency(before, rev.Id, DependencyKind.Transfer));
                    dependencies.Add(new Dependency(rev.Id, after, DependencyKind.Transfer));
                }
            }
        }
        ProgramCompilation compiled = NativeProgram.Compile(new PreparedUnit(PageSize, revisions) { Dependencies = dependencies }, options.Policy, FileIncarnation, extent);
        if (compiled.Program is not { } program)
        {
            return SettleStopped(attempt, null, $"The program could not be compiled: {compiled.Failure}");
        }
        attempt.Program = program;
        NativeOutcome outcome;
        try
        {
            outcome = NativeProgramExecutor.Run(program, file, options.Classify, options.Cancellation);
        }
        catch (Exception exception)
        {
            SettleStopped(attempt, program, "The native program stopped on an exception: " + exception.Message);
            throw;
        }
        attempt.Outcome = outcome;
        if (!outcome.Completed)
        {
            return SettleStopped(attempt, program, $"The native program stopped at step {outcome.Step} ({outcome.Kind}): {outcome.Cause}");
        }
        lock (_latch)
        {
            attempt.Step = PublicationStep.Written;
        }
        return PublicationOutcome.Ok;
    }

    /// <summary>
    /// Settle a stopped program page by page (II-03 §6.2, T-PAGER-13). A page no request touched is unchanged in the
    /// file: its old image is native again. A page holding its final image is Unpublished; a mixed or possibly changed
    /// page is Uncertain: neither old nor new is reloadable from the file. With no native effect at all, the attempt
    /// settles as before its first effect (Abandoned, no restriction: a definite pre-submission failure is not an
    /// uncertain mutation). Otherwise it keeps the gate and restricted admission as resolution owner, and releases only
    /// what its unchanged pages no longer need.
    /// </summary>
    private PublicationOutcome SettleStopped(PublicationAttempt attempt, NativeProgram? program, string failure)
    {
        IReadOnlyList<PageEffectOutcome> outcomes = program?.PageOutcomes() ?? [];
        Dictionary<ulong, PageEffectOutcome> byPage = outcomes.ToDictionary(o => o.PageNumber);
        bool effects = outcomes.Any(o => o.Disposition != PageDisposition.Unchanged)
            || (program is not null && program.Effects.Any(e => e.Kind == EffectKind.ResizeExtent && program.Progress[e.Step].State is EffectState.Completed or EffectState.Uncertain or EffectState.Started));
        attempt.PageOutcomes = outcomes;
        lock (_latch)
        {
            foreach (AttemptPage page in attempt.Pages)
            {
                PageEntry entry = _pages[page.PageNumber];
                PageDisposition disposition = byPage.TryGetValue(page.PageNumber, out PageEffectOutcome? o) ? o.Disposition : PageDisposition.Unchanged;
                if (disposition != PageDisposition.Unchanged)
                {
                    bool holdsFinalRevision = o is { Disposition: PageDisposition.HoldsRevision }
                        && (program is null || program.Selected.LastOrDefault(r => r.PageNumber == page.PageNumber)?.Id == o.Revision);
                    entry.State = holdsFinalRevision ? PhysicalState.Unpublished : PhysicalState.Uncertain;
                    if (!page.OwnsOld)
                    {
                        TryOwnResident(page);
                    }
                    continue;
                }
                entry.NativeSource = page.Old;
                entry.State = PhysicalState.Readable;
                if (effects)
                {
                    if (page.OwnsOld)
                    {
                        ReleaseOwner(page.Old);
                        page.OwnsOld = false;
                    }
                    if (page.FinalSlot is { } final)
                    {
                        Unreserve(final);
                        page.FinalSlot = null;
                    }
                    if (page.FinalImage is { } finalId)
                    {
                        ReleaseOwner(finalId);
                        page.FinalImage = null;
                    }
                    entry.Publication = null;
                }
                RestoreNativeSourceUnderLatch(entry, page.Old);
                if (effects)
                {
                    TrimEntry(entry);
                }
            }
        }
        if (!effects)
        {
            Abandon(attempt, failure);
            return new PublicationOutcome(false, attempt.Failure);
        }
        lock (_latch)
        {
            attempt.Failure = failure;
            attempt.Step = PublicationStep.NeedsResolution;
            _restriction = failure;
            _hold = null;
        }
        attempt.AdmissionReleased.Set(); // waiters wake and see the restriction
        return new PublicationOutcome(false, failure);
    }

    /// <summary>
    /// The PublicationPermit (II-03 §4.2): change every affected current binding together under one latch section,
    /// keep the history registered views select, release the overlay, then the hold and the gate.
    /// </summary>
    internal PublicationOutcome PublishBindings(PublicationAttempt attempt, ICollection<Exception>? secondaryErrors = null)
    {
        lock (_latch)
        {
            Expect(attempt, PublicationStep.Written);
            ulong serial = Interlocked.Increment(ref _published);
            _publications++;
            foreach (AttemptPage page in attempt.Pages)
            {
                PageEntry entry = _pages[page.PageNumber];
                ImageId old = entry.Current;
                if (AnyView(entry.CurrentFrom, ulong.MaxValue))
                {
                    if (entry.Versions is null)
                    {
                        entry.Versions = [new PageVersion(entry.CurrentFrom, old)];
                        _historyPages.Add(page.PageNumber);
                    }
                    AddOwner(old); // a non-current version holds a history owner
                }
                else if (entry.Versions is not null)
                {
                    entry.Versions.RemoveAt(entry.Versions.Count - 1);
                }
                long priorAdmittedSerial = 0;
                if (_directory.TryGetValue(old, out ImageRecord? oldRecord)
                    && oldRecord.Ready is { } oldReady
                    && _slots[oldReady.Slot].Generation == oldReady.Generation)
                {
                    priorAdmittedSerial = _slots[oldReady.Slot].AdmittedSerial;
                }
                var image = new ImageId(old.Page, ++_nextImageSerial);
                if (page.FinalSlot is { } slot)
                {
                    FrameSlot frame = _slots[slot];
                    _reserved--;
                    ImageRecord record = RentImageRecord(image, ImageSource.Native);
                    record.Ready = new FrameHandle(slot, frame.Generation);
                    _directory[image] = record;
                    frame.Record = record;
                    if (priorAdmittedSerial > 0)
                    {
                        frame.AdmittedSerial = priorAdmittedSerial;
                    }
                    else
                    {
                        MarkFrameAdmittedLocked(frame);
                    }
                    SetFrameStateAndClass(frame, FrameState.Immutable, AdmissionClass.ReuseCandidate);
                    frame.ReferenceBit = true;
                    page.FinalSlot = null;
                }
                else if (page.FinalImage is { } finalId)
                {
                    if (_directory.TryGetValue(finalId, out ImageRecord? finalRecord)
                        && finalRecord.Ready is { } ready
                        && _slots[ready.Slot].Generation == ready.Generation
                        && _slots[ready.Slot].Pins == 0
                        && _slots[ready.Slot].IoReferences == 0
                        && _slots[ready.Slot].Handoff == 0
                        && finalRecord.Owners == 1
                        && finalRecord.Loading is null)
                    {
                        FrameSlot frame = _slots[ready.Slot];
                        if (finalRecord.Spill is { } locator)
                        {
                            _spill!.Release(locator);
                            finalRecord.Spill = null;
                        }
                        finalRecord.Ready = null;
                        finalRecord.Owners = 0;
                        _directory.Remove(finalId);
                        if (_imageRecordPool.Count < MaxPoolSize)
                        {
                            finalRecord.Reset(default, ImageSource.Native);
                            _imageRecordPool.Push(finalRecord);
                        }
                        ImageRecord record = RentImageRecord(image, ImageSource.Native);
                        record.Ready = ready;
                        _directory[image] = record;
                        frame.Record = record;
                        if (priorAdmittedSerial > 0)
                        {
                            frame.AdmittedSerial = priorAdmittedSerial;
                        }
                        else
                        {
                            MarkFrameAdmittedLocked(frame);
                        }
                        SetFrameStateAndClass(frame, FrameState.Immutable, AdmissionClass.ReuseCandidate);
                        frame.ReferenceBit = true;
                    }
                    else
                    {
                        ReleaseOwner(finalId);
                    }
                    page.FinalImage = null;
                }
                if (entry.Versions is not null)
                {
                    entry.Versions.Add(new PageVersion(serial, image));
                    if (entry.Versions.Count == 1)
                    {
                        entry.Versions = null;
                        _historyPages.Remove(page.PageNumber);
                    }
                }
                // The file no longer holds the old image's bytes: a resident copy is ResidentOnly, kept by its owners and
                // pins, and reclaimable once they leave. Left Native, an unowned old frame could never be evicted (it
                // is not the file's image any more), and every publication of the page leaked one frame.
                if (_directory.TryGetValue(old, out ImageRecord? superseded) && superseded.Source == ImageSource.Native)
                {
                    superseded.Source = ImageSource.ResidentOnly;
                }
                entry.Current = image;
                entry.CurrentFrom = serial;
                entry.NativeSource = image;
                entry.State = PhysicalState.Readable;
                entry.Publication = null;
                if (attempt.Overlay.Pages.TryGetValue(page.PageNumber, out OverlayPage? committedOverlayPage)
                    && committedOverlayPage.StructuralDeltaCount > 0)
                {
                    entry.StructuralCommitSerial = serial;
                    Volatile.Write(ref _hasAnyStructuralCommit, true);
                }
                if (page.OwnsOld)
                {
                    ReleaseOwner(old);
                    page.OwnsOld = false;
                }
                else if (superseded is not null
                    && superseded.Ready is { } supersededReady
                    && _slots[supersededReady.Slot].Generation == supersededReady.Generation)
                {
                    MarkClockCandidateIfEligible(supersededReady.Slot, _slots[supersededReady.Slot]);
                }
            }
            DiscardOverlayUnderLatch(attempt.Overlay);
            attempt.Overlay.Publishing = false;
            attempt.Step = PublicationStep.Published;
            _hold = null;
            _gate = null;
        }
        // II-08 §19 / II-09 §29 (T-TXN-36, T-LOCK-65): publish bindings, release ViewAdmissionHold, gate and latches
        // BEFORE draining deferred interface/VARIANT releases so reentrant destructors see the new view.
        attempt.AdmissionReleased.Set();
        attempt.DeferredReleases.Drain(secondaryErrors);
        return PublicationOutcome.Ok;
    }

    internal void DisposeAttempt(PublicationAttempt attempt)
    {
        lock (_latch)
        {
            if (attempt.Step is PublicationStep.Published or PublicationStep.Abandoned or PublicationStep.NeedsResolution or PublicationStep.RolledBack)
            {
                return;
            }
            if (attempt.Step >= PublicationStep.Detached)
            {
                throw new InvalidOperationException("A detached publication is finished by its effects and binding change, not abandoned.");
            }
        }
        Abandon(attempt, "The attempt was abandoned before any native effect.");
    }

    /// <summary>
    /// Settle a detached multi-file participant before any native effect ran on its file (e.g. an earlier participant
    /// stopped before reaching it, T-TXN-09, T-LOCK-33): restores native sources and abandons cleanly without restriction.
    /// </summary>
    public PublicationOutcome AbandonDetachedBeforeEffects(PublicationAttempt attempt, string reason)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        lock (_latch)
        {
            if (attempt.Step == PublicationStep.Abandoned)
            {
                return new PublicationOutcome(false, attempt.Failure);
            }
            if (attempt.Step != PublicationStep.Detached)
            {
                throw new InvalidOperationException($"Cannot abandon detached participant at step {attempt.Step}.");
            }
        }
        return SettleStopped(attempt, null, reason);
    }

    /// <summary>
    /// Compile a new forward native rollback program from the settled <see cref="ProgramProgress"/> receipts of
    /// <paramref name="attempt"/> and the protected base (II-08 §16, T-TXN-31). Restores only pages and spans whose
    /// effects actually started or completed, preserving MAP-AFTER/MAP-BEFORE safety and tail truncation order.
    /// </summary>
    public ProgramCompilation CompileLiveRollbackProgram(PublicationAttempt attempt, ProgramPolicy? policy = null, ulong? currentExtent = null)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (attempt.Step != PublicationStep.NeedsResolution)
        {
            return new ProgramCompilation(null, $"Attempt is at {attempt.Step}, not {PublicationStep.NeedsResolution}.");
        }
        if (attempt.Program is not { } originalProgram)
        {
            return new ProgramCompilation(null, "The unresolved attempt has no compiled native program.");
        }

        // Compute remaining pending spans per page and whether extent truncation is needed from the original
        // program's receipts minus any pages/truncation already completed by prior partial rollback attempts.
        Dictionary<ulong, List<PageSpan>> pendingSpans = [];
        HashSet<ulong> appendedPages = [];
        bool needsTruncate = false;

        void AddFileRangeIntersection(ulong page, ulong rangeStart, ulong rangeEnd)
        {
            if (rangeEnd <= rangeStart)
            {
                return;
            }
            ulong pBase = checked(page * (ulong)PageSize);
            ulong pEnd = checked(pBase + (ulong)PageSize);
            if (rangeStart >= pEnd || rangeEnd <= pBase)
            {
                return;
            }
            int uStart = (int)(Math.Max(rangeStart, pBase) - pBase);
            int uEnd = (int)(Math.Min(rangeEnd, pEnd) - pBase);
            if (uEnd > uStart)
            {
                if (!pendingSpans.TryGetValue(page, out List<PageSpan>? list))
                {
                    pendingSpans[page] = list = [];
                }
                list.Add(new PageSpan(uStart, uEnd));
            }
        }

        for (int i = 0; i < originalProgram.Effects.Count; i++)
        {
            NativeEffect effect = originalProgram.Effects[i];
            EffectReceipt receipt = originalProgram.Progress[i];
            bool startedOrDone = receipt.State is EffectState.Completed or EffectState.Uncertain or EffectState.Started
                || receipt.ProvenBytes > 0
                || receipt.PossibleEffect is not null;
            if (!startedOrDone)
            {
                continue;
            }
            if (effect.Kind == EffectKind.ResizeExtent)
            {
                needsTruncate = true;
                continue;
            }
            if (effect.Kind != EffectKind.Transfer || effect.PageNumber is not { } pageNumber)
            {
                continue;
            }
            if (effect.Origin == PageOrigin.Append)
            {
                appendedPages.Add(pageNumber);
                needsTruncate = true;
                continue;
            }
            ulong pageBase = checked(pageNumber * (ulong)PageSize);
            ulong pageEnd = checked(pageBase + (ulong)PageSize);
            ulong effectStart = pageBase + (ulong)Math.Clamp(effect.ImageOffset, 0, PageSize);
            if (receipt.State == EffectState.Completed)
            {
                ulong len = effect.FileRange.End > effect.FileRange.Start ? effect.FileRange.Length : 0UL;
                ulong effectEnd = len >= pageEnd - effectStart ? pageEnd : effectStart + len;
                AddFileRangeIntersection(pageNumber, effectStart, effectEnd);
            }
            else
            {
                if (receipt.ProvenBytes > 0)
                {
                    ulong provenEnd = receipt.ProvenBytes >= pageEnd - effectStart ? pageEnd : effectStart + receipt.ProvenBytes;
                    AddFileRangeIntersection(pageNumber, effectStart, provenEnd);
                }
                if (receipt.PossibleEffect is { } poss)
                {
                    AddFileRangeIntersection(pageNumber, poss.Start, poss.End);
                }
            }
        }

        foreach (NativeProgram prevRb in attempt.RollbackHistory)
        {
            foreach (PageEffectOutcome prevOutcome in prevRb.PageOutcomes())
            {
                if (prevOutcome.Disposition == PageDisposition.HoldsRevision)
                {
                    pendingSpans.Remove(prevOutcome.PageNumber);
                }
            }
            bool hadTruncate = false;
            bool allTruncateCompleted = true;
            for (int i = 0; i < prevRb.Effects.Count; i++)
            {
                if (prevRb.Effects[i].Kind == EffectKind.ResizeExtent)
                {
                    hadTruncate = true;
                    if (prevRb.Progress[i].State != EffectState.Completed)
                    {
                        allTruncateCompleted = false;
                    }
                }
            }
            if (hadTruncate && allTruncateCompleted)
            {
                needsTruncate = false;
            }
        }

        Dictionary<ulong, AttemptPage> byPage = attempt.Pages.ToDictionary(p => p.PageNumber);
        List<PreparedRevision> revisions = [];
        int nextId = 0;
        foreach ((ulong pageNumber, List<PageSpan> rawSpans) in pendingSpans.OrderBy(k => k.Key))
        {
            if (!byPage.TryGetValue(pageNumber, out AttemptPage? attemptPage))
            {
                return new ProgramCompilation(null, $"Live rollback cannot compile: page {pageNumber} is missing from attempt pages.");
            }
            PinResult pin = PinForResolution(attemptPage.Old);
            if (!pin.Succeeded || pin.Pin is null)
            {
                return new ProgramCompilation(null, $"Live rollback cannot compile: before-image {attemptPage.Old} for page {pageNumber} is not retained ({pin.Failure} {pin.Detail}).");
            }
            byte[] oldBytes = new byte[PageSize];
            using (pin.Pin)
            {
                pin.Pin.Bytes.CopyTo(oldBytes);
            }
            List<PageSpan> merged = MergeSpans(rawSpans);
            PageRole role = originalProgram.Selected.LastOrDefault(r => r.PageNumber == pageNumber)?.Role ?? PageRole.Unclassified;
            bool wholePage = merged.Count == 1 && merged[0].Start == 0 && merged[0].End == PageSize;
            revisions.Add(new PreparedRevision(nextId++, pageNumber, oldBytes)
            {
                Role = role,
                Purpose = WritePurpose.RowPayload,
                Spans = wholePage ? null : merged,
                TransferSeparately = !wholePage,
            });
        }

        ulong extentForCompile = currentExtent ?? originalProgram.ExtentAfter;
        ulong? targetExtent = needsTruncate && originalProgram.ExtentBefore < extentForCompile
            ? originalProgram.ExtentBefore
            : null;
        ProgramPolicy rbPolicy = policy ?? (originalProgram.Policy with
        {
            Name = originalProgram.Policy.Name + "/LIVE-ROLLBACK",
            Shape = ProgramShape.OneFinalImage,
        });
        var unit = new PreparedUnit(PageSize, revisions) { TargetExtent = targetExtent };
        return NativeProgram.Compile(unit, rbPolicy, FileIncarnation, extentForCompile);
    }

    /// <summary>
    /// Execute a compiled live rollback for <paramref name="attempt"/> against <paramref name="file"/> (II-08 §§16–17,
    /// T-TXN-31, T-TXN-34). Clean completion lifts <see cref="PublicationStep.NeedsResolution"/> and clears restricted
    /// admission; rollback failure or uncertainty retains <see cref="PublicationStep.NeedsResolution"/> and the rollback's
    /// own program receipts.
    /// </summary>
    public PublicationOutcome ResolveLiveRollback(
        PublicationAttempt attempt,
        IPositionedFile file,
        ProgramPolicy? policy = null,
        CancellationClassifier? classify = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(file);
        lock (_latch)
        {
            if (_closed)
            {
                return new PublicationOutcome(false, "The session is closed.");
            }
            if (!ReferenceEquals(_gate, attempt))
            {
                return new PublicationOutcome(false, "The supplied attempt does not own the per-file resolution gate.");
            }
            if (attempt.Step != PublicationStep.NeedsResolution)
            {
                return new PublicationOutcome(false, $"Attempt is at {attempt.Step}, not {PublicationStep.NeedsResolution}.");
            }
            if (attempt.Outcome is { Kind: NativeOutcomeKind.HandedOff, Continuation: { } cont } && !attempt.ContinuationTaken)
            {
                if (!cont.TryTake())
                {
                    return new PublicationOutcome(false, "The handed-off continuation was already taken.");
                }
                attempt.ContinuationTaken = true;
            }
            if (attempt.RollbackInFlight)
            {
                return new PublicationOutcome(false, "A live rollback is already running for this attempt.");
            }
            attempt.RollbackInFlight = true;
        }

        try
        {
            if (file.Incarnation != FileIncarnation)
            {
                return new PublicationOutcome(false, $"The cache is for file incarnation {FileIncarnation}, not {file.Incarnation}.");
            }
            ulong extent;
            try
            {
                extent = file.GetExtent();
            }
            catch (IOException exception)
            {
                return new PublicationOutcome(false, "The file extent could not be read for live rollback: " + exception.Message);
            }

            ProgramCompilation compiled = CompileLiveRollbackProgram(attempt, policy, extent);
            if (!compiled.Succeeded || compiled.Program is not { } rollbackProgram)
            {
                return new PublicationOutcome(false, compiled.Failure ?? "Live rollback compilation failed.");
            }

            if (rollbackProgram.Effects.Count == 0)
            {
                CompleteLiveRollback(attempt, extent);
                return PublicationOutcome.Ok;
            }

            NativeOutcome rbOutcome;
            try
            {
                rbOutcome = NativeProgramExecutor.Run(rollbackProgram, file, classify, cancellation);
            }
            catch (Exception ex)
            {
                attempt.LatestRollbackProgram = rollbackProgram;
                attempt.RollbackHistory.Add(rollbackProgram);
                attempt.LatestRollbackOutcome = new NativeOutcome(NativeOutcomeKind.Uncertain, rollbackProgram.Progress.StoppedAt, ex.Message);
                attempt.RollbackPageOutcomes = rollbackProgram.PageOutcomes();
                RecordPartialRollbackFailure(attempt, rollbackProgram, "Live rollback stopped on an exception: " + ex.Message);
                return new PublicationOutcome(false, "Live rollback stopped on an exception: " + ex.Message);
            }

            attempt.LatestRollbackProgram = rollbackProgram;
            attempt.RollbackHistory.Add(rollbackProgram);
            attempt.LatestRollbackOutcome = rbOutcome;
            attempt.RollbackPageOutcomes = rollbackProgram.PageOutcomes();

            if (!rbOutcome.Completed)
            {
                string failMsg = $"Live rollback stopped at step {rbOutcome.Step} ({rbOutcome.Kind}): {rbOutcome.Cause}";
                RecordPartialRollbackFailure(attempt, rollbackProgram, failMsg);
                return new PublicationOutcome(false, failMsg);
            }

            CompleteLiveRollback(attempt, rollbackProgram.ExtentAfter);
            return PublicationOutcome.Ok;
        }
        finally
        {
            lock (_latch)
            {
                attempt.RollbackInFlight = false;
            }
        }
    }

    private void CompleteLiveRollback(PublicationAttempt attempt, ulong actualRestoredExtent)
    {
        lock (_latch)
        {
            bool truncated = attempt.RollbackHistory.Any(rb =>
                    rb.ExtentAfter < rb.ExtentBefore
                    && rb.Effects.Any(e => e.Kind == EffectKind.ResizeExtent && rb.Progress[e.Step].State == EffectState.Completed))
                || (attempt.Program is { } original && original.ExtentAfter > original.ExtentBefore && actualRestoredExtent < original.ExtentAfter);
            bool mutated = false;
            if (truncated)
            {
                ClampExtent(actualRestoredExtent / (ulong)PageSize);
                mutated = true;
            }
            foreach (AttemptPage page in attempt.Pages)
            {
                PageEntry entry = GetOrCreateEntry(page.PageNumber);
                entry.Current = page.Old;
                mutated = true;
                entry.NativeSource = page.Old;
                entry.State = PhysicalState.Readable;
                entry.Publication = null;
                if (page.OwnsOld)
                {
                    ReleaseOwner(page.Old);
                    page.OwnsOld = false;
                }
                RestoreNativeSourceUnderLatch(entry, page.Old);
                if (page.ReadSlot is { } read)
                {
                    Unreserve(read);
                    page.ReadSlot = null;
                }
                if (page.FinalSlot is { } final)
                {
                    Unreserve(final);
                    page.FinalSlot = null;
                }
                if (page.FinalImage is { } finalId)
                {
                    ReleaseOwner(finalId);
                    page.FinalImage = null;
                }
                TrimEntry(entry);
            }
            if (mutated)
            {
                Interlocked.Increment(ref _published);
            }
            DiscardOverlayUnderLatch(attempt.Overlay);
            attempt.Overlay.Publishing = false;
            attempt.Failure = null;
            attempt.Step = PublicationStep.RolledBack;
            _restriction = null;
            if (ReferenceEquals(_hold, attempt))
            {
                _hold = null;
            }
            _gate = null;
        }
        attempt.DeferredReleases.Clear();
        attempt.AdmissionReleased.Set();
    }

    private void RecordPartialRollbackFailure(PublicationAttempt attempt, NativeProgram rollbackProgram, string failure)
    {
        Dictionary<ulong, PageEffectOutcome> byPage = rollbackProgram.PageOutcomes().ToDictionary(o => o.PageNumber);
        lock (_latch)
        {
            bool mutated = false;
            foreach (AttemptPage page in attempt.Pages)
            {
                if (!byPage.TryGetValue(page.PageNumber, out PageEffectOutcome? o))
                {
                    continue;
                }
                PageEntry entry = GetOrCreateEntry(page.PageNumber);
                if (o.Disposition == PageDisposition.HoldsRevision)
                {
                    entry.Current = page.Old;
                    mutated = true;
                    entry.NativeSource = page.Old;
                    entry.State = PhysicalState.Readable;
                    if (page.OwnsOld)
                    {
                        ReleaseOwner(page.Old);
                        page.OwnsOld = false;
                    }
                    RestoreNativeSourceUnderLatch(entry, page.Old);
                }
                else if (o.Disposition != PageDisposition.Unchanged)
                {
                    entry.State = PhysicalState.Uncertain;
                }
            }
            if (mutated)
            {
                Interlocked.Increment(ref _published);
            }
            attempt.Failure = failure;
            attempt.Step = PublicationStep.NeedsResolution;
            _restriction = failure;
        }
    }

    private static List<PageSpan> MergeSpans(List<PageSpan> raw)
    {
        List<PageSpan> merged = [];
        foreach (PageSpan s in raw.OrderBy(x => x.Start))
        {
            if (merged.Count > 0 && s.Start <= merged[^1].End)
            {
                merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, s.End) };
            }
            else
            {
                merged.Add(s);
            }
        }
        return merged;
    }

    /// <summary>
    /// Settle an attempt before any native effect (T-LOCK-24): reservations return, old images regain their native
    /// source, frozen pages unfreeze, parked targets are filled from the still-unchanged file, and the overlay, hold and
    /// gate are released. Public state is as before the attempt. After a detach, <see cref="SettleStopped"/> restores
    /// the native sources first.
    /// </summary>
    private void Abandon(PublicationAttempt attempt, string failure)
    {
        List<PagePin> inputs = [];
        List<LoadToken> parked = [];
        lock (_latch)
        {
            foreach (AttemptPage page in attempt.Pages)
            {
                if (page.Input is { } input)
                {
                    inputs.Add(input);
                    page.Input = null;
                }
                if (page.OwnsOld)
                {
                    ReleaseOwner(page.Old);
                    page.OwnsOld = false;
                }
                if (page.ReadSlot is { } read)
                {
                    Unreserve(read);
                    page.ReadSlot = null;
                }
                if (page.FinalSlot is { } final)
                {
                    Unreserve(final);
                    page.FinalSlot = null;
                }
                if (page.FinalImage is { } finalId)
                {
                    ReleaseOwner(finalId);
                    page.FinalImage = null;
                }
                if (_directory.TryGetValue(page.Old, out ImageRecord? old) && old.Loading is { Kind: LoadKind.Parked } token)
                {
                    parked.Add(token);
                }
                if (_pages.TryGetValue(page.PageNumber, out PageEntry? entry))
                {
                    // Unfreeze first: a later miss is an ordinary native load, so nothing parks after this point.
                    entry.State = PhysicalState.Readable;
                    entry.Publication = null;
                    RestoreNativeSourceUnderLatch(entry, page.Old);
                }
            }
        }
        foreach (LoadToken token in parked)
        {
            // Still under the gate: nothing has written the page, so the file supplies the parked target.
            PageLoad load = _source.Load(token.Image, _slots[token.Frame.Slot].Backing, CancellationToken.None);
            lock (_latch)
            {
                CompleteLoad(token, load, retainedOnly: false);
            }
            token.SignalDone();
        }
        lock (_latch)
        {
            foreach (AttemptPage page in attempt.Pages)
            {
                if (_pages.TryGetValue(page.PageNumber, out PageEntry? entry))
                {
                    TrimEntry(entry);
                }
            }
            attempt.Overlay.Publishing = false;
            attempt.Failure = failure;
            attempt.Step = PublicationStep.Abandoned;
            if (ReferenceEquals(_hold, attempt))
            {
                _hold = null;
            }
            _gate = null;
        }
        inputs.ForEach(p => p.Dispose());
        attempt.DeferredReleases.Clear();
        attempt.AdmissionReleased.Set();
    }

    /// <summary>
    /// Restore <paramref name="oldImage"/> as backed by the native file once <paramref name="entry"/> is Readable with
    /// <see cref="PageEntry.NativeSource"/> == <paramref name="oldImage"/> and no owner remains (II-03 §§4.2, 5.2, 6.2;
    /// BUG-CRB-043, BUG-CRB-102). Releases any obsolete spill slot (when no spill load is in flight) and restores
    /// <see cref="ImageSource.Native"/>.
    /// </summary>
    private void RestoreNativeSourceUnderLatch(PageEntry entry, ImageId oldImage)
    {
        if (entry.State != PhysicalState.Readable || entry.NativeSource != oldImage)
        {
            return;
        }
        if (!_directory.TryGetValue(oldImage, out ImageRecord? oldRecord))
        {
            return;
        }
        if (oldRecord.Source == ImageSource.Native)
        {
            return;
        }
        if (oldRecord.Loading is { Kind: LoadKind.Spill })
        {
            return;
        }
        if (oldRecord.Owners > 0)
        {
            // Keep spill/resident backing while another active owner still retains this image so CLOCK eviction cannot
            // violate conservation; DropIfUnreferenced restores ImageSource.Native once the last owner leaves.
            return;
        }
        if (oldRecord.Spill is { } locator)
        {
            _spill!.Release(locator);
            oldRecord.Spill = null;
        }
        oldRecord.Source = ImageSource.Native;
        if (oldRecord.Ready is null && oldRecord.Loading is null)
        {
            _directory.Remove(oldRecord.Id);
        }
    }

    /// <summary>
    /// Whether <paramref name="overlay"/> holds a whole-page replacing delta (<see cref="IPageDelta.ReplacesPage"/>)
    /// for <paramref name="pageNumber"/> so rebuilding the page does not require a committed backing image.
    /// </summary>
    public bool OverlayPageReplacesBase(PrivateOverlay overlay, ulong pageNumber)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        lock (_latch)
        {
            if (_closed || overlay.Disposed || !ReferenceEquals(overlay.Cache, this))
            {
                return false;
            }
            return overlay.Pages.TryGetValue(pageNumber, out OverlayPage? page)
                && page.Deltas.Exists(static d => d.Delta.ReplacesPage);
        }
    }

    /// <summary>
    /// Replay the accepted deltas of <paramref name="overlay"/> for <paramref name="pageNumber"/> onto
    /// <paramref name="freshDecodedBase"/> using the same <see cref="IPageDelta.ReplacesPage"/> and
    /// <see cref="DeltaFootprint"/> rebase checks as <see cref="Prepare"/> (BUG-CRB-018, II-09 §§23–24).
    /// When <paramref name="failIfRebasedWithoutFootprints"/> is true and <paramref name="checkFootprints"/> is false,
    /// any concurrent commit (<c>rebased == true</c>) fails conservatively with a <see cref="RebaseConflict"/> so
    /// cross-domain footprints (e.g. stored-ciphertext <c>seen</c> vs decoded plaintext base) cannot silently clobber
    /// a sibling commit.
    /// </summary>
    public bool TryRebaseOverlayPageInto(
        PrivateOverlay overlay,
        ulong pageNumber,
        Span<byte> freshDecodedBase,
        out RebaseConflict? conflict,
        out string? failure,
        IReadOnlySet<IPageDelta>? skipDeltas = null,
        bool checkFootprints = true,
        bool failIfRebasedWithoutFootprints = false)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        conflict = null;
        failure = null;
        if (freshDecodedBase.Length != PageSize)
        {
            failure = $"Target buffer length {freshDecodedBase.Length} does not match page size {PageSize}.";
            return false;
        }

        (IPageDelta Delta, byte[]? Seen)[] deltas;
        bool rebased;
        lock (_latch)
        {
            if (_closed)
            {
                failure = "PageCache session is closed.";
                return false;
            }
            if (overlay.Disposed)
            {
                failure = "Private overlay is disposed.";
                return false;
            }
            if (!ReferenceEquals(overlay.Cache, this))
            {
                failure = "Private overlay does not belong to this PageCache.";
                return false;
            }
            if (!overlay.Pages.TryGetValue(pageNumber, out OverlayPage? overlayPage))
            {
                return true;
            }
            deltas = [.. overlayPage.Deltas];
            rebased = overlayPage.Base != CurrentImageUnderLatch(pageNumber);
        }

        int checkFrom = Array.FindLastIndex(deltas, static d => d.Delta.ReplacesPage);
        if (checkFrom >= 0 && (skipDeltas is null || !skipDeltas.Contains(deltas[checkFrom].Delta)))
        {
            freshDecodedBase.Clear();
        }
        int startIndex = Math.Max(checkFrom, 0);
        if (!checkFootprints && failIfRebasedWithoutFootprints && rebased && checkFrom < 0)
        {
            conflict = new RebaseConflict(pageNumber, startIndex, DeltaFootprint.WholePage);
            failure = $"Rebase conflict on encrypted overlay page {pageNumber}: page changed concurrently while overlay footprints were captured in stored-ciphertext domain.";
            return false;
        }
        int lastWholeAnchorIndex = -1;
        bool skippedSinceWholeAnchor = false;
        byte[]? expectedScratch = null;
        int expectedCursor = -1;
        try
        {
            for (int i = startIndex; i < deltas.Length; i++)
            {
                (IPageDelta delta, byte[]? seen) = deltas[i];
                bool isDerivedWhole = ReferenceEquals(seen, OverlayPage.DerivedWholePageSeen);
                bool isCompactable = delta.IsDeterministicWholePageCompactable;
                if (!isCompactable)
                {
                    lastWholeAnchorIndex = -1;
                    skippedSinceWholeAnchor = false;
                    expectedCursor = -1;
                }
                else if (!isDerivedWhole && seen is not null && seen.Length == PageSize && lastWholeAnchorIndex < 0 && delta.Footprint == DeltaFootprint.WholePage)
                {
                    lastWholeAnchorIndex = i;
                    skippedSinceWholeAnchor = false;
                    expectedCursor = -1;
                }
                if (skipDeltas is not null && skipDeltas.Contains(delta))
                {
                    if (lastWholeAnchorIndex >= 0)
                    {
                        skippedSinceWholeAnchor = true;
                    }
                    continue;
                }
                DeltaFootprint fp = delta.Footprint;
                if (checkFootprints && rebased && seen is not null && !fp.IsNone)
                {
                    if (isDerivedWhole)
                    {
                        if (skippedSinceWholeAnchor)
                        {
                            if (expectedCursor < 0)
                            {
                                expectedScratch ??= ArrayPool<byte>.Shared.Rent(PageSize);
                                deltas[lastWholeAnchorIndex].Seen!.AsSpan(0, PageSize).CopyTo(expectedScratch);
                                expectedCursor = lastWholeAnchorIndex;
                            }
                            Span<byte> expectedSpan = expectedScratch!.AsSpan(0, PageSize);
                            while (expectedCursor < i)
                            {
                                deltas[expectedCursor].Delta.Apply(expectedSpan);
                                expectedCursor++;
                            }
                            if (!fp.Same(expectedSpan, freshDecodedBase))
                            {
                                conflict = new RebaseConflict(pageNumber, i, fp);
                                failure = $"Rebase conflict on overlay page {pageNumber}: delta {i} ({delta.GetType().Name}, footprint {fp}) was accepted over bytes another publication changed.";
                                return false;
                            }
                        }
                    }
                    else if (!fp.Same(seen, freshDecodedBase))
                    {
                        conflict = new RebaseConflict(pageNumber, i, fp);
                        failure = $"Rebase conflict on overlay page {pageNumber}: delta {i} ({delta.GetType().Name}, footprint {fp}) was accepted over bytes another publication changed.";
                        return false;
                    }
                }
                delta.Apply(freshDecodedBase);
            }
            return true;
        }
        finally
        {
            if (expectedScratch is not null)
            {
                ArrayPool<byte>.Shared.Return(expectedScratch);
            }
        }
    }

    private static void Expect(PublicationAttempt attempt, PublicationStep step)
    {
        if (attempt.Step != step)
        {
            throw new InvalidOperationException($"The attempt is at {attempt.Step}; this step follows {step}.");
        }
    }

    /// <summary>Whether a registered view in [<paramref name="from"/>, <paramref name="toExclusive"/>) can still resolve <paramref name="pageNumber"/> (not in a lost range). Under the latch.</summary>
    private bool AnyNonLostViewUnderLatch(ulong pageNumber, ulong from, ulong toExclusive)
    {
        foreach (ulong serial in _viewSerials.Keys)
        {
            if (serial >= from && serial < toExclusive && !IsLostForViewUnderLatch(pageNumber, serial))
            {
                return true;
            }
        }
        return false;
    }

    private static PageSpan ComputeChangedSpan(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        if (before.Length != after.Length)
        {
            throw new ArgumentException($"Changed-span buffers must have equal length ({before.Length} vs {after.Length}).", nameof(after));
        }
        int length = before.Length;
        int first = before.CommonPrefixLength(after);
        if (first == length)
        {
            return new PageSpan(0, 0);
        }
        int end = length;
        if (Vector256.IsHardwareAccelerated)
        {
            while (end - first >= Vector256<byte>.Count
                && Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(before), (nuint)(end - Vector256<byte>.Count))
                    == Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(after), (nuint)(end - Vector256<byte>.Count)))
            {
                end -= Vector256<byte>.Count;
            }
        }
        while (end - first >= sizeof(ulong)
            && MemoryMarshal.Read<ulong>(before.Slice(end - sizeof(ulong), sizeof(ulong)))
                == MemoryMarshal.Read<ulong>(after.Slice(end - sizeof(ulong), sizeof(ulong))))
        {
            end -= sizeof(ulong);
        }
        int last = end - 1;
        while (last > first && before[last] == after[last])
        {
            last--;
        }
        return new PageSpan(first, last + 1);
    }

    /// <summary>
    /// Copy the stored bytes of a non-rebased overlay page's <see cref="OverlayPage.Current"/> directly into
    /// <paramref name="destination"/> (resident via zero-allocation <see cref="PagePinLease"/>, or spilled via
    /// validated <see cref="LoadFromSpill"/> without reserving an extra frame). Returns false only if no valid backing
    /// could be read, so <see cref="Prepare"/> falls back to rebuilding from base and deltas.
    /// </summary>
    private bool TryCopyOverlayCurrent(ImageId current, Memory<byte> destination)
    {
        PagePinLease lease = default;
        SpillLocator? spillLocator = null;
        ulong spillOwner = 0;
        lock (_latch)
        {
            if (!_directory.TryGetValue(current, out ImageRecord? record))
            {
                return false;
            }
            if (record.Ready is { } ready && _slots[ready.Slot].Generation == ready.Generation)
            {
                FrameSlot frame = _slots[ready.Slot];
                if (frame.State == FrameState.MutablePrivate)
                {
                    SetFrameState(frame, FrameState.Immutable);
                }
                lease = AcquireLeaseUnderLatch(frame, current, ready);
            }
            else if (record.Source == ImageSource.Spill && record.Spill is { } locator)
            {
                spillLocator = locator;
                spillOwner = record.Locker;
            }
            else
            {
                return false;
            }
        }
        if (lease.IsHeld)
        {
            try
            {
                lease.Bytes.CopyTo(destination.Span);
                return true;
            }
            finally
            {
                lease.Dispose();
            }
        }
        return spillLocator is { } loc && LoadFromSpill(current, spillOwner, loc, destination).Succeeded;
    }
}
