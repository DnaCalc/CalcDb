namespace CalcDb.Storage;

/// <summary>
/// Result of invalidating unprotected external cache bindings on entering a new external read boundary (II-09 §22,
/// T-LOCK-37, T-LOCK-38).
/// </summary>
public sealed record ExternalInvalidationReceipt(
    ulong Generation,
    IReadOnlyList<ulong> InvalidatedPages,
    IReadOnlyList<ulong> RetainedSnapshotPages,
    IReadOnlyList<ulong> ProtectedPages,
    IReadOnlyList<ulong> SkippedActiveLoadPages,
    bool SessionClosed);

public sealed partial class PageCache
{
    private sealed record ExternalInvalidationBoundary(
        ulong InvalidationSerial,
        bool FullCache,
        HashSet<ulong> ExemptOrBackedPages,
        Dictionary<ulong, ulong> LostFromByPage);

    private NativeReadCertificate? _boundExternalCertificate;
    private ulong _externalBindingGeneration;
    private long _externalInvalidationCount;
    private readonly List<ExternalInvalidationBoundary> _externalInvalidationBoundaries = [];
    private readonly Dictionary<ulong, List<(ulong From, ulong ToExclusive)>> _lostVersionRanges = [];

    /// <summary>
    /// Monotonic generation incremented whenever unprotected external bindings are invalidated. Higher layers
    /// (<c>CalcDb.Isam</c>) compare this generation so decoded TableDefs, column mappings, index roots, and map pages
    /// from an earlier window are never reused across a boundary transition (II-09 §22, T-LOCK-37).
    /// </summary>
    public ulong ExternalBindingGeneration
    {
        get
        {
            lock (_latch)
            {
                return _externalBindingGeneration;
            }
        }
    }

    public long ExternalInvalidationCount
    {
        get
        {
            lock (_latch)
            {
                return _externalInvalidationCount;
            }
        }
    }

    public NativeReadCertificate? CurrentExternalCertificate
    {
        get
        {
            lock (_latch)
            {
                return _boundExternalCertificate;
            }
        }
    }

    /// <summary>
    /// Bind a live <see cref="NativeReadCertificate"/> to this cache so subsequent reads in the same window can verify
    /// that cached pages are covered by live native protection (II-09 §22, T-LOCK-37).
    /// </summary>
    public bool BindExternalCertificate(NativeReadCertificate certificate, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        lock (_latch)
        {
            if (_closed)
            {
                refusal = "PageCache session is closed.";
                return false;
            }
            if (!certificate.IsLive)
            {
                refusal = $"Read certificate is not live ({certificate.RevocationReason ?? certificate.ValidUntilTransition.ToString()}).";
                return false;
            }
            if (certificate.SessionIncarnation != FileIncarnation)
            {
                refusal = $"Read certificate session incarnation {certificate.SessionIncarnation} does not match cache incarnation {FileIncarnation}.";
                return false;
            }
            if (Identity is not null && certificate.FileIdentity != Identity)
            {
                refusal = $"Read certificate file identity {certificate.FileIdentity} does not match cache identity {Identity}.";
                return false;
            }
            _boundExternalCertificate = certificate;
            refusal = null;
            return true;
        }
    }

    /// <summary>
    /// Whether a cached image for <paramref name="pageNumber"/> may be reused for a new read. Requires a live
    /// <see cref="NativeReadCertificate"/> covering <paramref name="pageNumber"/> in the same file session; never
    /// substitutes file mtime, file size, sampled header hash, or local <see cref="PublishedSerial"/> (T-LOCK-37).
    /// </summary>
    public bool CanReuseExternalCachedImage(ulong pageNumber, NativeReadCertificate? certificate, out ImageId image)
    {
        lock (_latch)
        {
            if (certificate is null || !certificate.IsLive || certificate.SessionIncarnation != FileIncarnation)
            {
                image = default;
                return false;
            }
            if (!certificate.ProtectsPage(pageNumber))
            {
                image = default;
                return false;
            }
            if (_pages.TryGetValue(pageNumber, out PageEntry? entry) && entry.State != PhysicalState.Readable)
            {
                image = default;
                return false;
            }
            ImageId current = entry is null ? DefaultImage(pageNumber) : entry.Current;
            if (!certificate.HasCapturedImage(current))
            {
                image = default;
                return false;
            }
            image = current;
            return true;
        }
    }

