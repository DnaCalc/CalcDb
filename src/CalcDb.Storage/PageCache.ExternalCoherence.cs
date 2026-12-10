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
    private NativeReadCertificate? _boundExternalCertificate;
    private ulong _externalBindingGeneration;
    private long _externalInvalidationCount;
    private readonly List<(ulong InvalidationSerial, HashSet<ulong> MaterializedPages)> _externalInvalidationBoundaries = [];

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
    /// page had no materialized backing before an external invalidation retired unprotected native sources (T-LOCK-38).
    /// </summary>
    public ImageId? ResolveExternalView(ReadView view, ulong pageNumber)
    {
        ArgumentNullException.ThrowIfNull(view);
        lock (_latch)
        {
            foreach ((ulong invalidationSerial, HashSet<ulong> materializedPages) in _externalInvalidationBoundaries)
            {
                if (view.Serial < invalidationSerial && !materializedPages.Contains(pageNumber))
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

            ulong serial = Interlocked.Increment(ref _published);
            if (trackExternalState)
            {
                _externalBindingGeneration++;
                _externalInvalidationCount++;
                _externalInvalidationBoundaries.RemoveAll(b => !AnyView(0, b.InvalidationSerial));
                if (_viewCount > 0 && AnyView(0, serial))
                {
                    var materialized = new HashSet<ulong>();
                    foreach ((ulong pNum, PageEntry pe) in _pages)
                    {
                        bool currentBacked = _directory.TryGetValue(pe.Current, out ImageRecord? rec)
                            && (rec.Ready is not null || rec.Source == ImageSource.Spill);
                        if (currentBacked || pe.Versions is { Count: > 0 })
                        {
                            materialized.Add(pNum);
                        }
                    }
                    foreach ((ImageId id, ImageRecord rec) in _directory)
                    {
                        if ((rec.Ready is not null || rec.Source == ImageSource.Spill)
                            && id == CurrentImageUnderLatch(id.Page.PageNumber))
                        {
                            materialized.Add(id.Page.PageNumber);
                        }
                    }
                    _externalInvalidationBoundaries.Add((serial, materialized));
                }
                _boundExternalCertificate = protectedCertificate is { IsLive: true } && protectedCertificate.SessionIncarnation == FileIncarnation
                    ? protectedCertificate
                    : null;
            }

            var invalidated = new List<ulong>();
            var retainedSnapshot = new List<ulong>();
            var protectedPages = new List<ulong>();
            var skippedActiveLoad = new List<ulong>();

            foreach (ulong pageNumber in targets)
            {
                if (protectedCertificate is { IsLive: true }
                    && protectedCertificate.SessionIncarnation == FileIncarnation
                    && protectedCertificate.ProtectsPage(pageNumber)
                    && protectedCertificate.HasCapturedImage(CurrentImageUnderLatch(pageNumber)))
                {
                    protectedPages.Add(pageNumber);
                    continue;
                }

                PageEntry entry = GetOrCreateEntry(pageNumber);
                if (entry.State != PhysicalState.Readable || entry.ActiveLoads > 0 || entry.Publication is not null)
                {
                    skippedActiveLoad.Add(pageNumber);
                    continue;
                }
                ImageId oldCurrent = entry.Current;
                _directory.TryGetValue(oldCurrent, out ImageRecord? oldRecord);
                if (oldRecord?.Loading is not null)
                {
                    skippedActiveLoad.Add(pageNumber);
                    continue;
                }

                RetireNativeSourceUnderLatch(entry, oldCurrent, oldRecord, serial, out bool retainedForView);
                if (retainedForView)
                {
                    retainedSnapshot.Add(pageNumber);
                }
                invalidated.Add(pageNumber);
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
        out bool retainedForView)
    {
        retainedForView = false;
        bool oldBacked = oldRecord is not null && (oldRecord.Ready is not null || oldRecord.Source == ImageSource.Spill);
        bool hasViewForCurrent = AnyView(entry.CurrentFrom, ulong.MaxValue);
        if (hasViewForCurrent && oldBacked)
        {
            if (entry.Versions is null)
            {
                entry.Versions = [new PageVersion(entry.CurrentFrom, oldCurrent)];
                _historyPages.Add(entry.PageNumber);
            }
            AddOwner(oldCurrent);
            retainedForView = true;
        }
        else if (hasViewForCurrent && entry.Versions is not null)
        {
            // Keep an unbacked sentinel version at entry.CurrentFrom so views at [entry.CurrentFrom, serial)
            // receive NoSource rather than falling back to an even older version in entry.Versions.
            AddOwner(oldCurrent);
        }
        else if (entry.Versions is not null)
        {
            entry.Versions.RemoveAt(entry.Versions.Count - 1);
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
}
