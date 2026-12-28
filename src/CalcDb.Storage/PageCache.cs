using System.Buffers.Binary;
using System.Numerics;

namespace CalcDb.Storage;

/// <summary>A native page of one file incarnation, in one allocation lifetime (II-03 §3.1). Reuse of the page number makes a new one.</summary>
public readonly record struct PageObject(ulong FileIncarnation, ulong PageNumber, ulong AllocationIncarnation);

/// <summary>One immutable image of a page object (II-03 §3.1). Serial 0 is the page object's initial native image.</summary>
public readonly record struct ImageId(PageObject Page, ulong Serial);

/// <summary>A RAM frame: its slot and the slot's generation, which advances whenever the frame is rebound (II-03 §3.1).</summary>
public readonly record struct FrameHandle(int Slot, ulong Generation);

/// <summary>How a miss is admitted (II-03 §4.3): a forward scan does not count as evidence of reuse.</summary>
public enum AdmissionClass
{
    ReuseCandidate,
    Scan,
}

/// <summary>The source of an image's bytes: the native file through ReadFullPage, or controlled effects in tests.</summary>
public interface IPageSource
{
    /// <summary>
    /// Fill <paramref name="frame"/> with the complete stored image. <paramref name="unwanted"/> fires only when no owner
    /// still wants the load; the call returns only after its native request has settled, whatever the outcome.
    /// </summary>
    PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted);

    /// <summary>
    /// Optional query for the current number of complete pages backed by this source, used when deciding whether a
    /// whole-page overwrite targets an existing page whose before-image must be preserved for live rollback.
    /// </summary>
    bool TryGetExtentPages(out ulong pageCount)
    {
        pageCount = 0;
        return false;
    }
}

/// <summary>The settled result of one load; <see cref="Detail"/> keeps the source's own record (for example a <see cref="PageReadResult"/>).</summary>
public sealed record PageLoad(bool Succeeded, string? Failure = null, object? Detail = null)
{
    public static PageLoad Complete { get; } = new(true);
}

public enum PinFailureKind
{
    /// <summary>This caller's cancellation; the shared load continues for the other owners.</summary>
    Cancelled,

    /// <summary>The load settled with a failure (a native failure, or a spill record that failed validation); every waiter of that load gets it.</summary>
    LoadFailed,

    /// <summary>Every frame is pinned or owned by I/O, a handoff or retained workspace: admission has an explicit outcome (T-PAGER-10).</summary>
    NoFrame,

    /// <summary>The waiter bound of this load is reached.</summary>
    WaiterLimit,

    /// <summary>The session no longer admits pins or publication.</summary>
    SessionClosed,

    /// <summary>
    /// The image has no valid source: the native file no longer backs it and no retained frame or spill record does
    /// (II-03 §4.2). Coherence exists so that a registered view never gets this for the image it selected.
    /// </summary>
    NoSource,
}

/// <summary>A pin, or why there is none. A value type: a cache hit allocates only its pin (task 6p9q).</summary>
public readonly record struct PinResult(PagePin? Pin, PinFailureKind? Failure, string? Detail = null)
{
    public bool Succeeded => Pin is not null;
}

/// <summary>
/// A zero-allocation value-type pin outcome (II-03 §3.3, II-15 §28, RQ-PERF-01/02, perf-pagepin-struct).
/// Dispose the result directly or transfer ownership via <see cref="TakeLease"/>.
/// </summary>
public struct PinLeaseResult : IDisposable
{
    private PagePinLease _lease;

    internal PinLeaseResult(PagePinLease lease)
    {
        _lease = lease;
        Failure = null;
        Detail = null;
    }

    internal PinLeaseResult(PinFailureKind failure, string? detail = null)
    {
        _lease = default;
        Failure = failure;
        Detail = detail;
    }

    public readonly bool Succeeded => _lease.IsHeld;

    public PinFailureKind? Failure { get; }

    public string? Detail { get; }

    public readonly ImageId Image => _lease.Image;

    public readonly FrameHandle Frame => _lease.Frame;

    public readonly ReadOnlySpan<byte> Bytes => _lease.Bytes;

    public readonly ReadOnlyMemory<byte> Memory => _lease.Memory;

    /// <summary>Move ownership of the held <see cref="PagePinLease"/> out of this result, leaving this result empty.</summary>
    public PagePinLease TakeLease() => _lease.Move();

    public void Dispose() => _lease.Dispose();
}

/// <summary>The state of a page's native source (II-03 §3.2 <c>physical_state</c>).</summary>
public enum PhysicalState
{
    /// <summary>The native file backs the page's native-source image; native loads may start.</summary>
    Readable,

    /// <summary>A publication froze the page: no new native load starts; misses wait for the writer's preservation.</summary>
    Freezing,

    /// <summary>The native source is detached: the writer may overwrite the page.</summary>
    Writing,

    /// <summary>
    /// A stopped program completed the transfer of this page's final image, which is not published: the file holds a
    /// known image no binding names, so neither the committed image nor any other is loaded from it (II-03 §6.2).
    /// </summary>
    Unpublished,

    /// <summary>An overwrite did not settle as complete: neither the old nor the new image may be reloaded from the file (II-03 §4.2).</summary>
    Uncertain,
}

/// <summary>Counters for the cache's cost vector (II-03 §7, T-PAGER-15, T-EVID-37) and the coherence transitions.</summary>
public sealed record CacheCounters
{
    public long Hits { get; init; }
    public long Misses { get; init; }
    public long CoalescedWaits { get; init; }
    public long Loads { get; init; }
    public long LoadFailures { get; init; }
    public long Probes { get; init; }
    public long Evictions { get; init; }
    public long ScanEvictions { get; init; }
    public long NoFrameOutcomes { get; init; }
    public long NoSourceOutcomes { get; init; }

    /// <summary>Misses that waited for a publication's preservation because their page was frozen (T-PAGER-08, T-LOCK-22).</summary>
    public long ParkedTargets { get; init; }

    /// <summary>Old images a publication read from the file before overwriting it (T-PAGER-18).</summary>
    public long PreservationReads { get; init; }

    public long SpillWrites { get; init; }
    public long SpillFailures { get; init; }
    public long SpillLoads { get; init; }

    /// <summary>Spill loads refused by validation (damage, identity, read failure): they never supplied a pin (T-PAGER-11).</summary>
    public long SpillRejects { get; init; }

    /// <summary>Fresh view registrations that waited for a ViewAdmissionHold (T-LOCK-19/20).</summary>
    public long AdmissionWaits { get; init; }

    /// <summary>Times a publication waited for active native loads to drain (T-PAGER-08).</summary>
    public long DrainWaits { get; init; }

    public long Publications { get; init; }

    /// <summary>Dead, superseded private/non-current ResidentOnly frames recycled before demand-allocating new blocks.</summary>
    public long PrivateFrameReuses { get; init; }

    /// <summary>Distinct resident images times the page size: shared capacity is counted once, however many pins it has.</summary>
    public long ResidentImageBytes { get; init; }

    public int ResidentImages { get; init; }
    public int PinnedFrames { get; init; }
    public int TotalPins { get; init; }
    public int ScanFrames { get; init; }
    public int LoadingFrames { get; init; }

    /// <summary>Resident frames whose image no native source backs (private revisions, preserved and history images).</summary>
    public int RetainedFrames { get; init; }

    /// <summary>Frames reserved by an edit or a publication and not yet bound to an image.</summary>
    public int ReservedFrames { get; init; }

    public int RegisteredViews { get; init; }
}

/// <summary>
/// The page cache (II-03 §§3–5; W-03/cache-algorithms and W-03/private-images-coherence): stable frame storage, an
/// image directory, load tokens that coalesce misses with independent waiters, pins, bounded CLOCK replacement with
/// scan admission; per-locker private overlays with live spill; and the coherence of registered read views with the
/// writer's overwrite of native pages (native-source permits, ViewAdmissionHold, preservation, freeze/drain/detach and
/// binding publication). One short metadata latch; no I/O, wait or callback ever runs under it.
/// </summary>
/// <remarks>
/// Every image record has one source: the native file (only while its page is <see cref="PhysicalState.Readable"/> and
/// the page's native-source image is this image), a spill record, or none but its resident frame. A frame may be
/// reclaimed only when its image stays reconstructible or nothing owns it (II-03 §4.3). Owners are the reasons to keep
/// an image beyond its pins: an overlay's current revision, a scope-before image, a view's history, a publication's
/// preservation.
/// </remarks>
public sealed partial class PageCache
{
    private const int MaxPoolSize = 64;
    private static readonly PageLoad UnexpectedLoadFailure = new(false, "The page load failed unexpectedly.");

    private const byte ClockRefBit = 0x01;
    private const byte ClockStructural = 0x02;
    private const byte ClockStructuralGrace = 0x04;

    private readonly Lock _latch = new();
    private readonly IPageSource _source;
    private readonly ISpillStore? _spill;
    private readonly FrameSlot[] _slots;
    // Compact parallel CLOCK metadata (A-04 §6.2, P5): ReferenceBit + Structural residency protection in 1 byte/slot,
    // plus a 1-bit-per-slot CLOCK candidate bitmap so TryReclaim skips retained ResidentOnly frames in O(1).
    private readonly byte[] _clockMeta;
    private readonly ulong[] _clockCandidateBits;
    private readonly int _framesPerBlock;
    private int _allocatedSlots;
    private readonly Stack<int> _free = new();
    private int _reclaimablePrivateHead = -1;
    private readonly Queue<FrameHandle> _scanOrder = new();
    private readonly Dictionary<ImageId, ImageRecord> _directory = [];
    private readonly Dictionary<ulong, PageEntry> _pages = [];
    private readonly Stack<LoadToken> _loadTokenPool = new();
    private readonly Stack<ImageRecord> _imageRecordPool = new();
    private readonly Stack<PageEntry> _pageEntryPool = new();
    private readonly HashSet<LockerId> _rollbackExtentOwners = [];
    private ulong _externalFullStructuralSerial;
    private bool _hasAnyStructuralCommit;
    private long _residentAdmissionSerial;
    private int _admissionTrackingDepth;
    private List<(long OldAdmittedSerial, ulong PageNumber)>? _trackedPreExistingEvictions;
    private readonly HashSet<LockerId> _abandonedRollbackExtentOwners = [];
    private readonly int _scanAllowance;
    private readonly int _maxWaiters;
    private int _clockHand;
    private int _spillHand;
    private bool _closed;
    private bool _ordinaryClosed;
    private ulong _nextImageSerial;
    private int _livePins, _liveTokens, _reserved, _scanFrames;
    private long _hits, _misses, _coalesced, _loads, _loadFailures, _probes, _evictions, _scanEvictions, _noFrame, _noSource;
    private long _parked, _preservationReads, _spillWrites, _spillFailures, _spillLoads, _spillRejects, _admissionWaits, _drainWaits, _publications, _privateFrameReuses;