    /// <summary>
    /// Resolve <paramref name="pageNumber"/> for an external snapshot <see cref="ReadView"/>: returns null when the
    /// page had no materialized backing before an external invalidation retired unprotected native sources (T-LOCK-38,
    /// BUG-CRB-043). Rejects views in lost serial ranges <c>[lostFrom, invalidationSerial)</c> while permitting older
    /// backed versions and pages excluded from subset or protected by an active certificate.
    /// </summary>
    public ImageId? ResolveExternalView(ReadView view, ulong pageNumber)
    {
        ArgumentNullException.ThrowIfNull(view);
        lock (_latch)
        {
            ObjectDisposedException.ThrowIf(view.Released, view);
            foreach (ExternalInvalidationBoundary boundary in _externalInvalidationBoundaries)
            {
                if (view.Serial >= boundary.InvalidationSerial)
                {
                    continue;
                }
                if (boundary.LostFromByPage.TryGetValue(pageNumber, out ulong lostFrom))
                {
                    if (view.Serial >= lostFrom)
                    {
                        return null;
                    }
                    continue;
                }
                if (boundary.FullCache && !boundary.ExemptOrBackedPages.Contains(pageNumber))
                {
                    return null;
                }
            }
            return ResolveAt(view, pageNumber);
        }
    }

    /// <summary>
    /// Pin <paramref name="pageNumber"/> under an external snapshot <see cref="ReadView"/>, returning
    /// <see cref="PinFailureKind.NoSource"/> if an unread snapshot page was overwritten/invalidated externally before
    /// its immutable bytes were retained (T-LOCK-38).
    /// </summary>
    public PinResult PinExternalView(ReadView view, ulong pageNumber, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default)
    {
        return ResolveExternalView(view, pageNumber) is { } image
            ? Pin(image, admission, cancellation)
            : new PinResult(null, PinFailureKind.NoSource, $"View {view.Serial} has no retained backing for unread page {pageNumber} across external invalidation (T-LOCK-38).");
    }

    /// <summary>
    /// Retire unprotected native-backed bindings when entering a new external read window (II-09 §22, T-LOCK-37,
    /// T-LOCK-38). Immutable owned images already retained by active <see cref="ReadView"/> snapshots are preserved
    /// in version history without revocation.
    /// </summary>
    public ExternalInvalidationReceipt InvalidateUnprotectedExternalBindings(
        NativeReadCertificate? activeCertificate,
        IReadOnlyCollection<ulong>? pages = null)
    {
        return InvalidatePagesCore(pages, activeCertificate, trackExternalState: true);
    }