    public PageCache(IPageSource source, ulong fileIncarnation, int pageSize, int frameCount, int framesPerBlock = 64, int? scanAllowance = null, int maxWaitersPerLoad = 64, ISpillStore? spill = null, IPageCodec? codec = null, LocalLockManager? locks = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(framesPerBlock, 1);
        _ = checked(Math.Min(framesPerBlock, frameCount) * pageSize);
        if (spill is not null && spill.PayloadSize != pageSize)
        {
            throw new ArgumentException($"The spill store holds {spill.PayloadSize}-byte payloads, not {pageSize}.", nameof(spill));
        }
        _source = source;
        Identity = source switch
        {
            IPositionedFile pf => pf.Identity,
            FilePageSource fps => fps.Identity,
            _ => null,
        };
        _spill = spill;
        Codec = codec ?? IdentityPageCodec.Instance;
        if (locks is not null)
        {
            Locks = locks;
        }
        FileIncarnation = fileIncarnation;
        PageSize = pageSize;
        _scanAllowance = scanAllowance ?? Math.Max(1, frameCount / 4);
        _maxWaiters = maxWaitersPerLoad;
        _framesPerBlock = framesPerBlock;
        _slots = new FrameSlot[frameCount];
        _clockMeta = new byte[frameCount];
        _clockCandidateBits = new ulong[(frameCount + 63) / 64];
        // Stable blocks (II-03 §3.2) are allocated lazily on demand in AllocateNextBlock() so a large frame cap
        // (e.g. 16,384 frames = 64 MiB) consumes only the blocks actually touched by small databases while never
        // moving or reallocating bytes under any pin.
    }

    public ulong FileIncarnation { get; }

    /// <summary>The underlying file identity when supplied by the source or publication target (used for stable multi-file ordering, II-08 §19).</summary>
    public FileIdentity? Identity { get; set; }

    public bool IsClosed
    {
        get
        {
            lock (_latch)
            {
                return _closed;
            }
        }
    }

    /// <summary>True when ordinary admission (new views, publications, ordinary pins) is closed while reserved cleanup I/O may remain admitted (T-LOCK-56).</summary>
    public bool IsOrdinaryAdmissionClosed
    {
        get
        {
            lock (_latch)
            {
                return _closed || _ordinaryClosed;
            }
        }
    }

    private ulong _knownExtentPages;

    /// <summary>
    /// The file's extent in pages as far as this cache's writers have allocated (W-05/growth-structural-closure): the
    /// highest page any allocation handed out, plus one, or 0 before any. A writer bounds map traversal and allocation by
    /// the larger of this and the extent it opened with, so the pages one change appended are seen by the next compile of
    /// any table of the file. It may run ahead of the file (a change that allocated and then rolled back): whether a
    /// page is appended is decided at publication from the file itself (<see cref="NativeProgram"/>).
    /// </summary>
    public ulong KnownExtentPages => Volatile.Read(ref _knownExtentPages);

    /// <summary>Raise <see cref="KnownExtentPages"/> to <paramref name="pages"/> if it is lower.</summary>
    public void NoteExtent(ulong pages)
    {
        ulong seen;
        while ((seen = Volatile.Read(ref _knownExtentPages)) < pages && Interlocked.CompareExchange(ref _knownExtentPages, pages, seen) != seen)
        {
        }
    }

    /// <summary>Clamp <see cref="KnownExtentPages"/> down to at most <paramref name="pages"/> after a live-rollback truncation (BUG-CRB-120).</summary>
    internal void ClampExtent(ulong pages)
    {
        ulong seen;
        while ((seen = Volatile.Read(ref _knownExtentPages)) > pages && Interlocked.CompareExchange(ref _knownExtentPages, pages, seen) != seen)
        {
        }
    }

    /// <summary>
    /// Whether page 1 of this file currently holds an unreturned ACCDB rolled-back-statement extent reservation from
    /// any live or abandoned locker (qualified.md R-TXN-1 TXN-STMT Open).
    /// </summary>
    public bool HasPendingRollbackExtent
    {
        get
        {
            lock (_latch)
            {
                return _rollbackExtentOwners.Count > 0 || _abandonedRollbackExtentOwners.Count > 0;
            }
        }
    }

    /// <summary>
    /// Whether any locker other than <paramref name="owner"/> (live or abandoned) holds an unreturned ACCDB
    /// rolled-back-statement extent reservation on page 1 of this file.
    /// </summary>
    public bool HasOtherRollbackExtentOwner(LockerId owner)
    {
        lock (_latch)
        {
            foreach (LockerId other in _rollbackExtentOwners)
            {
                if (other != owner)
                {
                    return true;
                }
            }
            foreach (LockerId other in _abandonedRollbackExtentOwners)
            {
                if (other != owner)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Record that <paramref name="owner"/> placed an ACCDB rollback extent reservation on page 1.</summary>
    public void RegisterRollbackExtentOwner(LockerId owner)
    {
        lock (_latch)
        {
            _abandonedRollbackExtentOwners.Remove(owner);
            _rollbackExtentOwners.Add(owner);
        }
    }

    /// <summary>Record that <paramref name="owner"/> returned its ACCDB rollback extent reservation on page 1.</summary>
    public void UnregisterRollbackExtentOwner(LockerId owner)
    {
        lock (_latch)
        {
            _rollbackExtentOwners.Remove(owner);
            _abandonedRollbackExtentOwners.Remove(owner);
        }
    }

    /// <summary>
    /// Record that <paramref name="owner"/> closed or disposed while page 1 still held its unreturned ACCDB rollback
    /// extent reservation: preserves the pending-extent guard for other lockers without retaining the coordinator, while
    /// still letting <paramref name="owner"/> finish a subsequent closing commit and unregister.
    /// </summary>
    public void AbandonRollbackExtentOwner(LockerId owner)
    {
        lock (_latch)
        {
            if (_rollbackExtentOwners.Remove(owner))
            {
                _abandonedRollbackExtentOwners.Add(owner);
            }
        }
    }

    public int PageSize { get; }

    public int FrameCount => _slots.Length;

    /// <summary>Number of frame slots backed by allocated pinned blocks so far (grows on demand up to <see cref="FrameCount"/>).</summary>
    public int AllocatedFrameCount
    {
        get
        {
            lock (_latch)
            {
                return _allocatedSlots;
            }
        }
    }

    /// <summary>Total bytes currently backed by demand-allocated pinned frame blocks.</summary>
    public long AllocatedFrameBytes
    {
        get
        {
            lock (_latch)
            {
                return (long)_allocatedSlots * PageSize;
            }
        }
    }

    /// <summary>The stored/decoded representation of each page (T-PAGER-14).</summary>
    public IPageCodec Codec { get; }

    /// <summary>The image a fresh current-view lookup of <paramref name="pageNumber"/> resolves to.</summary>
    public ImageId CurrentImage(ulong pageNumber)
    {
        lock (_latch)
        {
            return _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
        }
    }

    /// <summary>The native-source state of <paramref name="pageNumber"/> (diagnostics and tests).</summary>
    public PhysicalState StateOf(ulong pageNumber)
    {
        lock (_latch)
        {
            return _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.State : PhysicalState.Readable;
        }
    }

    /// <summary>
    /// A locally understood free/reuse transition of <paramref name="pageNumber"/> has published (T-PAGER-09): later
    /// lookups resolve to a new page object; existing pins and active registered views keep the old image.
    /// </summary>
    public void PublishReuse(ulong pageNumber)
    {
        lock (_latch)
        {
            PageEntry entry = GetOrCreateEntry(pageNumber);
            if (entry.State != PhysicalState.Readable || entry.ActiveLoads > 0 || entry.Publication is not null)
            {
                throw new InvalidOperationException($"Page {pageNumber} is busy (state={entry.State}, activeLoads={entry.ActiveLoads}, publication={entry.Publication is not null}).");
            }
            ImageId oldCurrent = entry.Current;
            _directory.TryGetValue(oldCurrent, out ImageRecord? oldRecord);
            if (oldRecord?.Loading is not null)
            {
                throw new InvalidOperationException($"Page {pageNumber} has an active load in progress.");
            }
            ulong serial = _viewCount > 0 ? Interlocked.Increment(ref _published) : _published;
            RetireNativeSourceUnderLatch(entry, oldCurrent, oldRecord, serial, out _);
        }
    }

    /// <summary>The holder of the most recent lock conflict observed on this cache (R-LOCK-3 / r-q50-jk44-ddl-vis/vis-cross-conflict-accdb, vis-two-ado-txn-accdb).</summary>
    public LockerId? LastConflictHolder { get; set; }

    /// <summary>
    /// Optional hook invoked right after a write lock is acquired on <see cref="Locks"/> and before optimistic row
    /// comparison or mutation reads the locked pages, so cross-session disk writes can refresh stale clean pages.
    /// </summary>
    public Action<PageCache, IReadOnlyList<LockResource>>? OnWriteLockAcquired { get; set; }

    /// <summary>
    /// Advance the current image of <paramref name="pages"/> (or every resident page when null) so fresh
    /// <see cref="Pin(ulong, AdmissionClass, CancellationToken)"/> calls reload from the native file
    /// (R-LOCK-3 / r-q50-jk44-ddl-vis: DBEngine.Idle(dbRefreshCache) and cross-session write rebase).
    /// Unpinned, unowned frames are reclaimed immediately; pinned or view-retained images stay valid for their holders.
    /// Returns the <see cref="ExternalInvalidationReceipt"/> so callers can re-queue any
    /// <see cref="ExternalInvalidationReceipt.SkippedActiveLoadPages"/> (BUG-CRB-068).
    /// </summary>
    public ExternalInvalidationReceipt RefreshFromFile(IReadOnlyCollection<ulong>? pages = null) =>
        InvalidatePagesCore(pages, protectedCertificate: null, trackExternalState: false);

    /// <summary>
    /// Advance the current image of every resident clean/active page whose 32-bit page number satisfies
    /// <paramref name="predicate"/> in <c>O(ResidentFrames)</c> time instead of materializing full usage-map page sets
    /// (A-04 §6.2, O1, P16). Snapshots candidate resident page numbers under <c>_latch</c> and evaluates
    /// <paramref name="predicate"/> strictly outside <c>_latch</c> so predicates that pin/inspect map pages never
    /// perform I/O or wait under the cache latch.
    /// </summary>
    public ExternalInvalidationReceipt RefreshCleanFramesMatching(Func<uint, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        List<uint>? residentCandidates = null;
        ulong gen;
        lock (_latch)
        {
            if (_closed)
            {
                return new ExternalInvalidationReceipt(_externalBindingGeneration, [], [], [], [], SessionClosed: true);
            }
            gen = _externalBindingGeneration;
            for (int i = 0; i < _allocatedSlots; i++)
            {
                FrameSlot slot = _slots[i];
                if (slot.State is not (FrameState.Immutable or FrameState.Loading or FrameState.SpillInFlight)
                    || slot.Record is not { } record)
                {
                    continue;
                }
                ulong pageNumber = record.Id.Page.PageNumber;
                if (pageNumber > uint.MaxValue)
                {
                    continue;
                }
                ImageId current = _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
                if (record.Id == current)
                {
                    (residentCandidates ??= []).Add((uint)pageNumber);
                }
            }
        }
        if (residentCandidates is null)
        {
            return new ExternalInvalidationReceipt(gen, [], [], [], [], SessionClosed: false);
        }
        List<ulong>? matched = null;
        for (int i = 0; i < residentCandidates.Count; i++)
        {
            uint pageNumber = residentCandidates[i];
            if (predicate(pageNumber))
            {
                (matched ??= []).Add(pageNumber);
            }
        }
        if (matched is null)
        {
            return new ExternalInvalidationReceipt(gen, [], [], [], [], SessionClosed: false);
        }
        return InvalidatePagesCore(matched, protectedCertificate: null, trackExternalState: false);
    }

    /// <summary>True when the current committed image of <paramref name="pageNumber"/> is resident in a cache frame.</summary>
    public bool IsPageResident(ulong pageNumber)
    {
        lock (_latch)
        {
            ImageId current = _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
            return _directory.TryGetValue(current, out ImageRecord? record) && record.Ready.HasValue;
        }
    }

    /// <summary>True once any page in this cache has received a structural commit or external invalidation.</summary>
    public bool HasAnyStructuralCommit => Volatile.Read(ref _hasAnyStructuralCommit);

    /// <summary>
    /// Highest publication/invalidation serial at which <paramref name="pageNumber"/> received a structural commit
    /// (at least one delta with <see cref="IPageDelta.PreservesTableDefMapLocators"/> equal to <see langword="false"/>)
    /// or external refresh invalidation, or 0 when none has occurred. O(1) and allocation-free.
    /// </summary>
    public ulong StructuralCommitSerial(ulong pageNumber)
    {
        if (!Volatile.Read(ref _hasAnyStructuralCommit))
        {
            return 0;
        }
        lock (_latch)
        {
            ulong pageSerial = _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.StructuralCommitSerial : 0;
            return pageSerial >= _externalFullStructuralSerial ? pageSerial : _externalFullStructuralSerial;
        }
    }

    /// <summary>Token returned by <see cref="BeginAdmissionTracking"/> and closed by <see cref="EndAdmissionTrackingAndCollect"/>.</summary>
    public readonly record struct ResidentAdmissionScope(long AdmissionBefore, int EvictionHistoryStart);

    /// <summary>Monotonic serial incremented each time a previously unresident page becomes resident in a cache frame.</summary>
    public long ResidentAdmissionSerial => Volatile.Read(ref _residentAdmissionSerial);

    /// <summary>
    /// Begin an execution-scoped residency tracking window (Wave 17B): records the current admission serial and
    /// activates pre-existing eviction logging so pages that were already resident before this scope are distinguished
    /// from pages that became resident during the scope even under cache pressure. Zero-allocation on steady-state runs.
    /// </summary>
    public ResidentAdmissionScope BeginAdmissionTracking()
    {
        lock (_latch)
        {
            _admissionTrackingDepth++;
            return new ResidentAdmissionScope(_residentAdmissionSerial, _trackedPreExistingEvictions?.Count ?? 0);
        }
    }

    /// <summary>
    /// End a tracking window started by <see cref="BeginAdmissionTracking"/> and, when <paramref name="collect"/> is
    /// <see langword="true"/>, collect currently resident, reclaimable, unowned, native-backed current page numbers
    /// that were unresident at scope start and became resident during the scope (excluding <paramref name="excludedPages"/>
    /// and any page that was already resident at scope start and merely evicted/reloaded). Bounded to
    /// <c>_slots[0.._allocatedSlots)</c> under <c>_latch</c>.
    /// </summary>
    public List<ulong>? EndAdmissionTrackingAndCollect(
        ResidentAdmissionScope scope,
        bool collect,
        IReadOnlyCollection<ulong>? excludedPages = null)
    {
        lock (_latch)
        {
            List<ulong>? admitted = null;
            if (collect && !_closed && _viewSerials.Count == 0 && _residentAdmissionSerial != scope.AdmissionBefore)
            {
                HashSet<ulong>? evictedPreExisting = null;
                if (_trackedPreExistingEvictions is { Count: > 0 } evictions && scope.EvictionHistoryStart < evictions.Count)
                {
                    for (int ei = scope.EvictionHistoryStart; ei < evictions.Count; ei++)
                    {
                        (long oldSerial, ulong evictedPage) = evictions[ei];
                        if (oldSerial <= scope.AdmissionBefore)
                        {
                            (evictedPreExisting ??= []).Add(evictedPage);
                        }
                    }
                }
                for (int i = 0; i < _allocatedSlots; i++)
                {
                    FrameSlot slot = _slots[i];
                    if (slot.State != FrameState.Immutable
                        || slot.AdmittedSerial <= scope.AdmissionBefore
                        || slot.Record is not { } record
                        || record.Ready is not { } ready
                        || ready.Slot != i
                        || ready.Generation != slot.Generation
                        || record.Owners != 0
                        || record.Source != ImageSource.Native
                        || !Reclaimable(i))
                    {
                        continue;
                    }
                    ulong pageNumber = record.Id.Page.PageNumber;
                    ImageId current = _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
                    if (current != record.Id)
                    {
                        continue;
                    }
                    if (excludedPages is not null && excludedPages.Contains(pageNumber))
                    {
                        continue;
                    }
                    if (evictedPreExisting is not null && evictedPreExisting.Contains(pageNumber))
                    {
                        continue;
                    }
                    (admitted ??= []).Add(pageNumber);
                }
            }
            if (_admissionTrackingDepth > 0)
            {
                _admissionTrackingDepth--;
                if (_admissionTrackingDepth == 0)
                {
                    _trackedPreExistingEvictions?.Clear();
                }
            }
            return admitted;
        }
    }

    private void MarkFrameAdmittedLocked(FrameSlot frame)
    {
        long admittedSerial = _residentAdmissionSerial + 1;
        Volatile.Write(ref _residentAdmissionSerial, admittedSerial);
        frame.AdmittedSerial = admittedSerial;
    }

    /// <summary>
    /// Reclaim resident, unpinned, unowned native-backed frames for <paramref name="pages"/> without advancing
    /// <see cref="CurrentImage"/> or disturbing active <see cref="ReadView"/> coherence. No-op when any
    /// <see cref="ReadView"/> is active or when a page is unresident, pinned, owned, or not backed by the native file.
    /// </summary>
    public void EvictUnpinnedCleanFramesIfNoActiveViews(IReadOnlyCollection<ulong> pages)
    {
        if (pages.Count == 0)
        {
            return;
        }
        lock (_latch)
        {
            if (_closed || _viewSerials.Count > 0)
            {
                return;
            }
            foreach (ulong pageNumber in pages)
            {
                ImageId current = _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
                if (!_directory.TryGetValue(current, out ImageRecord? record)
                    || record.Ready is not { } ready
                    || record.Owners != 0
                    || record.Source != ImageSource.Native)
                {
                    continue;
                }
                int slot = ready.Slot;
                if (!Reclaimable(slot))
                {
                    continue;
                }
                _free.Push(Evict(slot));
            }
        }
    }

    /// <summary>
    /// Close ordinary admission (new views, publications, ordinary pins) while keeping reserved cleanup I/O and the
    /// owning resolution attempt alive until teardown completes (II-09 §31, T-LOCK-56).
    /// </summary>
    public void CloseOrdinaryAdmission()
    {
        lock (_latch)
        {
            _ordinaryClosed = true;
        }
    }

    /// <summary>Stop admitting pins, views and publication. Loads in progress settle and are not published (T-PAGER-15).</summary>
    public void Close()
    {
        lock (_latch)
        {
            _closed = true;
            _ordinaryClosed = true;
        }
    }

    /// <summary>
    /// PinPage (II-03 §4.1) for the current image of <paramref name="pageNumber"/>. This is a fresh selection of the
    /// current view: if the page's current image lost its source to a publication in progress, it waits for that
    /// publication's binding change (II-09 §12) and pins the new current image.
    /// </summary>
    public PinResult Pin(ulong pageNumber, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default)
    {
        while (true)
        {
            ImageId selected = CurrentImage(pageNumber);
            PinResult result = Pin(selected, admission, cancellation);
            if (result.Failure != PinFailureKind.NoSource)
            {
                return result;
            }
            if (CurrentImage(pageNumber) != selected)
            {
                if (cancellation.IsCancellationRequested)
                {
                    return new PinResult(null, PinFailureKind.Cancelled);
                }
                continue;
            }
            if (!WaitForPublication(pageNumber, cancellation))
            {
                if (CurrentImage(pageNumber) != selected)
                {
                    if (cancellation.IsCancellationRequested)
                    {
                        return new PinResult(null, PinFailureKind.Cancelled);
                    }
                    continue;
                }
                return result;
            }
        }
    }

    public PinResult Pin(ImageId target, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default)
    {
        PinCore(target, admission, allowWhenOrdinaryClosed: false, asLease: false, out PagePin? pin, out _, out PinFailureKind? failure, out string? detail, cancellation);
        return pin is not null ? new PinResult(pin, null) : new PinResult(null, failure, detail);
    }

    /// <summary>
    /// Zero-allocation value-type PinPage (II-03 §4.1, perf-pagepin-struct) for the current image of
    /// <paramref name="pageNumber"/>. Mirrors <see cref="Pin(ulong, AdmissionClass, CancellationToken)"/> without
    /// allocating a heap <see cref="PagePin"/> on steady-state hits or uncontended misses.
    /// </summary>
    public PinLeaseResult PinLease(ulong pageNumber, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default)
    {
        while (true)
        {
            ImageId selected = CurrentImage(pageNumber);
            PinLeaseResult result = PinLease(selected, admission, cancellation);
            if (result.Failure != PinFailureKind.NoSource)
            {
                return result;
            }
            if (CurrentImage(pageNumber) != selected)
            {
                if (cancellation.IsCancellationRequested)
                {
                    return new PinLeaseResult(PinFailureKind.Cancelled);
                }
                continue;
            }
            if (!WaitForPublication(pageNumber, cancellation))
            {
                if (CurrentImage(pageNumber) != selected)
                {
                    if (cancellation.IsCancellationRequested)
                    {
                        return new PinLeaseResult(PinFailureKind.Cancelled);
                    }
                    continue;
                }
                return result;
            }
        }
    }

    /// <summary>Zero-allocation value-type PinPage for a specific <see cref="ImageId"/> (II-03 §4.1, perf-pagepin-struct).</summary>
    public PinLeaseResult PinLease(ImageId target, AdmissionClass admission = AdmissionClass.ReuseCandidate, CancellationToken cancellation = default)
    {
        PinCore(target, admission, allowWhenOrdinaryClosed: false, asLease: true, out _, out PagePinLease lease, out PinFailureKind? failure, out string? detail, cancellation);
        return lease.IsHeld ? new PinLeaseResult(lease) : new PinLeaseResult(failure!.Value, detail);
    }

    internal PinResult PinForResolution(ImageId target)
    {
        PinCore(target, AdmissionClass.ReuseCandidate, allowWhenOrdinaryClosed: true, asLease: false, out PagePin? pin, out _, out PinFailureKind? failure, out string? detail, CancellationToken.None);
        return pin is not null ? new PinResult(pin, null) : new PinResult(null, failure, detail);
    }

    private void PinCore(
        ImageId target,
        AdmissionClass admission,
        bool allowWhenOrdinaryClosed,
        bool asLease,
        out PagePin? pin,
        out PagePinLease lease,
        out PinFailureKind? failure,
        out string? detail,
        CancellationToken cancellation)
    {
        pin = null;
        lease = default;
        failure = null;
        detail = null;
        int preferredSlot = -1;
        for (int attempt = 0; ; attempt++)
        {
            LoadToken? token = null;
            bool lead = false;
            int pressure = -1;
            lock (_latch)
            {
                if (_closed || (!allowWhenOrdinaryClosed && _ordinaryClosed))
                {
                    failure = PinFailureKind.SessionClosed;
                    return;
                }
                _directory.TryGetValue(target, out ImageRecord? record);
                if (record?.Ready is { } ready && _slots[ready.Slot].Generation == ready.Generation)
                {
                    _hits++;
                    FrameSlot hit = _slots[ready.Slot];
                    if (admission == AdmissionClass.ReuseCandidate)
                    {
                        if (hit.Class == AdmissionClass.Scan)
                        {
                            SetFrameClass(hit, AdmissionClass.ReuseCandidate); // a reuse after a scan is evidence of reuse
                        }
                        MarkReferenced(ready.Slot);
                    }
                    else if ((_clockMeta[ready.Slot] & ClockStructural) != 0)
                    {
                        MarkReferenced(ready.Slot);
                    }
                    if (hit.State == FrameState.MutablePrivate)
                    {
                        SetFrameState(hit, FrameState.Immutable); // a private image exposed to a reader is sealed (II-03 §5.1)
                    }
                    if (asLease)
                    {
                        lease = AcquireLeaseUnderLatch(hit, target, ready);
                    }
                    else
                    {
                        if (hit.Pins == 0)
                        {
                            ClearClockCandidate(ready.Slot);
                            UnlistReclaimablePrivate(ready.Slot, hit);
                        }
                        hit.Pins++;
                        _livePins++;
                        pin = new PagePin(this, target, ready, hit.Backing);
                    }
                    return;
                }
                if (record?.Loading is { } loading)
                {
                    if (loading.Waiters >= _maxWaiters)
                    {
                        failure = PinFailureKind.WaiterLimit;
                        return;
                    }
                    loading.Waiters++;
                    loading.Wanted++;
                    loading.EnsureDone();
                    _coalesced++;
                    token = loading;
                }
                else
                {
                    LoadKind kind;
                    PageEntry? entry = null;
                    if (record is { Source: ImageSource.Spill })
                    {
                        kind = LoadKind.Spill;
                    }
                    else if (record is { Source: ImageSource.ResidentOnly })
                    {
                        _noSource++;
                        failure = PinFailureKind.NoSource;
                        detail = $"Image {target} is retained by an owner but has neither a frame nor a spill record.";
                        return;
                    }
                    else
                    {
                        _pages.TryGetValue(target.Page.PageNumber, out entry);
                        ImageId? native = entry is null ? DefaultImage(target.Page.PageNumber) : entry.NativeSource;
                        if (native != target)
                        {
                            _noSource++;
                            failure = PinFailureKind.NoSource;
                            detail = $"The file does not back image {target} and no retained backing exists.";
                            return;
                        }
                        // Freezing keeps the native-source image named but starts no native load: the miss parks as a
                        // pending target that the writer's preservation adopts (II-03 §4.2, T-LOCK-22).
                        kind = entry is { State: PhysicalState.Freezing } ? LoadKind.Parked : LoadKind.Native;
                    }
                    if (attempt == 0)
                    {
                        _misses++;
                    }
                    int? reserved = null;
                    if (preferredSlot >= 0)
                    {
                        int hint = preferredSlot;
                        preferredSlot = -1;
                        if (hint < _allocatedSlots && Reclaimable(hint))
                        {
                            reserved = Evict(hint);
                        }
                    }
                    reserved ??= ReserveFrame(admission);
                    if (reserved is null)
                    {
                        pressure = attempt < _slots.Length ? BeginPressureSpill() : -1;
                        if (pressure < 0)
                        {
                            reserved = TryReclaimLinearFallback();
                            if (reserved is not null)
                            {
                                bool needUnwantedFb = kind == LoadKind.Native && cancellation.CanBeCanceled;
                                token = InstallLoad(target, record, entry, reserved.Value, admission, kind, needUnwantedFb);
                                lead = kind != LoadKind.Parked;
                            }
                            else
                            {
                                _noFrame++;
                                failure = PinFailureKind.NoFrame;
                                detail = $"All {_slots.Length} frames are pinned, owned by I/O or a handoff, or hold retained images with no spill path.";
                                return;
                            }
                        }
                    }
                    else
                    {
                        bool needUnwanted = kind == LoadKind.Native && cancellation.CanBeCanceled;
                        token = InstallLoad(target, record, entry, reserved.Value, admission, kind, needUnwanted);
                        lead = kind != LoadKind.Parked;
                    }
                }
            }
            if (pressure >= 0)
            {
                SpillWriteResult spilled = SpillCore(pressure);
                if (!spilled.Succeeded)
                {
                    failure = PinFailureKind.NoFrame;
                    detail = $"A retained image could not be spilled to free a frame: {spilled.Failure}";
                    return;
                }
                preferredSlot = pressure;
                continue;
            }
            if (lead)
            {
                Lead(token!, asLease, out pin, out lease, out failure, out detail, cancellation);
            }
            else
            {
                Wait(token!, asLease, out pin, out lease, out failure, out detail, cancellation);
            }
            return;
        }
    }

    /// <summary>Install a load token for a miss under the latch: the native-source permit (II-03 §4.2) is counted here.</summary>
    private LoadToken InstallLoad(ImageId target, ImageRecord? record, PageEntry? entry, int slot, AdmissionClass admission, LoadKind kind, bool needUnwanted)
    {
        FrameSlot frame = _slots[slot];
        SetFrameStateAndClass(frame, FrameState.Loading, admission);
        frame.IoReferences = 1;
        var handle = new FrameHandle(slot, frame.Generation);
        LoadToken token;
        if (_loadTokenPool.TryPop(out LoadToken? pooled))
        {
            pooled.Reset(this, target, handle, kind);
            token = pooled;
        }
        else
        {
            token = new LoadToken(this, target, handle, kind);
        }
        token.Wanted = 1;
        token.LeaderWants = kind != LoadKind.Parked;
        token.Waiters = kind == LoadKind.Parked ? 1 : 0;
        if (kind == LoadKind.Parked)
        {
            token.EnsureDone();
        }
        if (needUnwanted)
        {
            token.EnsureUnwanted();
        }
        if (record is null)
        {
            record = RentImageRecord(target, ImageSource.Native);
            _directory[target] = record;
        }
        record.Loading = token;
        frame.Record = record;
        token.Spill = record.Spill;
        token.SpillOwner = record.Locker;
        _liveTokens++;
        if (kind == LoadKind.Native)
        {
            (entry ?? GetOrCreateEntry(target.Page.PageNumber)).ActiveLoads++;
        }
        else if (kind == LoadKind.Parked)
        {
            _parked++;
        }
        return token;
    }

    private void Lead(
        LoadToken token,
        bool asLease,
        out PagePin? pin,
        out PagePinLease lease,
        out PinFailureKind? failure,
        out string? detail,
        CancellationToken cancellation)
    {
        FrameSlot frame = _slots[token.Frame.Slot];
        PageLoad load = UnexpectedLoadFailure;
        Exception? unhandled = null;
        pin = null;
        lease = default;
        failure = null;
        detail = null;
        try
        {
            if (token.Kind == LoadKind.Spill)
            {
                // A spill-source permit: the record stays live while it is read, because its image record is loading.
                load = LoadFromSpill(token.Image, token.SpillOwner, token.Spill!.Value, frame.Backing);
            }
            else if (cancellation.CanBeCanceled)
            {
                using (cancellation.Register(static state => ((LoadToken)state!).UnwantLeader(), token))
                {
                    // The read runs on the leading caller's thread, outside the latch; its waiters retain the token.
                    load = _source.Load(token.Image, frame.Backing, token.UnwantedToken);
                }
            }
            else
            {
                // Non-cancelable leader keeps Wanted >= 1 for the entire load, so unwanted can never fire (W-03, tgpb).
                load = _source.Load(token.Image, frame.Backing, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            unhandled = ex;
            load = new PageLoad(false, ex.Message);
        }
        finally
        {
            ManualResetEventSlim? done = null;
            bool pooled = false;
            try
            {
                lock (_latch)
                {
                    CompleteLoad(token, load, retainedOnly: false, asLease, out pin, out lease);
                    // A leader that cancelled itself receives Cancelled even if the source honored unwanted and
                    // failed the load, while non-cancelled waiters still observe token.Failure (II-03 §4.1, T-PAGER-05).
                    bool leaderWanted = token.LeaderWants;
                    failure = !leaderWanted ? PinFailureKind.Cancelled : token.Failure;
                    detail = !leaderWanted ? null : token.FailureDetail;
                    done = token.Done;
                    if (token.CanPool && _loadTokenPool.Count < MaxPoolSize)
                    {
                        token.ClearForPool();
                        _loadTokenPool.Push(token);
                        pooled = true;
                    }
                }
            }
            finally
            {
                if (!pooled)
                {
                    (done ?? token.ReadDoneVolatile())?.Set();
                }
            }
        }
        if (unhandled is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(unhandled).Throw();
        }
        if (asLease ? lease.IsHeld : pin is not null)
        {
            failure = null;
            detail = null;
            return;
        }
        failure ??= PinFailureKind.Cancelled;
    }

    private PageLoad LoadFromSpill(ImageId image, ulong owner, SpillLocator locator, Memory<byte> frame)
    {
        SpillReadResult read = _spill!.Read(locator, new SpillRecordIdentity(owner, image, SpillRecordIdentity.StoredPage), frame);
        lock (_latch)
        {
            _spillLoads++;
            if (read.Status != SpillReadStatus.Valid)
            {
                _spillRejects++;
            }
        }
        return read.Status == SpillReadStatus.Valid ? PageLoad.Complete : new PageLoad(false, $"Spill record of {image}: {read.Status}. {read.Detail}", read);
    }

    /// <summary>
    /// Settle a load under the latch: publish the image or fail the token, release the native-source permit, and keep
    /// the handoff reference for attached waiters. <paramref name="retainedOnly"/> marks a writer's preservation read:
    /// the image will have no native source once the page is detached.
    /// </summary>
    private void CompleteLoad(LoadToken token, PageLoad load, bool retainedOnly) =>
        CompleteLoad(token, load, retainedOnly, asLease: false, out _, out _);

    private void CompleteLoad(LoadToken token, PageLoad load, bool retainedOnly, bool asLease, out PagePin? pin, out PagePinLease lease)
    {
        int slot = token.Frame.Slot;
        FrameSlot frame = _slots[slot];
        ImageRecord record = frame.Record!;
        pin = null;
        lease = default;
        _loads++;
        frame.IoReferences = 0;
        if (token.Kind == LoadKind.Native)
        {
            SettleNativePermit(token.Image.Page.PageNumber);
        }
        bool publish = load.Succeeded && !_closed && frame.Generation == token.Frame.Generation;
        if (!publish)
        {
            _loadFailures++;
            if (ReferenceEquals(record.Loading, token))
            {
                record.Loading = null;
                DropIfUnreferenced(record);
            }
            ReleaseFrame(slot);
            token.Fail(load.Succeeded ? (_closed ? PinFailureKind.SessionClosed : PinFailureKind.LoadFailed) : PinFailureKind.LoadFailed, load.Failure ?? "The session closed before the load could publish.");
        }
        else
        {
            SetFrameState(frame, FrameState.Immutable);
            bool structural = IsStructuralPage(token.Image.Page.PageNumber, frame.Backing.Span);
            if (structural && frame.Class == AdmissionClass.Scan)
            {
                // Structural pages (Header, Page 1, 0x05 bitmaps, TableDef, UsageMap, B-tree interior Level >= 1)
                // stay protected from sequential scan eviction (A-04 §6.2, P5).
                SetFrameClass(frame, AdmissionClass.ReuseCandidate);
            }
            byte meta = frame.Class == AdmissionClass.ReuseCandidate ? ClockRefBit : (byte)0;
            if (structural)
            {
                meta |= ClockStructural | ClockStructuralGrace | ClockRefBit;
            }
            _clockMeta[slot] = meta;
            frame.ReferenceBit = (meta & ClockRefBit) != 0;
            if (frame.Class == AdmissionClass.Scan)
            {
                EnqueueScanOrder(token.Frame);
            }
            record.Loading = null;
            record.Ready = token.Frame;
            MarkFrameAdmittedLocked(frame);
            if (retainedOnly && record.Source == ImageSource.Native)
            {
                record.Source = ImageSource.ResidentOnly;
            }
            // Install handoff references and the leader pin before final eligibility evaluation so a handoff- or
            // pin-protected frame never enters the CLOCK candidate bitmap or private recycling list prematurely.
            frame.Handoff = token.Waiters;
            if (token.LeaderWants)
            {
                if (asLease)
                {
                    lease = AcquireLeaseUnderLatch(frame, token.Image, token.Frame);
                }
                else
                {
                    if (frame.Pins == 0)
                    {
                        ClearClockCandidate(slot);
                        UnlistReclaimablePrivate(slot, frame);
                    }
                    frame.Pins++;
                    _livePins++;
                    pin = new PagePin(this, token.Image, token.Frame, frame.Backing);
                }
            }
            DropIfUnreferenced(record); // a spill record whose last owner left during the load is released now
            token.Succeed();
        }
        _liveTokens--;
    }

    private void Wait(
        LoadToken token,
        bool asLease,
        out PagePin? pin,
        out PagePinLease lease,
        out PinFailureKind? failure,
        out string? detail,
        CancellationToken cancellation)
    {
        pin = null;
        lease = default;
        failure = null;
        detail = null;
        try
        {
            token.Done!.Wait(cancellation);
        }
        catch (OperationCanceledException)
        {
            lock (_latch)
            {
                token.Waiters--;
                if (token.Completed && token.Failure is null)
                {
                    FrameSlot cancelledFrame = _slots[token.Frame.Slot];
                    cancelledFrame.Handoff--;
                    if (cancelledFrame.Handoff == 0 && cancelledFrame.Pins == 0 && cancelledFrame.State == FrameState.Immutable)
                    {
                        MarkClockCandidateIfEligible(token.Frame.Slot, cancelledFrame);
                    }
                }
                else
                {
                    token.Wanted--;
                    if (token.Wanted == 0)
                    {
                        token.CancelUnwanted();
                    }
                }
            }
            failure = PinFailureKind.Cancelled;
            return;
        }
        lock (_latch)
        {
            token.Waiters--;
            if (token.Failure is { } kind)
            {
                failure = kind;
                detail = token.FailureDetail;
                return;
            }
            FrameSlot frame = _slots[token.Frame.Slot];
            frame.Handoff--;
            if (asLease)
            {
                lease = AcquireLeaseUnderLatch(frame, token.Image, token.Frame);
            }
            else
            {
                if (frame.Pins == 0)
                {
                    ClearClockCandidate(token.Frame.Slot);
                    UnlistReclaimablePrivate(token.Frame.Slot, frame);
                }
                frame.Pins++;
                _livePins++;
                pin = new PagePin(this, token.Image, token.Frame, frame.Backing);
            }
        }
    }

    private void Unwant(LoadToken token, bool leader)
    {
        lock (_latch)
        {
            if (token.Completed)
            {
                return;
            }
            if (leader)
            {
                token.LeaderWants = false;
            }
            token.Wanted--;
            if (token.Wanted == 0)
            {
                token.CancelUnwanted();
            }
        }
    }

    private PagePinLease AcquireLeaseUnderLatch(FrameSlot frame, ImageId image, FrameHandle handle)
    {
        if (frame.Pins == 0)
        {
            ClearClockCandidate(handle.Slot);
            UnlistReclaimablePrivate(handle.Slot, frame);
        }
        frame.Pins++;
        _livePins++;
        ulong free = ~frame.LeaseMask;
        if (free != 0)
        {
            int start = frame.NextLeaseBit;
            int offset = BitOperations.TrailingZeroCount(BitOperations.RotateRight(free, start));
            int bit = (start + offset) & 63;
            frame.LeaseMask |= 1UL << bit;
            frame.NextLeaseBit = (bit + 1) & 63;
            return new PagePinLease(this, image, handle, frame.Backing, (byte)(bit + 1));
        }
        // More than 64 concurrent leases on one frame: fall back to a tracked PagePin handle so refcount safety stays exact.
        return new PagePinLease(new PagePin(this, image, handle, frame.Backing));
    }

    internal void Unpin(FrameHandle handle)
    {
        lock (_latch)
        {
            FrameSlot frame = _slots[handle.Slot];
            if (frame.Generation != handle.Generation || frame.Pins <= BitOperations.PopCount(frame.LeaseMask))
            {
                throw new InvalidOperationException("A pin was released twice or after its frame was rebound.");
            }
            frame.Pins--;
            _livePins--;
            if (frame.Pins == 0)
            {
                MarkClockCandidateIfEligible(handle.Slot, frame);
            }
        }
    }

    internal void UnpinLease(FrameHandle handle, byte leaseBit)
    {
        lock (_latch)
        {
            FrameSlot frame = _slots[handle.Slot];
            if (leaseBit is < 1 or > 64)
            {
                throw new InvalidOperationException("A pin lease handle is invalid.");
            }
            ulong mask = 1UL << (leaseBit - 1);
            if (frame.Generation != handle.Generation || frame.Pins == 0 || (frame.LeaseMask & mask) == 0)
            {
                throw new InvalidOperationException("A pin lease was released twice or after its frame was rebound.");
            }
            frame.LeaseMask &= ~mask;
            frame.Pins--;
            _livePins--;
            if (frame.Pins == 0)
            {
                MarkClockCandidateIfEligible(handle.Slot, frame);
            }
        }
    }

    /// <summary>Copy the decoded representation of a pinned image into <paramref name="decoded"/> (II-03 §1.2): the shared frame is never transformed in place.</summary>
    public void Decode(PagePin pin, Span<byte> decoded)
    {
        ArgumentNullException.ThrowIfNull(pin);
        Codec.Decode(pin.Image.Page.PageNumber, pin.Bytes, decoded);
    }

    /// <summary>Copy the decoded representation of a leased image into <paramref name="decoded"/> (II-03 §1.2, perf-pagepin-struct).</summary>
    public void Decode(in PagePinLease pin, Span<byte> decoded) =>
        Codec.Decode(pin.Image.Page.PageNumber, pin.Bytes, decoded);

    /// <summary>
    /// SpillImage (II-03 §5.2) for a resident image that no native source backs (a private revision, a preserved or
    /// history image). A private image is sealed first. On failure the resident image stays authoritative; on success
    /// the validated record becomes its reload source and only then may CLOCK reclaim the frame.
    /// </summary>
    public SpillWriteResult Spill(ImageId image)
    {
        int slot;
        lock (_latch)
        {
            if (_spill is null)
            {
                return new SpillWriteResult(null, "This cache has no spill store.");
            }
            if (!_directory.TryGetValue(image, out ImageRecord? record) || record.Ready is not { } ready || record.Source != ImageSource.ResidentOnly)
            {
                return new SpillWriteResult(null, $"Image {image} is not a resident image without another source.");
            }
            FrameSlot frame = _slots[ready.Slot];
            if (frame.State is not (FrameState.Immutable or FrameState.MutablePrivate) || frame.IoReferences != 0)
            {
                return new SpillWriteResult(null, $"Image {image} is leased or already being spilled.");
            }
            slot = ready.Slot;
            SetFrameState(frame, FrameState.SpillInFlight);
            frame.IoReferences++;
        }
        return SpillCore(slot);
    }

    /// <summary>Choose a retained, unpinned image to spill so its frame can be reclaimed; marks it in flight. Under the latch.</summary>
    private int BeginPressureSpill()
    {
        if (_spill is null || _allocatedSlots == 0)
        {
            return -1;
        }
        int slotCount = _allocatedSlots;
        int start = _spillHand % slotCount;
        for (int step = 0; step < slotCount; step++)
        {
            int i = start + step;
            if (i >= slotCount)
            {
                i -= slotCount;
            }
            FrameSlot f = _slots[i];
            if (f.State is FrameState.Immutable or FrameState.MutablePrivate && f.Pins == 0 && f.IoReferences == 0 && f.Handoff == 0
                && f.Record is { Source: ImageSource.ResidentOnly, Owners: > 0 })
            {
                _spillHand = i + 1 < slotCount ? i + 1 : 0;
                SetFrameState(f, FrameState.SpillInFlight);
                f.IoReferences++;
                return i;
            }
        }
        return -1;
    }

    /// <summary>Write the in-flight frame's record outside the latch, then settle it (II-03 §5.2).</summary>
    private SpillWriteResult SpillCore(int slot)
    {
        FrameSlot frame = _slots[slot];
        SpillRecordIdentity identity;
        lock (_latch)
        {
            ImageRecord r = frame.Record!;
            identity = new SpillRecordIdentity(r.Locker, r.Id, SpillRecordIdentity.StoredPage);
        }
        SpillWriteResult written = default;
        bool wrote = false;
        try
        {
            written = _spill!.Write(identity, frame.Backing);
            wrote = true;
            return written;
        }
        finally
        {
            lock (_latch)
            {
                frame.IoReferences--;
                ImageRecord r = frame.Record!;
                if (wrote && written.Locator is { } locator)
                {
                    _spillWrites++;
                    r.Source = ImageSource.Spill;
                    r.Spill = locator;
                    SetFrameState(frame, FrameState.Immutable); // spilled bytes are sealed: a later edit makes a new revision
                    DropIfUnreferenced(r); // the last owner may have left while the record was written
                }
                else
                {
                    _spillFailures++; // the resident image stays authoritative (T-PAGER-11)
                    SetFrameState(frame, FrameState.Immutable);
                    DropIfUnreferenced(r);
                }
            }
        }
    }

    /// <summary>
    /// Reserve a frame for a private revision or a publication, spilling retained images under pressure. Called
    /// outside the latch; the frame comes back in the Reserved state, owned by the caller.
    /// </summary>
    private int? ReserveWithPressure(out string? failure, bool allowWhenOrdinaryClosed = false)
    {
        int preferredSlot = -1;
        for (int tries = 0; tries <= _slots.Length; tries++)
        {
            int pressure;
            lock (_latch)
            {
                if (_closed || (!allowWhenOrdinaryClosed && _ordinaryClosed))
                {
                    failure = "The session is closed.";
                    return null;
                }
                if (preferredSlot >= 0)
                {
                    int hint = preferredSlot;
                    preferredSlot = -1;
                    // O(1) direct reclamation of the just-spilled slot (A-04 §6.2, P5, T-LARGE-14).
                    if (hint < _allocatedSlots && Reclaimable(hint))
                    {
                        int reclaimed = Evict(hint);
                        SetFrameState(_slots[reclaimed], FrameState.Reserved);
                        _reserved++;
                        failure = null;
                        return reclaimed;
                    }
                }
                if (ReserveFrame(AdmissionClass.ReuseCandidate) is { } slot)
                {
                    SetFrameState(_slots[slot], FrameState.Reserved);
                    _reserved++;
                    failure = null;
                    return slot;
                }
                pressure = BeginPressureSpill();
                if (pressure < 0)
                {
                    if (TryReclaimLinearFallback() is { } fallbackSlot)
                    {
                        SetFrameState(_slots[fallbackSlot], FrameState.Reserved);
                        _reserved++;
                        failure = null;
                        return fallbackSlot;
                    }
                    _noFrame++;
                    failure = $"All {_slots.Length} frames are pinned, owned or retained with no spill path.";
                    return null;
                }
            }
            SpillWriteResult spilled = SpillCore(pressure);
            if (!spilled.Succeeded)
            {
                failure = $"A retained image could not be spilled to free a frame: {spilled.Failure}";
                return null;
            }
            preferredSlot = pressure;
        }
        failure = "No frame became reclaimable after spilling.";
        return null;
    }

    /// <summary>Return a reserved frame. Under the latch.</summary>
    private void Unreserve(int slot)
    {
        FrameSlot frame = _slots[slot];
        if (frame.State != FrameState.Reserved)
        {
            throw new InvalidOperationException("Only a reserved frame is returned.");
        }
        _reserved--;
        ReleaseFrame(slot);
    }

    /// <summary>A free frame, a dead superseded private frame, a demand-allocated block frame, a scan frame over the scan allowance, or a CLOCK victim; null when none can be reused.</summary>
    private int? ReserveFrame(AdmissionClass admission)
    {
        if (_free.Count > 0)
        {
            return _free.Pop();
        }
        while (_reclaimablePrivateHead >= 0)
        {
            int deadSlot = _reclaimablePrivateHead;
            FrameSlot frame = _slots[deadSlot];
            UnlistReclaimablePrivate(deadSlot, frame);
            if (frame.Record is { Source: ImageSource.ResidentOnly, Owners: 0, Loading: null, Spill: null, Ready: { } ready } record
                && ready.Slot == deadSlot
                && ready.Generation == frame.Generation
                && Reclaimable(deadSlot))
            {
                ulong pageNumber = record.Id.Page.PageNumber;
                ImageId current = _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
                if (record.Id != current && !NativeBacks(record.Id))
                {
                    _privateFrameReuses++;
                    return Evict(deadSlot);
                }
            }
        }
        if (_allocatedSlots < _slots.Length)
        {
            AllocateNextBlock();
            return _free.Pop();
        }
        if (admission == AdmissionClass.Scan && _scanFrames >= _scanAllowance)
        {
            // A scan reuses its own cold frames first, so it cannot displace frames with evidence of reuse.
            for (int tries = _scanOrder.Count; tries > 0; tries--)
            {
                FrameHandle candidate = _scanOrder.Dequeue();
                if (!IsLiveScanEntry(candidate))
                {
                    continue;
                }
                if (Reclaimable(candidate.Slot))
                {
                    _scanEvictions++;
                    return Evict(candidate.Slot);
                }
                _scanOrder.Enqueue(candidate);
            }
        }
        return TryReclaim();
    }

    /// <summary>Allocate the next pinned frame block on demand under the latch (stable address for the cache's lifetime; II-03 §3.2).</summary>
    private void AllocateNextBlock()
    {
        int first = _allocatedSlots;
        int count = Math.Min(_framesPerBlock, _slots.Length - first);
        byte[] block = GC.AllocateArray<byte>(checked(count * PageSize), pinned: true);
        for (int i = 0; i < count; i++)
        {
            _slots[first + i] = new FrameSlot(first + i, new Memory<byte>(block, i * PageSize, PageSize));
        }
        _allocatedSlots = first + count;
        for (int i = count - 1; i >= 0; i--)
        {
            _free.Push(first + i);
        }
    }

    /// <summary>TryReclaim (II-03 §4.3; A-04 §6.2 P5): O(1)-amortized CLOCK sweep over the compact candidate bitmap.</summary>
    private int? TryReclaim()
    {
        int slotCount = _allocatedSlots;
        if (slotCount == 0)
        {
            return null;
        }
        int wordCount = (slotCount + 63) >> 6;
        int passLimit = 3 * slotCount;
        int checkedCandidates = 0;
        while (checkedCandidates < passLimit)
        {
            int candidate = FindNextClockCandidate(_clockHand, slotCount, wordCount);
            if (candidate < 0)
            {
                return null;
            }
            _probes++;
            checkedCandidates++;
            _clockHand = candidate + 1 < slotCount ? candidate + 1 : 0;
            if (!Reclaimable(candidate))
            {
                ClearClockCandidate(candidate);
                continue;
            }
            byte meta = _clockMeta[candidate];
            if ((meta & ClockRefBit) != 0)
            {
                _clockMeta[candidate] = (byte)(meta & ~ClockRefBit);
                _slots[candidate].ReferenceBit = false;
                continue;
            }
            if ((meta & ClockStructuralGrace) != 0)
            {
                // Structural pages (Header, Page 1, 0x05 bitmaps, TableDef, UsageMap, B-tree interior Level >= 1)
                // receive one extra residency sweep before eviction.
                _clockMeta[candidate] = (byte)(meta & ~ClockStructuralGrace);
                continue;
            }
            return Evict(candidate);
        }
        return null;
    }

    private int? TryReclaimLinearFallback()
    {
        int slotCount = _allocatedSlots;
        if (slotCount == 0)
        {
            return null;
        }
        bool sawReclaimable = false;
        int limit = 3 * slotCount;
        for (int probe = 0; probe < limit; probe++)
        {
            if (probe == slotCount && !sawReclaimable)
            {
                return null;
            }
            _probes++;
            int candidate = _clockHand;
            _clockHand = candidate + 1 < slotCount ? candidate + 1 : 0;
            if (!Reclaimable(candidate))
            {
                continue;
            }
            sawReclaimable = true;
            SetClockCandidate(candidate);
            byte meta = _clockMeta[candidate];
            if ((meta & ClockRefBit) != 0)
            {
                _clockMeta[candidate] = (byte)(meta & ~ClockRefBit);
                _slots[candidate].ReferenceBit = false;
                continue;
            }
            if ((meta & ClockStructuralGrace) != 0)
            {
                _clockMeta[candidate] = (byte)(meta & ~ClockStructuralGrace);
                continue;
            }
            return Evict(candidate);
        }
        return null;
    }

    private int FindNextClockCandidate(int startSlot, int slotCount, int wordCount)
    {
        int startWord = startSlot >> 6;
        int startBit = startSlot & 63;
        ulong firstMask = ~0UL << startBit;
        ulong firstWord = _clockCandidateBits[startWord] & firstMask;
        if (firstWord != 0)
        {
            int idx = (startWord << 6) + BitOperations.TrailingZeroCount(firstWord);
            if (idx < slotCount)
            {
                return idx;
            }
        }
        for (int w = startWord + 1; w < wordCount; w++)
        {
            ulong word = _clockCandidateBits[w];
            if (word != 0)
            {
                int idx = (w << 6) + BitOperations.TrailingZeroCount(word);
                if (idx < slotCount)
                {
                    return idx;
                }
            }
        }
        for (int w = 0; w <= startWord; w++)
        {
            ulong word = _clockCandidateBits[w];
            if (w == startWord && startBit > 0)
            {
                word &= (1UL << startBit) - 1UL;
            }
            if (word != 0)
            {
                int idx = (w << 6) + BitOperations.TrailingZeroCount(word);
                if (idx < slotCount)
                {
                    return idx;
                }
            }
        }
        return -1;
    }

    private void SetClockCandidate(int slot) => _clockCandidateBits[slot >> 6] |= 1UL << (slot & 63);

    private void ClearClockCandidate(int slot) => _clockCandidateBits[slot >> 6] &= ~(1UL << (slot & 63));

    private void EnlistReclaimablePrivate(int slot, FrameSlot frame)
    {
        if (frame.InReclaimablePrivate)
        {
            return;
        }
        frame.InReclaimablePrivate = true;
        frame.ReclaimablePrivatePrev = -1;
        frame.ReclaimablePrivateNext = _reclaimablePrivateHead;
        if (_reclaimablePrivateHead >= 0)
        {
            _slots[_reclaimablePrivateHead].ReclaimablePrivatePrev = slot;
        }
        _reclaimablePrivateHead = slot;
    }

    private void UnlistReclaimablePrivate(int slot, FrameSlot frame)
    {
        if (!frame.InReclaimablePrivate)
        {
            return;
        }
        int prev = frame.ReclaimablePrivatePrev;
        int next = frame.ReclaimablePrivateNext;
        if (prev >= 0)
        {
            _slots[prev].ReclaimablePrivateNext = next;
        }
        else
        {
            _reclaimablePrivateHead = next;
        }
        if (next >= 0)
        {
            _slots[next].ReclaimablePrivatePrev = prev;
        }
        frame.ReclaimablePrivatePrev = -1;
        frame.ReclaimablePrivateNext = -1;
        frame.InReclaimablePrivate = false;
    }

    private void MarkClockCandidateIfEligible(int slot, FrameSlot frame)
    {
        if (frame.Pins == 0 && frame.IoReferences == 0 && frame.Handoff == 0
            && ((frame.State == FrameState.Immutable && frame.Record is not { Source: ImageSource.ResidentOnly, Owners: > 0 })
                || (frame.State == FrameState.MutablePrivate && frame.Record is { Owners: 0 })))
        {
            SetClockCandidate(slot);
            if (frame.Record is { Source: ImageSource.ResidentOnly, Owners: 0, Loading: null, Spill: null, Ready: { } ready } record
                && ready.Slot == slot
                && ready.Generation == frame.Generation)
            {
                ulong pageNumber = record.Id.Page.PageNumber;
                ImageId current = _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
                if (record.Id != current && !NativeBacks(record.Id))
                {
                    EnlistReclaimablePrivate(slot, frame);
                    return;
                }
            }
            UnlistReclaimablePrivate(slot, frame);
        }
        else
        {
            ClearClockCandidate(slot);
            UnlistReclaimablePrivate(slot, frame);
        }
    }

    private void MarkReferenced(int slot)
    {
        byte meta = _clockMeta[slot];
        meta |= ClockRefBit;
        if ((meta & ClockStructural) != 0)
        {
            meta |= ClockStructuralGrace;
        }
        _clockMeta[slot] = meta;
        _slots[slot].ReferenceBit = true;
    }

    private static bool IsStructuralPage(ulong pageNumber, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4096)
        {
            return false;
        }
        byte kind = bytes[0];
        byte sub = bytes[1];
        if (pageNumber == 0)
        {
            return kind == 0x00 && sub == 0x01;
        }
        if (sub != 0x01)
        {
            return false;
        }
        return kind switch
        {
            0x02 => true, // TableDef
            0x03 => true, // B-tree interior node (Level >= 1)
            0x05 => true, // UsageMap bitmap page
            0x01 => BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) == 0, // Page 1 or dedicated/shared UsageMap page (owner == 0)
            _ => false,
        };
    }

    /// <summary>
    /// A frame can leave when nothing uses it and its image stays reconstructible (a spill record, or the native file
    /// while the page is Readable and backs this image) or nothing owns it. A frozen page's native source is not a
    /// reload promise (II-03 §4.3, T-LOCK-23).
    /// </summary>
    private bool Reclaimable(int slot)
    {
        FrameSlot f = _slots[slot];
        if (f.State == FrameState.MutablePrivate)
        {
            // A private revision whose overlay let it go (a rollback, a publication, Dispose) that no pin sealed: nothing
            // can reach it again. Left out, each such revision held its frame for the life of the cache.
            return f.Pins == 0 && f.IoReferences == 0 && f.Handoff == 0 && f.Record is { Owners: 0 };
        }
        if (f.State != FrameState.Immutable || f.Pins != 0 || f.IoReferences != 0 || f.Handoff != 0 || f.Record is not { } r)
        {
            return false;
        }
        return r.Source switch
        {
            ImageSource.Spill => true,
            ImageSource.Native => NativeBacks(r.Id),
            _ => r.Owners == 0,
        };
    }

    private int Evict(int slot)
    {
        FrameSlot frame = _slots[slot];
        if (frame.Record is { } record && record.Ready is { } ready && ready.Slot == slot)
        {
            if (_admissionTrackingDepth > 0 && frame.AdmittedSerial > 0)
            {
                ulong pageNumber = record.Id.Page.PageNumber;
                ImageId current = _pages.TryGetValue(pageNumber, out PageEntry? entry) ? entry.Current : DefaultImage(pageNumber);
                if (current == record.Id)
                {
                    (_trackedPreExistingEvictions ??= []).Add((frame.AdmittedSerial, pageNumber));
                }
            }
            record.Ready = null;
            DropIfUnreferenced(record);
        }
        _evictions++;
        UnlistReclaimablePrivate(slot, frame);
        frame.Generation++;
        frame.Record = null;
        frame.AdmittedSerial = 0;
        SetFrameState(frame, FrameState.Free);
        frame.ReferenceBit = false;
        _clockMeta[slot] = 0;
        return slot;
    }

    private void ReleaseFrame(int slot)
    {
        FrameSlot frame = _slots[slot];
        UnlistReclaimablePrivate(slot, frame);
        frame.Generation++;
        frame.Record = null;
        frame.AdmittedSerial = 0;
        SetFrameState(frame, FrameState.Free);
        frame.Handoff = 0;
        frame.ReferenceBit = false;
        _clockMeta[slot] = 0;
        _free.Push(slot);
    }

    private void EnqueueScanOrder(FrameHandle entry)
    {
        while (_scanOrder.TryPeek(out FrameHandle head) && !IsLiveScanEntry(head))
        {
            _scanOrder.Dequeue();
        }
        if (_scanOrder.Count >= _slots.Length)
        {
            int count = _scanOrder.Count;
            for (int i = 0; i < count; i++)
            {
                FrameHandle item = _scanOrder.Dequeue();
                if (IsLiveScanEntry(item))
                {
                    _scanOrder.Enqueue(item);
                }
            }
        }
        _scanOrder.Enqueue(entry);
    }

    private bool IsLiveScanEntry(FrameHandle entry)
    {
        FrameSlot slot = _slots[entry.Slot];
        return slot.Generation == entry.Generation
            && slot.State is FrameState.Immutable or FrameState.SpillInFlight
            && slot.Class == AdmissionClass.Scan;
    }

    /// <summary>Number of entries currently queued in the scan FIFO queue (tests).</summary>
    internal int ScanOrderCountForTest
    {
        get
        {
            lock (_latch)
            {
                return _scanOrder.Count;
            }
        }
    }

    /// <summary>Transition a frame's state/class under the latch while keeping <see cref="_scanFrames"/>, <see cref="_clockMeta"/>, and <see cref="_clockCandidateBits"/> exact.</summary>
    private void SetFrameState(FrameSlot frame, FrameState state)
    {
        _scanFrames += frame.SetState(state);
        if (state == FrameState.Immutable && frame.Record is { } r)
        {
            SyncClockMetaOnPublish(frame, r.Id.Page.PageNumber);
        }
        MarkClockCandidateIfEligible(frame.SlotIndex, frame);
    }

    private void SetFrameClass(FrameSlot frame, AdmissionClass admission) => _scanFrames += frame.SetClass(admission);

    private void SetFrameStateAndClass(FrameSlot frame, FrameState state, AdmissionClass admission)
    {
        _scanFrames += frame.SetStateAndClass(state, admission);
        if (state == FrameState.Immutable && frame.Record is { } r)
        {
            SyncClockMetaOnPublish(frame, r.Id.Page.PageNumber);
        }
        MarkClockCandidateIfEligible(frame.SlotIndex, frame);
    }

    private void SyncClockMetaOnPublish(FrameSlot frame, ulong pageNumber)
    {
        bool structural = IsStructuralPage(pageNumber, frame.Backing.Span);
        byte meta = frame.Class == AdmissionClass.ReuseCandidate ? ClockRefBit : (byte)0;
        if (structural)
        {
            meta |= ClockStructural | ClockStructuralGrace | ClockRefBit;
        }
        _clockMeta[frame.SlotIndex] = meta;
        frame.ReferenceBit = (meta & ClockRefBit) != 0;
    }

    /// <summary>
    /// Once nothing owns an image and no load reads its spill record, the record is released (restoring
    /// <see cref="ImageSource.Native"/> if the native file currently backs this image, otherwise leaving a resident
    /// frame as reclaimable garbage); once nothing holds or loads it either, the image leaves the directory. Under the
    /// latch.
    /// </summary>
    private void DropIfUnreferenced(ImageRecord record)
    {
        if (record.Owners != 0 || record.Loading is not null)
        {
            return;
        }
        bool nativeBacked = NativeBacks(record.Id);
        if (record.Spill is { } locator)
        {
            _spill!.Release(locator); // the store's own slot table; no I/O
            record.Spill = null;
            record.Source = nativeBacked ? ImageSource.Native : ImageSource.ResidentOnly;
        }
        else if (record.Source == ImageSource.ResidentOnly && nativeBacked)
        {
            record.Source = ImageSource.Native;
        }
        if (record.Ready is { } ready)
        {
            MarkClockCandidateIfEligible(ready.Slot, _slots[ready.Slot]);
        }
        else
        {
            if (_directory.Remove(record.Id) && _imageRecordPool.Count < MaxPoolSize)
            {
                record.Reset(default, ImageSource.Native);
                _imageRecordPool.Push(record);
            }
        }
    }

    private ImageRecord RentImageRecord(ImageId id, ImageSource source, ulong locker = 0)
    {
        if (_imageRecordPool.TryPop(out ImageRecord? record))
        {
            record.Reset(id, source, locker);
            return record;
        }
        return new ImageRecord(id) { Source = source, Locker = locker };
    }

    private void AddOwner(ImageId image)
    {
        if (!_directory.TryGetValue(image, out ImageRecord? record))
        {
            // An owner of an image that has no backing: the coherence failure the admission hold prevents (T-LOCK-20).
            record = RentImageRecord(image, ImageSource.ResidentOnly);
            _directory[image] = record;
        }
        record.Owners++;
        if (record.Ready is { } ready && _slots[ready.Slot].Generation == ready.Generation)
        {
            MarkClockCandidateIfEligible(ready.Slot, _slots[ready.Slot]);
        }
    }

    private void ReleaseOwner(ImageId image)
    {
        ImageRecord record = _directory[image];
        if (record.Owners == 0)
        {
            throw new InvalidOperationException($"Image {image} has no owner to release.");
        }
        record.Owners--;
        DropIfUnreferenced(record);
    }

    private bool NativeBacks(ImageId image) =>
        _pages.TryGetValue(image.Page.PageNumber, out PageEntry? entry)
            ? entry.State == PhysicalState.Readable && entry.NativeSource == image
            : image == DefaultImage(image.Page.PageNumber);

    private ImageId DefaultImage(ulong pageNumber) => new(new PageObject(FileIncarnation, pageNumber, 0), 0);

    private PageEntry GetOrCreateEntry(ulong pageNumber)
    {
        if (!_pages.TryGetValue(pageNumber, out PageEntry? entry))
        {
            ImageId image = DefaultImage(pageNumber);
            if (_pageEntryPool.TryPop(out entry))
            {
                entry.Reset(pageNumber, image);
            }
            else
            {
                entry = new PageEntry(pageNumber, image);
            }
            _pages[pageNumber] = entry;
        }
        return entry;
    }

    /// <summary>Release one native-source permit (II-03 §4.2) and wake a draining writer at zero. Under the latch.</summary>
    private void SettleNativePermit(ulong pageNumber)
    {
        PageEntry entry = _pages[pageNumber];
        entry.ActiveLoads--;
        if (entry.ActiveLoads == 0)
        {
            entry.Drained?.Set();
            TrimEntry(entry);
        }
    }

    /// <summary>Keep the page map sparse: an entry in the default state of its page is removed (II-03 §3.1).</summary>
    private void TrimEntry(PageEntry entry)
    {
        if (entry.ActiveLoads == 0 && entry.Allocation == 0 && entry.CurrentFrom == 0 && entry.Versions is null && entry.Publication is null
            && entry.State == PhysicalState.Readable && entry.Current == DefaultImage(entry.PageNumber) && entry.NativeSource == entry.Current)
        {
            if (_pages.Remove(entry.PageNumber) && entry.Drained is null && _pageEntryPool.Count < MaxPoolSize)
            {
                entry.Reset(0, default);
                _pageEntryPool.Push(entry);
            }
        }
    }

    public CacheCounters Counters
    {
        get
        {
            lock (_latch)
            {
                int resident = 0, pinnedFrames = 0, totalPins = 0, loadingFrames = 0, retainedFrames = 0;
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
                        totalPins += s.Pins;
                    }
                    if (s.State == FrameState.Loading)
                    {
                        loadingFrames++;
                    }
                    else if (s.Record is { Source: ImageSource.ResidentOnly })
                    {
                        retainedFrames++;
                    }
                }
                return new CacheCounters
                {
                    Hits = _hits,
                    Misses = _misses,
                    CoalescedWaits = _coalesced,
                    Loads = _loads,
                    LoadFailures = _loadFailures,
                    Probes = _probes,
                    Evictions = _evictions,
                    ScanEvictions = _scanEvictions,
                    NoFrameOutcomes = _noFrame,
                    NoSourceOutcomes = _noSource,
                    ParkedTargets = _parked,
                    PreservationReads = _preservationReads,
                    SpillWrites = _spillWrites,
                    SpillFailures = _spillFailures,
                    SpillLoads = _spillLoads,
                    SpillRejects = _spillRejects,
                    AdmissionWaits = _admissionWaits,
                    DrainWaits = _drainWaits,
                    Publications = _publications,
                    PrivateFrameReuses = _privateFrameReuses,
                    ResidentImages = resident,
                    ResidentImageBytes = (long)resident * PageSize,
                    PinnedFrames = pinnedFrames,
                    TotalPins = totalPins,
                    ScanFrames = _scanFrames,
                    LoadingFrames = loadingFrames,
                    RetainedFrames = retainedFrames,
                    ReservedFrames = _reserved,
                    RegisteredViews = _viewCount,
                };
            }
        }
    }

    /// <summary>Whether <paramref name="image"/> is resident (for tests and diagnostics).</summary>
    public bool IsResident(ImageId image)
    {
        lock (_latch)
        {
            return _directory.TryGetValue(image, out ImageRecord? r) && r.Ready is not null;
        }
    }

    /// <summary>Whether <paramref name="image"/>'s reload source is a spill record (for tests and diagnostics).</summary>
    public bool IsSpilled(ImageId image)
    {
        lock (_latch)
        {
            return _directory.TryGetValue(image, out ImageRecord? r) && r.Source == ImageSource.Spill;
        }
    }

    private enum FrameState
    {
        Free,

        /// <summary>Owned by an edit or a publication that is constructing an image; not yet bound.</summary>
        Reserved,

        Loading,
        Immutable,

        /// <summary>An unsealed private revision under one overlay's exclusive edit lease (II-03 §5.1).</summary>
        MutablePrivate,

        SpillInFlight,
    }

    private enum ImageSource
    {
        Native,
        ResidentOnly,
        Spill,
    }

    private enum LoadKind
    {
        /// <summary>The leader reads the native file under a native-source permit.</summary>
        Native,

        /// <summary>The leader reads a validated spill record.</summary>
        Spill,

        /// <summary>A miss on a frozen page: no leader; the publishing writer's preservation fills it.</summary>
        Parked,
    }

    private sealed class FrameSlot(int slotIndex, Memory<byte> backing)
    {
        public int SlotIndex { get; } = slotIndex;
        public Memory<byte> Backing { get; } = backing;
        public ulong Generation { get; set; }
        public long AdmittedSerial { get; set; }
        public ImageRecord? Record { get; set; }
        public FrameState State { get; private set; }
        public int Pins { get; set; }
        public ulong LeaseMask { get; set; }
        public int NextLeaseBit { get; set; }
        public int IoReferences { get; set; }
        public int Handoff { get; set; }
        public bool ReferenceBit { get; set; }
        public bool InReclaimablePrivate { get; set; }
        public int ReclaimablePrivatePrev { get; set; } = -1;
        public int ReclaimablePrivateNext { get; set; } = -1;
        public AdmissionClass Class { get; private set; }

        public int SetState(FrameState state)
        {
            int before = State == FrameState.Immutable && Class == AdmissionClass.Scan ? 1 : 0;
            State = state;
            int after = State == FrameState.Immutable && Class == AdmissionClass.Scan ? 1 : 0;
            return after - before;
        }

        public int SetClass(AdmissionClass admission)
        {
            int before = State == FrameState.Immutable && Class == AdmissionClass.Scan ? 1 : 0;
            Class = admission;
            int after = State == FrameState.Immutable && Class == AdmissionClass.Scan ? 1 : 0;
            return after - before;
        }

        public int SetStateAndClass(FrameState state, AdmissionClass admission)
        {
            int before = State == FrameState.Immutable && Class == AdmissionClass.Scan ? 1 : 0;
            State = state;
            Class = admission;
            int after = State == FrameState.Immutable && Class == AdmissionClass.Scan ? 1 : 0;
            return after - before;
        }
    }

    private sealed class ImageRecord(ImageId id)
    {
        public ImageId Id { get; private set; } = id;
        public LoadToken? Loading { get; set; }
        public FrameHandle? Ready { get; set; }
        public ImageSource Source { get; set; }
        public SpillLocator? Spill { get; set; }

        /// <summary>Reasons to keep the image beyond its pins (overlay revision, scope-before, view history, preservation).</summary>
        public int Owners { get; set; }

        /// <summary>The spill owner: the locker of a private image, 0 for reader history.</summary>
        public ulong Locker { get; set; }

        public void Reset(ImageId id, ImageSource source, ulong locker = 0)
        {
            Id = id;
            Loading = null;
            Ready = null;
            Source = source;
            Spill = null;
            Owners = 0;
            Locker = locker;
        }
    }

    /// <summary>A page's binding and native-source state (II-03 §3.2 PageEntry). Sparse: only pages away from their default.</summary>
    private sealed class PageEntry(ulong pageNumber, ImageId current)
    {
        public ulong PageNumber { get; private set; } = pageNumber;
        public ulong Allocation { get; set; }
        public ImageId Current { get; set; } = current;

        /// <summary>The publication serial from which <see cref="Current"/> is the page's committed image.</summary>
        public ulong CurrentFrom { get; set; }

        /// <summary>Highest serial at which this page received a structural commit or external refresh invalidation.</summary>
        public ulong StructuralCommitSerial { get; set; }

        public ImageId? NativeSource { get; set; } = current;
        public PhysicalState State { get; set; }
        public int ActiveLoads { get; set; }
        public ManualResetEventSlim? Drained { get; set; }

        /// <summary>Retained versions, oldest first, the current one last; null while no registered view needs history.</summary>
        public List<PageVersion>? Versions { get; set; }

        /// <summary>The publication attempt that has selected this page, if any.</summary>
        public PublicationAttempt? Publication { get; set; }

        public void Reset(ulong pageNumber, ImageId current)
        {
            PageNumber = pageNumber;
            Allocation = 0;
            Current = current;
            CurrentFrom = 0;
            StructuralCommitSerial = 0;
            NativeSource = current;
            State = PhysicalState.Readable;
            ActiveLoads = 0;
            Drained = null;
            Versions = null;
            Publication = null;
        }
    }

    private readonly record struct PageVersion(ulong From, ImageId Image);

    private sealed class LoadToken(PageCache owner, ImageId image, FrameHandle frame, LoadKind kind)
    {
        private PageCache? _owner = owner;
        private ManualResetEventSlim? _done;
        private CancellationTokenSource? _unwanted;

        public ImageId Image { get; private set; } = image;
        public FrameHandle Frame { get; private set; } = frame;
        public LoadKind Kind { get; private set; } = kind;
        public ManualResetEventSlim? Done => _done;
        public CancellationToken UnwantedToken => _unwanted?.Token ?? CancellationToken.None;
        public SpillLocator? Spill { get; set; }
        public ulong SpillOwner { get; set; }
        public int Waiters { get; set; }
        public int Wanted { get; set; }
        public bool LeaderWants { get; set; }

        public bool Completed { get; private set; }
        public PinFailureKind? Failure { get; private set; }
        public string? FailureDetail { get; private set; }

        public bool CanPool => Waiters == 0 && _done is null && _unwanted is null;

        public ManualResetEventSlim EnsureDone() => _done ??= new ManualResetEventSlim(false);

        public ManualResetEventSlim? ReadDoneVolatile() => Volatile.Read(ref _done);

        public void SignalDone() => Volatile.Read(ref _done)?.Set();

        public void EnsureUnwanted() => _unwanted ??= new CancellationTokenSource();

        public void CancelUnwanted() => _unwanted?.Cancel();

        public void UnwantLeader() => _owner?.Unwant(this, leader: true);

        public void Reset(PageCache owner, ImageId image, FrameHandle frame, LoadKind kind)
        {
            _owner = owner;
            Image = image;
            Frame = frame;
            Kind = kind;
            Spill = null;
            SpillOwner = 0;
            Waiters = 0;
            Wanted = 0;
            LeaderWants = false;
            Completed = false;
            Failure = null;
            FailureDetail = null;
        }

        public void ClearForPool()
        {
            _owner = null;
            Image = default;
            Frame = default;
            Kind = default;
            Spill = null;
            SpillOwner = 0;
            Waiters = 0;
            Wanted = 0;
            LeaderWants = false;
            Completed = false;
            Failure = null;
            FailureDetail = null;
        }

        public void Succeed() => Completed = true;

        public void Fail(PinFailureKind kind, string detail)
        {
            Completed = true;
            Failure = kind;
            FailureDetail = detail;
        }
    }
}

/// <summary>
/// A pin on one immutable image in a stable frame (II-03 §3.3). Its bytes stay valid until it is disposed; it never
/// leaves the public boundary as a pointer (a public value owns its own output, II-02). The bytes are the stored
/// representation; <see cref="PageCache.Decode(PagePin, Span{byte})"/> gives the decoded one in an owned buffer.
/// </summary>
public sealed class PagePin : IDisposable
{
    private readonly PageCache _cache;
    private readonly Memory<byte> _bytes;
    private int _released;