    private ExternalInvalidationReceipt InvalidatePagesCore(
        IReadOnlyCollection<ulong>? pages,
        NativeReadCertificate? protectedCertificate,
        bool trackExternalState)
    {
        lock (_latch)
        {
            if (_closed)
            {
                return new ExternalInvalidationReceipt(_externalBindingGeneration, [], [], [], [], SessionClosed: true);
            }

            bool fullCache = pages is null;
            IEnumerable<ulong> targets;
            if (pages is not null)
            {
                targets = pages as ISet<ulong> ?? new HashSet<ulong>(pages);
            }
            else
            {
                var all = new HashSet<ulong>(_pages.Keys);
                foreach (ImageId id in _directory.Keys)
                {
                    all.Add(id.Page.PageNumber);
                }
                targets = all;
            }

            bool hasLiveCert = protectedCertificate is { IsLive: true } && protectedCertificate.SessionIncarnation == FileIncarnation;
            ulong serial = Interlocked.Increment(ref _published);
            if (fullCache)
            {
                _externalFullStructuralSerial = serial;
                Volatile.Write(ref _hasAnyStructuralCommit, true);
            }
            if (trackExternalState)
            {
                _externalBindingGeneration++;
                _externalInvalidationCount++;
                PruneExternalInvalidationStateUnderLatch();
                _boundExternalCertificate = hasLiveCert ? protectedCertificate : null;
            }

            var invalidated = new List<ulong>();
            var retainedSnapshot = new List<ulong>();
            var protectedPages = new List<ulong>();
            var skippedActiveLoad = new List<ulong>();

            bool recordBoundary = trackExternalState && _viewCount > 0 && AnyView(0, serial);
            HashSet<ulong>? exemptOrBacked = recordBoundary ? [] : null;
            Dictionary<ulong, ulong>? lostFromByPage = recordBoundary ? [] : null;
            HashSet<ulong>? protectedSet = fullCache && hasLiveCert ? [] : null;
            HashSet<ulong>? invalidatedSet = fullCache && hasLiveCert ? [] : null;

            foreach (ulong pageNumber in targets)
            {
                if (hasLiveCert
                    && protectedCertificate!.ProtectsPage(pageNumber)
                    && (protectedCertificate.HasCapturedImage(CurrentImageUnderLatch(pageNumber))
                        || (!protectedCertificate.CapturedPageImages.ContainsKey(pageNumber)
                            && !_pages.ContainsKey(pageNumber)
                            && !_directory.ContainsKey(DefaultImage(pageNumber)))))
                {
                    protectedPages.Add(pageNumber);
                    protectedSet?.Add(pageNumber);
                    exemptOrBacked?.Add(pageNumber);
                    continue;
                }

                PageEntry entry = GetOrCreateEntry(pageNumber);
                if (entry.State != PhysicalState.Readable || entry.ActiveLoads > 0 || entry.Publication is not null)
                {
                    skippedActiveLoad.Add(pageNumber);
                    exemptOrBacked?.Add(pageNumber);
                    continue;
                }
                ImageId oldCurrent = entry.Current;
                _directory.TryGetValue(oldCurrent, out ImageRecord? oldRecord);
                if (oldRecord?.Loading is not null)
                {
                    skippedActiveLoad.Add(pageNumber);
                    exemptOrBacked?.Add(pageNumber);
                    continue;
                }

                RetireNativeSourceUnderLatch(entry, oldCurrent, oldRecord, serial, out bool retainedForView, out ulong? lostFrom);
                entry.StructuralCommitSerial = serial;
                Volatile.Write(ref _hasAnyStructuralCommit, true);
                if (retainedForView)
                {
                    retainedSnapshot.Add(pageNumber);
                }
                if (lostFrom is { } lost)
                {
                    lostFromByPage?.Add(pageNumber, lost);
                }
                else
                {
                    exemptOrBacked?.Add(pageNumber);
                }
                invalidated.Add(pageNumber);
                invalidatedSet?.Add(pageNumber);
            }

            if (fullCache && hasLiveCert)
            {
                foreach (ulong certPage in protectedCertificate!.CapturedPageImages.Keys)
                {
                    if ((invalidatedSet is null || !invalidatedSet.Contains(certPage))
                        && protectedCertificate.ProtectsPage(certPage)
                        && protectedCertificate.HasCapturedImage(CurrentImageUnderLatch(certPage)))
                    {
                        exemptOrBacked?.Add(certPage);
                        if (protectedSet!.Add(certPage))
                        {
                            protectedPages.Add(certPage);
                        }
                    }
                }
                foreach (ExternalReferenceLink link in protectedCertificate.ProtectedReferenceSet)
                {
                    if ((invalidatedSet is null || !invalidatedSet.Contains(link.SourcePage))
                        && !protectedCertificate.CapturedPageImages.ContainsKey(link.SourcePage))
                    {
                        exemptOrBacked?.Add(link.SourcePage);
                    }
                    if ((invalidatedSet is null || !invalidatedSet.Contains(link.TargetPage))
                        && !protectedCertificate.CapturedPageImages.ContainsKey(link.TargetPage))
                    {
                        exemptOrBacked?.Add(link.TargetPage);
                    }
                }
            }

            if (recordBoundary)
            {
                _externalInvalidationBoundaries.Add(new ExternalInvalidationBoundary(
                    serial,
                    fullCache,
                    exemptOrBacked!,
                    lostFromByPage!));
            }

            return new ExternalInvalidationReceipt(
                _externalBindingGeneration,
                invalidated,
                retainedSnapshot,
                protectedPages,
                skippedActiveLoad,
                SessionClosed: false);
        }
    }

    /// <summary>
    /// Retire <paramref name="oldCurrent"/> as the native source of <paramref name="entry"/> and advance to a fresh
    /// allocation at <paramref name="serial"/>, preserving view history for registered views and keeping resident frames
    /// reclaimable once unpinned/unowned. Caller holds <see cref="_latch"/> and has verified the page is Readable with
    /// no active loads or publication.
    /// </summary>
    private void RetireNativeSourceUnderLatch(
        PageEntry entry,
        ImageId oldCurrent,
        ImageRecord? oldRecord,
        ulong serial,
        out bool retainedForView) =>
        RetireNativeSourceUnderLatch(entry, oldCurrent, oldRecord, serial, out retainedForView, out _);