    internal PagePin(PageCache cache, ImageId image, FrameHandle frame, Memory<byte> bytes)
    {
        _cache = cache;
        Image = image;
        Frame = frame;
        _bytes = bytes;
    }

    public ImageId Image { get; }

    public FrameHandle Frame { get; }

    public ReadOnlySpan<byte> Bytes => Volatile.Read(ref _released) == 0 ? _bytes.Span : throw new ObjectDisposedException(nameof(PagePin));

    public ReadOnlyMemory<byte> Memory => Volatile.Read(ref _released) == 0 ? _bytes : throw new ObjectDisposedException(nameof(PagePin));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _cache.Unpin(Frame);
        }
    }
}

/// <summary>
/// A zero-allocation value-type pin on one immutable image in a stable frame (II-03 §3.3, II-15 §28, RQ-PERF-01/02,
/// perf-pagepin-struct). Single-owner handle: <see cref="Dispose"/> is idempotent on the same variable and tracks a
/// 64-slot round-robin per-frame lease bit plus frame generation, catching immediate double-dispose and post-rebind
/// stale copies without corrupting other pins' counts (falling back to a tracked <see cref="PagePin"/> above 64
/// concurrent leases on one frame).
/// </summary>
public struct PagePinLease : IDisposable
{
    private PageCache? _cache;
    private PagePin? _fallback;
    private Memory<byte> _bytes;
    private ImageId _image;
    private FrameHandle _frame;
    private byte _leaseBit;

    internal PagePinLease(PageCache cache, ImageId image, FrameHandle frame, Memory<byte> bytes, byte leaseBit)
    {
        _cache = cache;
        _fallback = null;
        _image = image;
        _frame = frame;
        _bytes = bytes;
        _leaseBit = leaseBit;
    }

    internal PagePinLease(PagePin fallback)
    {
        _cache = null;
        _fallback = fallback;
        _image = fallback.Image;
        _frame = fallback.Frame;
        _bytes = default;
        _leaseBit = 0;
    }

    public readonly bool IsHeld => _cache is not null || _fallback is not null;

    public readonly ImageId Image => _image;

    public readonly FrameHandle Frame => _frame;

    public readonly ReadOnlySpan<byte> Bytes =>
        _fallback is not null
            ? _fallback.Bytes
            : _cache is not null
                ? _bytes.Span
                : throw new ObjectDisposedException(nameof(PagePinLease));

    public readonly ReadOnlyMemory<byte> Memory =>
        _fallback is not null
            ? _fallback.Memory
            : _cache is not null
                ? _bytes
                : throw new ObjectDisposedException(nameof(PagePinLease));

    /// <summary>Transfer ownership to the returned handle and clear this instance so disposing it is a no-op.</summary>
    public PagePinLease Move()
    {
        PagePinLease moved = this;
        this = default;
        return moved;
    }

    public void Dispose()
    {
        if (_fallback is { } fallback)
        {
            this = default;
            fallback.Dispose();
            return;
        }
        if (_cache is { } cache)
        {
            FrameHandle frame = _frame;
            byte bit = _leaseBit;
            this = default;
            cache.UnpinLease(frame, bit);
        }
    }
}