    private void RetireNativeSourceUnderLatch(
        PageEntry entry,
        ImageId oldCurrent,
        ImageRecord? oldRecord,
        ulong serial,
        out bool retainedForView,
        out ulong? lostFrom)
    {
        retainedForView = false;
        lostFrom = null;
        ulong oldFrom = entry.CurrentFrom;
        bool oldBacked = oldRecord is not null && (oldRecord.Ready is not null || oldRecord.Source == ImageSource.Spill);
        bool hasViewForCurrent = AnyView(oldFrom, serial);
        if (hasViewForCurrent && oldBacked)
        {
            if (entry.Versions is null)
            {
                entry.Versions = [new PageVersion(oldFrom, oldCurrent)];
                _historyPages.Add(entry.PageNumber);
            }
            AddOwner(oldCurrent);
            retainedForView = true;
        }
        else
        {
            if (entry.Versions is not null)
            {
                entry.Versions.RemoveAt(entry.Versions.Count - 1);
            }
            if (!oldBacked)
            {
                lostFrom = oldFrom;
                if (hasViewForCurrent)
                {
                    // Record the lost interval [oldFrom, serial) without creating an unbacked owned sentinel so
                    // views in [oldFrom, serial) get NoSource instead of time-travelling to an older version while
                    // keeping PageCache conservation exact (BUG-CRB-043).
                    if (!_lostVersionRanges.TryGetValue(entry.PageNumber, out List<(ulong From, ulong ToExclusive)>? ranges))
                    {
                        ranges = [];
                        _lostVersionRanges[entry.PageNumber] = ranges;
                    }
                    ranges.Add((oldFrom, serial));
                }
            }
        }

        entry.Allocation++;
        var fresh = new ImageId(new PageObject(FileIncarnation, entry.PageNumber, entry.Allocation), 0);
        if (entry.Versions is not null)
        {
            entry.Versions.Add(new PageVersion(serial, fresh));
            if (entry.Versions.Count == 1)
            {
                entry.Versions = null;
                _historyPages.Remove(entry.PageNumber);
            }
        }
        if (oldRecord is not null)
        {
            if (oldRecord.Source == ImageSource.Native)
            {
                oldRecord.Source = ImageSource.ResidentOnly;
            }
            if (oldRecord.Owners == 0
                && oldRecord.Loading is null
                && oldRecord.Ready is { } ready
                && _slots[ready.Slot].Generation == ready.Generation
                && _slots[ready.Slot].Pins == 0
                && _slots[ready.Slot].IoReferences == 0
                && _slots[ready.Slot].Handoff == 0)
            {
                oldRecord.Ready = null;
                ReleaseFrame(ready.Slot);
                DropIfUnreferenced(oldRecord);
            }
        }
        entry.Current = fresh;
        entry.CurrentFrom = serial;
        entry.NativeSource = fresh;
    }

    private bool IsLostForViewUnderLatch(ulong pageNumber, ulong viewSerial)
    {
        if (_lostVersionRanges.TryGetValue(pageNumber, out List<(ulong From, ulong ToExclusive)>? ranges))
        {
            foreach ((ulong from, ulong toExclusive) in ranges)
            {
                if (viewSerial >= from && viewSerial < toExclusive)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void PruneExternalInvalidationStateUnderLatch()
    {
        _externalInvalidationBoundaries.RemoveAll(b => !AnyView(0, b.InvalidationSerial));
        if (_lostVersionRanges.Count == 0)
        {
            return;
        }
        List<ulong>? emptyPages = null;
        foreach ((ulong pageNumber, List<(ulong From, ulong ToExclusive)> ranges) in _lostVersionRanges)
        {
            ranges.RemoveAll(r => !AnyView(r.From, r.ToExclusive));
            if (ranges.Count == 0)
            {
                emptyPages ??= [];
                emptyPages.Add(pageNumber);
            }
        }
        if (emptyPages is not null)
        {
            foreach (ulong pageNumber in emptyPages)
            {
                _lostVersionRanges.Remove(pageNumber);
            }
        }
    }
}
