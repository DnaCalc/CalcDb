using System.Diagnostics.CodeAnalysis;

namespace CalcDb.Storage.Browser;

/// <summary>
/// Linear-memory charge categories from the II-14 §10 <c>linear_peak</c> budget equation
/// (<c>F-165</c>, <c>T-PLAT-16</c>, <c>WASM-MEMORY</c>).
/// </summary>
public enum BrowserLinearMemoryCategory
{
    RuntimeAndFoundation = 0,
    StackReserve = 1,
    OwnedValues = 2,
    CleanFrames = 3,
    DirtyImages = 4,
    HistoricalImages = 5,
    QueryState = 6,
    LongValueWorkspace = 7,
    CodecWorkspace = 8,
    StoredPhaseBuffers = 9,
    PreparedTransitionOverlap = 10,
    FailureReserve = 11,
    AllocatorOverhead = 12,
}

/// <summary>
/// Host-memory charge categories outside growable WASM linear memory from the II-14 §10 <c>host_peak</c> equation
/// (<c>F-165</c>, <c>T-PLAT-16</c>, <c>WASM-MEMORY</c>).
/// </summary>
public enum BrowserHostMemoryCategory
{
    MailboxArenas = 0,
    ImportExportChunkBuffers = 1,
    BrokerHandleAndAttemptTables = 2,
    BrowserApiTemporaries = 3,
}

/// <summary>
/// Resident page-image charge category inside linear memory (II-14 §10, Figure F-165).
/// Each resident image belongs to exactly one category; pins on that same image are retention constraints, not extra byte charges.
/// </summary>
public enum BrowserResidentImageCategory
{
    CleanFrame,
    DirtyImage,
    HistoricalImage,
}

/// <summary>Configured linear, host, and optional joint ceilings for <see cref="BrowserMemoryBudget"/> (II-14 §10).</summary>
public sealed record BrowserMemoryLimits
{
    public required long MaxLinearBytes { get; init; }

    public required long MaxHostBytes { get; init; }

    public long? MaxJointBytes { get; init; }

    public int PageSize { get; init; } = 4096;

    internal void Validate()
    {
        if (MaxLinearBytes <= 0 || (ulong)MaxLinearBytes > VersionedLinearMemoryBuffer.MaxWasm32ValidationCeilingBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxLinearBytes),
                $"MaxLinearBytes ({MaxLinearBytes}) must be between 1 and the wasm32 4 GiB validation ceiling ({VersionedLinearMemoryBuffer.MaxWasm32ValidationCeilingBytes}).");
        }
        if (MaxHostBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxHostBytes), "MaxHostBytes must be positive.");
        }
        if (MaxJointBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxJointBytes), "MaxJointBytes must be positive when specified.");
        }
        if (PageSize < 512)
        {
            throw new ArgumentOutOfRangeException(nameof(PageSize), "PageSize must be at least 512 bytes.");
        }
    }
}

/// <summary>Immutable point-in-time snapshot of <see cref="BrowserMemoryBudget"/> current and peak watermarks (II-14 §10, F-165).</summary>
public sealed record BrowserMemorySnapshot
{
    // Linear categories (II-14 §10 linear_peak).
    public long RuntimeAndFoundationBytes { get; init; }
    public long StackReserveBytes { get; init; }
    public long OwnedValuesBytes { get; init; }
    public long CleanFramesBytes { get; init; }
    public long DirtyImagesBytes { get; init; }
    public long HistoricalImagesBytes { get; init; }
    public long QueryStateBytes { get; init; }
    public long LongValueWorkspaceBytes { get; init; }
    public long CodecWorkspaceBytes { get; init; }
    public long StoredPhaseBuffersBytes { get; init; }
    public long PreparedTransitionOverlapBytes { get; init; }
    public long FailureReserveBytes { get; init; }
    public long AllocatorOverheadBytes { get; init; }

    // Host categories (II-14 §10 host_peak).
    public long MailboxArenasBytes { get; init; }
    public long ImportExportChunkBuffersBytes { get; init; }
    public long BrokerHandleAndAttemptTablesBytes { get; init; }
    public long BrowserApiTemporariesBytes { get; init; }

    // Totals & peak watermarks.
    public long CurrentLinearBytes { get; init; }
    public long CurrentHostBytes { get; init; }
    public long CurrentJointBytes => CurrentLinearBytes + CurrentHostBytes;

    public long PeakLinearBytes { get; init; }
    public long PeakHostBytes { get; init; }
    public long PeakJointBytes { get; init; }

    // Resident image & pin retention counts (pins add 0 bytes).
    public int CleanFrameCount { get; init; }
    public int DirtyImageCount { get; init; }
    public int HistoricalImageCount { get; init; }
    public int TotalResidentImageCount => CleanFrameCount + DirtyImageCount + HistoricalImageCount;
    public int ActivePinCount { get; init; }
    public long RefusedReservationCount { get; init; }

    public long TotalResidentPageImageBytes => CleanFramesBytes + DirtyImagesBytes + HistoricalImagesBytes;

    public BrowserVerificationOrigin VerificationOrigin { get; init; } = BrowserVerificationOrigin.ConstructedModel;

    public bool IsObservedBrowserRuntime => VerificationOrigin == BrowserVerificationOrigin.ObservedBrowserRuntime;
}

/// <summary>Disposable reservation handle returned by <see cref="BrowserMemoryBudget"/>.</summary>
public sealed class BrowserMemoryReservation : IDisposable
{
    private readonly BrowserMemoryBudget _budget;
    private readonly BrowserLinearMemoryCategory? _linearCategory;
    private readonly long _linearBytes;
    private readonly int _cleanFrameCount;
    private readonly BrowserHostMemoryCategory? _hostCategory;
    private readonly long _hostBytes;
    private readonly ulong? _sharedMailboxIncarnationId;
    private int _released;

    internal BrowserMemoryReservation(
        BrowserMemoryBudget budget,
        BrowserLinearMemoryCategory? linearCategory,
        long linearBytes,
        BrowserHostMemoryCategory? hostCategory,
        long hostBytes,
        string ownerLabel,
        int cleanFrameCount = 0,
        ulong? sharedMailboxIncarnationId = null)
    {
        _budget = budget;
        _linearCategory = linearCategory;
        _linearBytes = linearBytes;
        _cleanFrameCount = cleanFrameCount;
        _hostCategory = hostCategory;
        _hostBytes = hostBytes;
        _sharedMailboxIncarnationId = sharedMailboxIncarnationId;
        OwnerLabel = ownerLabel;
    }

    public string OwnerLabel { get; }

    public BrowserLinearMemoryCategory? LinearCategory => _linearCategory;

    public long LinearBytes => _linearBytes;

    public int CleanFrameCount => _cleanFrameCount;

    public BrowserHostMemoryCategory? HostCategory => _hostCategory;

    public long HostBytes => _hostBytes;

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _budget.ReleaseReservation(_linearCategory, _linearBytes, _cleanFrameCount, _hostCategory, _hostBytes, _sharedMailboxIncarnationId);
        }
    }
}

/// <summary>Outcome of reserving linear, host, joint, or transition-overlap memory in <see cref="BrowserMemoryBudget"/>.</summary>
public sealed record BrowserMemoryReservationResult(
    bool Admitted,
    BrowserMemoryReservation? Reservation,
    string? RefusalReason,
    string Detail,
    BrowserMemorySnapshot Snapshot);

/// <summary>Disposable lease representing one admitted resident page image in a single <see cref="BrowserResidentImageCategory"/>.</summary>
public sealed class BrowserResidentImageLease : IDisposable
{
    private readonly BrowserMemoryBudget _budget;
    private int _released;

    internal BrowserResidentImageLease(BrowserMemoryBudget budget, ImageId imageId, BrowserResidentImageCategory initialCategory, long byteSize)
    {
        _budget = budget;
        ImageId = imageId;
        Category = initialCategory;
        ByteSize = byteSize;
    }

    public ImageId ImageId { get; }

    public BrowserResidentImageCategory Category { get; internal set; }

    public long ByteSize { get; }

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _budget.ReleaseResidentImage(ImageId);
        }
    }
}

/// <summary>Outcome of admitting a resident page image into <see cref="BrowserMemoryBudget"/>.</summary>
public sealed record BrowserResidentImageAdmissionResult(
    bool Admitted,
    BrowserResidentImageLease? Lease,
    string? RefusalReason,
    string Detail,
    BrowserMemorySnapshot Snapshot);

/// <summary>
/// Disposable retention guard representing one pin on an already-admitted resident image.
/// Per II-14 §10, a pin is a retention constraint and charges zero additional page bytes.
/// </summary>
public sealed class BrowserPinRetentionGuard : IDisposable
{
    private readonly BrowserMemoryBudget _budget;
    private readonly ulong _leaseEpoch;
    private int _released;

    internal BrowserPinRetentionGuard(BrowserMemoryBudget budget, ImageId imageId, ulong leaseEpoch)
    {
        _budget = budget;
        ImageId = imageId;
        _leaseEpoch = leaseEpoch;
    }

    public ImageId ImageId { get; }

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _budget.ReleasePinRetention(ImageId, _leaseEpoch);
        }
    }
}

/// <summary>Outcome of recording a pin retention constraint on a resident image (0 bytes charged).</summary>
public sealed record BrowserPinRetentionResult(
    bool Admitted,
    BrowserPinRetentionGuard? Guard,
    string? RefusalReason,
    string Detail,
    BrowserMemorySnapshot Snapshot);

/// <summary>
/// Explicit joint linear-memory + host-memory accounting budget (II-14 §10, Figure F-165, T-PLAT-16, WASM-MEMORY).
/// Tracks all 13 <c>linear_peak</c> categories and all 4 <c>host_peak</c> categories together, enforces single-category
/// non-double-counting per resident image, treats pins as zero-byte retention constraints, reserves transition overlap
/// before releasing predecessors, and refuses admission explicitly on budget exhaustion.
/// </summary>
public sealed class BrowserMemoryBudget
{
    private const int LinearCategoryCount = 13;
    private const int HostCategoryCount = 4;

    private readonly Lock _gate = new();
    private readonly long[] _linearBytes = new long[LinearCategoryCount];
    private readonly long[] _hostBytes = new long[HostCategoryCount];
    private readonly Dictionary<ImageId, ResidentImageEntry> _residentImages = [];
    private readonly Dictionary<ulong, (long Bytes, int RefCount)> _sharedMailboxes = [];

    private long _currentLinearBytes;
    private long _currentHostBytes;
    private long _peakLinearBytes;
    private long _peakHostBytes;
    private long _peakJointBytes;
    private int _cleanFrameCount;
    private int _dirtyImageCount;
    private int _historicalImageCount;
    private int _activePinCount;
    private long _refusedReservationCount;
    private ulong _nextLeaseEpoch;

    private sealed class ResidentImageEntry(ulong leaseEpoch, BrowserResidentImageCategory category, long byteSize, BrowserResidentImageLease lease)
    {
        public ulong LeaseEpoch { get; } = leaseEpoch;
        public BrowserResidentImageCategory Category { get; set; } = category;
        public long ByteSize { get; } = byteSize;
        public BrowserResidentImageLease Lease { get; } = lease;
        public int PinCount { get; set; }
    }

    public BrowserMemoryBudget(BrowserMemoryLimits limits, BrowserVerificationOrigin verificationOrigin = BrowserVerificationOrigin.ConstructedModel)
    {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        Limits = limits;
        VerificationOrigin = verificationOrigin;
    }

    public BrowserMemoryLimits Limits { get; }

    public BrowserVerificationOrigin VerificationOrigin { get; }

    public bool IsObservedBrowserRuntime => VerificationOrigin == BrowserVerificationOrigin.ObservedBrowserRuntime;

    /// <summary>Reserve linear memory in one <see cref="BrowserLinearMemoryCategory"/>.</summary>
    public BrowserMemoryReservationResult TryReserveLinear(BrowserLinearMemoryCategory category, long bytes, string ownerLabel = "")
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "Reservation bytes cannot be negative.");
        }

        return TryReserveJoint(category, bytes, null, 0, ownerLabel);
    }

    /// <summary>Reserve host memory outside linear memory in one <see cref="BrowserHostMemoryCategory"/>.</summary>
    public BrowserMemoryReservationResult TryReserveHost(BrowserHostMemoryCategory category, long bytes, string ownerLabel = "")
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "Reservation bytes cannot be negative.");
        }

        return TryReserveJoint(null, 0, category, bytes, ownerLabel);
    }

    /// <summary>
    /// Reserve linear and host memory atomically together (II-14 §10, T-PLAT-16).
    /// On refusal, neither linear nor host counters are modified.
    /// </summary>
    public BrowserMemoryReservationResult TryReserveJoint(
        BrowserLinearMemoryCategory? linearCategory,
        long linearBytes,
        BrowserHostMemoryCategory? hostCategory,
        long hostBytes,
        string ownerLabel = "")
    {
        if (linearBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(linearBytes), "Linear reservation bytes cannot be negative.");
        }
        if (hostBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(hostBytes), "Host reservation bytes cannot be negative.");
        }
        if (linearBytes > 0 && linearCategory is null)
        {
            throw new ArgumentException("LinearCategory is required when linearBytes > 0.", nameof(linearCategory));
        }
        if (hostBytes > 0 && hostCategory is null)
        {
            throw new ArgumentException("HostCategory is required when hostBytes > 0.", nameof(hostCategory));
        }
        if (linearCategory is { } checkLin && (uint)checkLin >= LinearCategoryCount)
        {
            throw new ArgumentOutOfRangeException(nameof(linearCategory), linearCategory, "Invalid linear memory category.");
        }
        if (hostCategory is { } checkHost && (uint)checkHost >= HostCategoryCount)
        {
            throw new ArgumentOutOfRangeException(nameof(hostCategory), hostCategory, "Invalid host memory category.");
        }

        lock (_gate)
        {
            if (!CanAdmitLocked(linearBytes, hostBytes, out string? refusalReason, out string detail))
            {
                _refusedReservationCount++;
                return new BrowserMemoryReservationResult(false, null, refusalReason, detail, SnapshotLocked());
            }

            if (linearCategory is { } linCat && linearBytes > 0)
            {
                _linearBytes[(int)linCat] += linearBytes;
                _currentLinearBytes += linearBytes;
            }
            if (hostCategory is { } hCat && hostBytes > 0)
            {
                _hostBytes[(int)hCat] += hostBytes;
                _currentHostBytes += hostBytes;
            }

            UpdatePeaksLocked();
            BrowserMemoryReservation reservation = new(this, linearCategory, linearBytes, hostCategory, hostBytes, ownerLabel ?? string.Empty);
            return new BrowserMemoryReservationResult(true, reservation, null, "Memory reservation admitted.", SnapshotLocked());
        }
    }

    /// <summary>
    /// Reserve peak transition overlap BEFORE releasing any predecessor image or buffer (II-14 §10).
    /// Failing here leaves every predecessor intact.
    /// </summary>
    public BrowserMemoryReservationResult TryBeginPreparedTransition(long overlapBytes, string ownerLabel = "PreparedTransition")
    {
        if (overlapBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(overlapBytes), "Transition overlap reservation must be positive.");
        }

        lock (_gate)
        {
            if (!CanAdmitLocked(overlapBytes, 0, out _, out string baseDetail))
            {
                _refusedReservationCount++;
                return new BrowserMemoryReservationResult(
                    false,
                    null,
                    "BrowserMemory.TransitionOverlapExhausted",
                    $"Cannot reserve {overlapBytes} bytes of prepared transition overlap before releasing predecessor: {baseDetail}",
                    SnapshotLocked());
            }

            _linearBytes[(int)BrowserLinearMemoryCategory.PreparedTransitionOverlap] += overlapBytes;
            _currentLinearBytes += overlapBytes;
            UpdatePeaksLocked();

            BrowserMemoryReservation reservation = new(
                this,
                BrowserLinearMemoryCategory.PreparedTransitionOverlap,
                overlapBytes,
                null,
                0,
                ownerLabel ?? "PreparedTransition");
            return new BrowserMemoryReservationResult(
                true,
                reservation,
                null,
                $"Reserved {overlapBytes} bytes of prepared transition overlap before predecessor release.",
                SnapshotLocked());
        }
    }

    /// <summary>
    /// Admit one resident page image into exactly one category (<see cref="BrowserResidentImageCategory"/>) (II-14 §10, F-165).
    /// Refuses double-charging the same <see cref="ImageId"/>; distinct <see cref="ImageId"/> values (such as a dirty
    /// replacement and its preserved before/reader image) are charged separately.
    /// </summary>
    public BrowserResidentImageAdmissionResult TryAdmitResidentImage(
        ImageId imageId,
        BrowserResidentImageCategory category,
        long? byteSize = null)
    {
        long charge = byteSize ?? Limits.PageSize;
        if (charge <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteSize), "Resident image byte size must be positive.");
        }

        lock (_gate)
        {
            if (_residentImages.TryGetValue(imageId, out ResidentImageEntry? existing))
            {
                _refusedReservationCount++;
                return new BrowserResidentImageAdmissionResult(
                    false,
                    null,
                    "BrowserMemory.DuplicateResidentImageCharge",
                    $"Image {imageId} is already charged in category {existing.Category}; each resident image belongs to one charge category (II-14 §10).",
                    SnapshotLocked());
            }

            if (!CanAdmitLocked(charge, 0, out string? refusalReason, out string detail))
            {
                _refusedReservationCount++;
                return new BrowserResidentImageAdmissionResult(false, null, refusalReason, detail, SnapshotLocked());
            }

            BrowserLinearMemoryCategory linearCat = MapResidentCategory(category);
            _linearBytes[(int)linearCat] += charge;
            _currentLinearBytes += charge;
            AdjustResidentCountLocked(category, +1);
            UpdatePeaksLocked();

            ulong leaseEpoch = ++_nextLeaseEpoch;
            BrowserResidentImageLease lease = new(this, imageId, category, charge);
            _residentImages.Add(imageId, new ResidentImageEntry(leaseEpoch, category, charge, lease));

            return new BrowserResidentImageAdmissionResult(
                true,
                lease,
                null,
                $"Admitted resident image {imageId} ({charge} bytes) in {category}.",
                SnapshotLocked());
        }
    }

    /// <summary>
    /// Move an already-admitted resident image between single-owner categories (e.g. CleanFrame -> HistoricalImage)
    /// without double-counting its page bytes (II-14 §10).
    /// </summary>
    public bool TryReclassifyResidentImage(ImageId imageId, BrowserResidentImageCategory newCategory)
    {
        lock (_gate)
        {
            if (!_residentImages.TryGetValue(imageId, out ResidentImageEntry? entry))
            {
                return false;
            }
            if (entry.Category == newCategory)
            {
                return true;
            }

            BrowserLinearMemoryCategory oldCat = MapResidentCategory(entry.Category);
            BrowserLinearMemoryCategory nextCat = MapResidentCategory(newCategory);
            _linearBytes[(int)oldCat] -= entry.ByteSize;
            _linearBytes[(int)nextCat] += entry.ByteSize;
            AdjustResidentCountLocked(entry.Category, -1);
            AdjustResidentCountLocked(newCategory, +1);
            entry.Category = newCategory;
            entry.Lease.Category = newCategory;
            return true;
        }
    }

    /// <summary>
    /// Record a pin retention constraint on an already-admitted resident image.
    /// Charges zero additional bytes (II-14 §10: "a pin on that same frame is a retention constraint, not another copy of its page bytes").
    /// </summary>
    public BrowserPinRetentionResult TryRetainPin(ImageId imageId)
    {
        lock (_gate)
        {
            if (!_residentImages.TryGetValue(imageId, out ResidentImageEntry? entry))
            {
                _refusedReservationCount++;
                return new BrowserPinRetentionResult(
                    false,
                    null,
                    "BrowserMemory.ImageNotResident",
                    $"Cannot record pin retention for non-resident image {imageId}.",
                    SnapshotLocked());
            }

            entry.PinCount++;
            _activePinCount++;
            return new BrowserPinRetentionResult(
                true,
                new BrowserPinRetentionGuard(this, imageId, entry.LeaseEpoch),
                null,
                $"Recorded pin retention on resident image {imageId} (0 additional bytes charged).",
                SnapshotLocked());
        }
    }

    /// <summary>
    /// Atomically reserve a read-cache frame pool (updating both <c>CleanFrames</c> bytes and <c>CleanFrameCount</c>)
    /// together with an optional shared <see cref="BrowserMailbox"/> arena outside linear memory (II-14 §10, F-165).
    /// A shared <see cref="BrowserMailbox"/> already charged under another live session in this budget increments its
    /// reference count with zero additional host bytes (no double-counting of a shared buffer under one owner).
    /// </summary>
    public BrowserMemoryReservationResult TryReserveReadCacheFootprint(
        int frameCount,
        int pageSize,
        BrowserMailbox? sharedMailbox = null,
        string ownerLabel = "BrowserReadCacheSession")
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 512);

        long framePoolBytes = checked((long)frameCount * pageSize);

        lock (_gate)
        {
            ulong? mailboxId = sharedMailbox?.MailboxIncarnationId;
            bool alreadyChargedMailbox = mailboxId is { } id && _sharedMailboxes.ContainsKey(id);
            long addHostBytes = sharedMailbox is not null && !alreadyChargedMailbox
                ? sharedMailbox.TotalByteLength
                : 0L;

            if (!CanAdmitLocked(framePoolBytes, addHostBytes, out string? refusalReason, out string detail))
            {
                _refusedReservationCount++;
                return new BrowserMemoryReservationResult(false, null, refusalReason, detail, SnapshotLocked());
            }

            _linearBytes[(int)BrowserLinearMemoryCategory.CleanFrames] += framePoolBytes;
            _currentLinearBytes += framePoolBytes;
            _cleanFrameCount += frameCount;

            if (mailboxId is { } mId && sharedMailbox is not null)
            {
                if (alreadyChargedMailbox)
                {
                    (long existingBytes, int refCount) = _sharedMailboxes[mId];
                    _sharedMailboxes[mId] = (existingBytes, refCount + 1);
                }
                else
                {
                    _sharedMailboxes[mId] = (sharedMailbox.TotalByteLength, 1);
                    _hostBytes[(int)BrowserHostMemoryCategory.MailboxArenas] += sharedMailbox.TotalByteLength;
                    _currentHostBytes += sharedMailbox.TotalByteLength;
                }
            }

            UpdatePeaksLocked();
            BrowserMemoryReservation reservation = new(
                this,
                BrowserLinearMemoryCategory.CleanFrames,
                framePoolBytes,
                sharedMailbox is not null ? BrowserHostMemoryCategory.MailboxArenas : null,
                addHostBytes,
                ownerLabel ?? "BrowserReadCacheSession",
                cleanFrameCount: frameCount,
                sharedMailboxIncarnationId: mailboxId);
            return new BrowserMemoryReservationResult(
                true,
                reservation,
                null,
                alreadyChargedMailbox
                    ? $"Admitted {frameCount} cache frames ({framePoolBytes} linear bytes); shared mailbox {mailboxId} already charged (0 extra host bytes)."
                    : $"Admitted {frameCount} cache frames ({framePoolBytes} linear bytes) + {addHostBytes} host mailbox bytes.",
                SnapshotLocked());
        }
    }

    public BrowserMemorySnapshot Snapshot()
    {
        lock (_gate)
        {
            return SnapshotLocked();
        }
    }

    internal void ReleaseReservation(
        BrowserLinearMemoryCategory? linearCategory,
        long linearBytes,
        int cleanFrameCount,
        BrowserHostMemoryCategory? hostCategory,
        long hostBytes,
        ulong? sharedMailboxIncarnationId)
    {
        lock (_gate)
        {
            if (linearCategory is { } linCat && linearBytes > 0)
            {
                _linearBytes[(int)linCat] -= linearBytes;
                _currentLinearBytes -= linearBytes;
            }
            if (cleanFrameCount > 0)
            {
                _cleanFrameCount -= cleanFrameCount;
            }
            if (sharedMailboxIncarnationId is { } mId)
            {
                if (_sharedMailboxes.TryGetValue(mId, out (long Bytes, int RefCount) entry))
                {
                    if (entry.RefCount <= 1)
                    {
                        _sharedMailboxes.Remove(mId);
                        _hostBytes[(int)BrowserHostMemoryCategory.MailboxArenas] -= entry.Bytes;
                        _currentHostBytes -= entry.Bytes;
                    }
                    else
                    {
                        _sharedMailboxes[mId] = (entry.Bytes, entry.RefCount - 1);
                    }
                }
            }
            else if (hostCategory is { } hCat && hostBytes > 0)
            {
                _hostBytes[(int)hCat] -= hostBytes;
                _currentHostBytes -= hostBytes;
            }
        }
    }

    internal void ReleaseResidentImage(ImageId imageId)
    {
        lock (_gate)
        {
            if (!_residentImages.Remove(imageId, out ResidentImageEntry? entry))
            {
                return;
            }

            BrowserLinearMemoryCategory linearCat = MapResidentCategory(entry.Category);
            _linearBytes[(int)linearCat] -= entry.ByteSize;
            _currentLinearBytes -= entry.ByteSize;
            AdjustResidentCountLocked(entry.Category, -1);
            if (entry.PinCount > 0)
            {
                _activePinCount -= entry.PinCount;
                entry.PinCount = 0;
            }
        }
    }

    internal void ReleasePinRetention(ImageId imageId, ulong leaseEpoch)
    {
        lock (_gate)
        {
            if (_residentImages.TryGetValue(imageId, out ResidentImageEntry? entry) &&
                entry.LeaseEpoch == leaseEpoch &&
                entry.PinCount > 0)
            {
                entry.PinCount--;
                _activePinCount--;
            }
        }
    }

    private bool CanAdmitLocked(long addLinear, long addHost, out string? refusalReason, out string detail)
    {
        long nextLinear;
        long nextHost;
        long nextJoint;
        try
        {
            nextLinear = checked(_currentLinearBytes + addLinear);
            nextHost = checked(_currentHostBytes + addHost);
            nextJoint = checked(nextLinear + nextHost);
        }
        catch (OverflowException)
        {
            refusalReason = "BrowserMemory.ArithmeticOverflow";
            detail = $"Checked memory budget overflow (currentLinear={_currentLinearBytes}, addLinear={addLinear}, currentHost={_currentHostBytes}, addHost={addHost}).";
            return false;
        }

        if (nextLinear > Limits.MaxLinearBytes)
        {
            refusalReason = "BrowserMemory.LinearBudgetExhausted";
            detail = $"Linear memory reservation of {addLinear} bytes would reach {nextLinear} bytes, exceeding MaxLinearBytes={Limits.MaxLinearBytes} (II-14 §10, T-PLAT-16).";
            return false;
        }

        if (nextHost > Limits.MaxHostBytes)
        {
            refusalReason = "BrowserMemory.HostBudgetExhausted";
            detail = $"Host memory reservation of {addHost} bytes would reach {nextHost} bytes, exceeding MaxHostBytes={Limits.MaxHostBytes} (II-14 §10, T-PLAT-16).";
            return false;
        }

        if (Limits.MaxJointBytes is { } jointLimit && nextJoint > jointLimit)
        {
            refusalReason = "BrowserMemory.JointBudgetExhausted";
            detail = $"Joint linear+host memory reservation would reach {nextJoint} bytes (linear={nextLinear}, host={nextHost}), exceeding MaxJointBytes={jointLimit} (II-14 §10, T-PLAT-16).";
            return false;
        }

        refusalReason = null;
        detail = string.Empty;
        return true;
    }

    private void UpdatePeaksLocked()
    {
        if (_currentLinearBytes > _peakLinearBytes)
        {
            _peakLinearBytes = _currentLinearBytes;
        }
        if (_currentHostBytes > _peakHostBytes)
        {
            _peakHostBytes = _currentHostBytes;
        }
        long joint = _currentLinearBytes + _currentHostBytes;
        if (joint > _peakJointBytes)
        {
            _peakJointBytes = joint;
        }
    }

    private void AdjustResidentCountLocked(BrowserResidentImageCategory category, int delta)
    {
        switch (category)
        {
            case BrowserResidentImageCategory.CleanFrame:
                _cleanFrameCount += delta;
                break;
            case BrowserResidentImageCategory.DirtyImage:
                _dirtyImageCount += delta;
                break;
            case BrowserResidentImageCategory.HistoricalImage:
                _historicalImageCount += delta;
                break;
        }
    }

    private static BrowserLinearMemoryCategory MapResidentCategory(BrowserResidentImageCategory category) => category switch
    {
        BrowserResidentImageCategory.CleanFrame => BrowserLinearMemoryCategory.CleanFrames,
        BrowserResidentImageCategory.DirtyImage => BrowserLinearMemoryCategory.DirtyImages,
        BrowserResidentImageCategory.HistoricalImage => BrowserLinearMemoryCategory.HistoricalImages,
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, null),
    };

    private BrowserMemorySnapshot SnapshotLocked() => new()
    {
        RuntimeAndFoundationBytes = _linearBytes[(int)BrowserLinearMemoryCategory.RuntimeAndFoundation],
        StackReserveBytes = _linearBytes[(int)BrowserLinearMemoryCategory.StackReserve],
        OwnedValuesBytes = _linearBytes[(int)BrowserLinearMemoryCategory.OwnedValues],
        CleanFramesBytes = _linearBytes[(int)BrowserLinearMemoryCategory.CleanFrames],
        DirtyImagesBytes = _linearBytes[(int)BrowserLinearMemoryCategory.DirtyImages],
        HistoricalImagesBytes = _linearBytes[(int)BrowserLinearMemoryCategory.HistoricalImages],
        QueryStateBytes = _linearBytes[(int)BrowserLinearMemoryCategory.QueryState],
        LongValueWorkspaceBytes = _linearBytes[(int)BrowserLinearMemoryCategory.LongValueWorkspace],
        CodecWorkspaceBytes = _linearBytes[(int)BrowserLinearMemoryCategory.CodecWorkspace],
        StoredPhaseBuffersBytes = _linearBytes[(int)BrowserLinearMemoryCategory.StoredPhaseBuffers],
        PreparedTransitionOverlapBytes = _linearBytes[(int)BrowserLinearMemoryCategory.PreparedTransitionOverlap],
        FailureReserveBytes = _linearBytes[(int)BrowserLinearMemoryCategory.FailureReserve],
        AllocatorOverheadBytes = _linearBytes[(int)BrowserLinearMemoryCategory.AllocatorOverhead],
        MailboxArenasBytes = _hostBytes[(int)BrowserHostMemoryCategory.MailboxArenas],
        ImportExportChunkBuffersBytes = _hostBytes[(int)BrowserHostMemoryCategory.ImportExportChunkBuffers],
        BrokerHandleAndAttemptTablesBytes = _hostBytes[(int)BrowserHostMemoryCategory.BrokerHandleAndAttemptTables],
        BrowserApiTemporariesBytes = _hostBytes[(int)BrowserHostMemoryCategory.BrowserApiTemporaries],
        CurrentLinearBytes = _currentLinearBytes,
        CurrentHostBytes = _currentHostBytes,
        PeakLinearBytes = _peakLinearBytes,
        PeakHostBytes = _peakHostBytes,
        PeakJointBytes = _peakJointBytes,
        CleanFrameCount = _cleanFrameCount,
        DirtyImageCount = _dirtyImageCount,
        HistoricalImageCount = _historicalImageCount,
        ActivePinCount = _activePinCount,
        RefusedReservationCount = _refusedReservationCount,
        VerificationOrigin = VerificationOrigin,
    };
}

/// <summary>JavaScript ArrayBuffer refresh mode for wasm32 linear memory (II-14 §10, T-PLAT-15).</summary>
public enum WasmMemoryBufferMode
{
    /// <summary>Fixed-length buffer: memory growth detaches prior JavaScript typed-array views immediately.</summary>
    FixedLength,

    /// <summary>Resizable buffer: memory growth updates length, but generation-checked views must still be reacquired across growth boundaries.</summary>
    Resizable,
}

/// <summary>Outcome of attempting to grow a <see cref="VersionedLinearMemoryBuffer"/> (II-14 §10, T-PLAT-15).</summary>
public sealed record WasmMemoryGrowthResult(
    bool Succeeded,
    uint PreviousPages,
    uint CurrentPages,
    ulong MemoryGeneration,
    string? RefusalReason,
    string Detail);

/// <summary>Outcome of validating a 32-bit wasm pointer + length span without overflow (II-14 §10, T-PLAT-15).</summary>
public sealed record WasmSpanValidationResult(
    bool IsValid,
    uint Pointer,
    uint Length,
    ulong EndOffset,
    string? RefusalReason,
    string Detail);

/// <summary>Outcome of executing a view-guarded direct or broker read into <see cref="VersionedLinearMemoryBuffer"/> (II-14 §10, T-PLAT-15).</summary>
public sealed record LinearMemoryTransferOutcome(
    bool Succeeded,
    TransferReceipt? Receipt,
    ulong MemoryGenerationAtCopy,
    bool ReacquiredAfterGrowth,
    string? RefusalReason,
    string Detail);

/// <summary>
/// Scoped JavaScript typed-array view guard over <see cref="VersionedLinearMemoryBuffer"/> (II-14 §10, T-PLAT-15).
/// Invalidated/detached immediately upon linear memory growth; must never be held across async acquisition or broker wait boundaries.
/// </summary>
public sealed class LinearMemoryViewGuard : IDisposable
{
    private readonly VersionedLinearMemoryBuffer _buffer;
    private int _disposed;

    internal LinearMemoryViewGuard(VersionedLinearMemoryBuffer buffer, ulong capturedGeneration, uint pointer, uint length)
    {
        _buffer = buffer;
        CapturedGeneration = capturedGeneration;
        Pointer = pointer;
        Length = length;
    }

    public ulong CapturedGeneration { get; }

    public uint Pointer { get; }

    public uint Length { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>True when a fixed-length buffer detached this view due to growth or when disposed (II-14 §10).</summary>
    public bool IsDetached => IsDisposed || (_buffer.Mode == WasmMemoryBufferMode.FixedLength && _buffer.MemoryGeneration != CapturedGeneration);

    /// <summary>True whenever the underlying memory grew or reconfigured since this view was acquired.</summary>
    public bool NeedsReacquisition => IsDisposed || _buffer.MemoryGeneration != CapturedGeneration;

    /// <summary>Borrow the live memory slice only if this view is still bound to the current memory generation.</summary>
    public bool TryGetMemory(out Memory<byte> memory, out string? refusalReason)
    {
        if (IsDisposed)
        {
            memory = default;
            refusalReason = "WasmMemory.ViewDisposed";
            return false;
        }
        return _buffer.TryGetSliceForView(this, out memory, out refusalReason);
    }

    /// <summary>Borrow the live byte span only if this view is still bound to the current memory generation.</summary>
    public bool TryGetSpan(out Span<byte> span, out string? refusalReason)
    {
        if (TryGetMemory(out Memory<byte> mem, out refusalReason))
        {
            span = mem.Span;
            return true;
        }
        span = default;
        return false;
    }

    /// <summary>Access the live span or throw an explicit invalid-view exception on stale/detached views.</summary>
    public Span<byte> GetLiveSpan()
    {
        if (!TryGetSpan(out Span<byte> span, out string? refusal))
        {
            throw new InvalidOperationException($"{refusal}: LinearMemoryViewGuard(gen={CapturedGeneration}, ptr=0x{Pointer:X}, len={Length}) is no longer valid (currentGen={_buffer.MemoryGeneration}).");
        }
        return span;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _buffer.ReleaseView();
        }
    }
}

/// <summary>
/// Models wasm32 fixed/resizable linear memory growth, view invalidation/detachment, checked 32-bit pointer+length
/// arithmetic, and prohibition of live JS views across async boundaries (II-14 §10, T-PLAT-15).
/// </summary>
public sealed class VersionedLinearMemoryBuffer
{
    /// <summary>Core WebAssembly page size: 64 KiB.</summary>
    public const int WasmPageSizeBytes = 65_536;

    /// <summary>Core wasm32 memory-type validation ceiling: 65,536 pages (4 GiB) — a validation ceiling, NOT an allocation promise (II-14 §10).</summary>
    public const uint MaxWasm32Pages = 65_536;

    /// <summary>4 GiB (<c>0x1_0000_0000</c>) wasm32 validation ceiling in bytes.</summary>
    public const ulong MaxWasm32ValidationCeilingBytes = (ulong)MaxWasm32Pages * WasmPageSizeBytes;

    private readonly Lock _gate = new();
    private readonly uint _hostAllocationLimitPages;
    private readonly bool _allocateBacking;
    private byte[]? _backing;
    private uint _currentPages;
    private ulong _memoryGeneration = 1;
    private int _activeViewCount;

    public VersionedLinearMemoryBuffer(
        uint initialPages,
        uint declaredMaxPages = MaxWasm32Pages,
        WasmMemoryBufferMode mode = WasmMemoryBufferMode.FixedLength,
        uint? hostAllocationLimitPages = null,
        bool allocateBacking = true)
    {
        if (declaredMaxPages > MaxWasm32Pages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(declaredMaxPages),
                $"Declared maximum wasm32 pages ({declaredMaxPages}) exceeds core validation ceiling {MaxWasm32Pages} (4 GiB).");
        }
        if (initialPages > declaredMaxPages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialPages),
                $"Initial pages ({initialPages}) cannot exceed declaredMaxPages ({declaredMaxPages}).");
        }
        if (hostAllocationLimitPages is { } hostLimit && hostLimit < initialPages)
        {
            throw new ArgumentOutOfRangeException(
                nameof(hostAllocationLimitPages),
                $"Host allocation limit ({hostLimit} pages) cannot be smaller than initialPages ({initialPages}).");
        }
        if (allocateBacking && (ulong)initialPages * WasmPageSizeBytes > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialPages),
                "Materialized backing exceeds .NET single-array limit; set allocateBacking=false for 4 GiB logical-address arithmetic fixtures.");
        }

        _currentPages = initialPages;
        DeclaredMaxPages = declaredMaxPages;
        Mode = mode;
        _hostAllocationLimitPages = hostAllocationLimitPages ?? declaredMaxPages;
        _allocateBacking = allocateBacking;
        if (allocateBacking)
        {
            _backing = new byte[checked((int)((ulong)initialPages * WasmPageSizeBytes))];
        }
    }

    public uint DeclaredMaxPages { get; }

    public WasmMemoryBufferMode Mode { get; }

    public bool HasMaterializedBacking => _allocateBacking;

    public uint CurrentPages
    {
        get
        {
            lock (_gate)
            {
                return _currentPages;
            }
        }
    }

    public ulong CurrentByteLength => (ulong)CurrentPages * WasmPageSizeBytes;

    public ulong MemoryGeneration
    {
        get
        {
            lock (_gate)
            {
                return _memoryGeneration;
            }
        }
    }

    public int ActiveViewCount
    {
        get
        {
            lock (_gate)
            {
                return _activeViewCount;
            }
        }
    }

    /// <summary>Optional test hook to inject host memory growth failure below the validation ceiling (II-14 §10).</summary>
    public Func<uint, uint, bool>? FailGrowthPredicate { get; set; }

    /// <summary>
    /// Attempt to grow linear memory by <paramref name="deltaPages"/> (II-14 §10, T-PLAT-15).
    /// Growth can fail (validation ceiling, declared max, or host allocation refusal); on success, increments
    /// <see cref="MemoryGeneration"/> and detaches/invalidates all previously acquired <see cref="LinearMemoryViewGuard"/> instances.
    /// </summary>
    public WasmMemoryGrowthResult TryGrow(uint deltaPages)
    {
        lock (_gate)
        {
            uint previous = _currentPages;
            ulong targetPages = (ulong)previous + deltaPages;
            if (targetPages > MaxWasm32Pages)
            {
                return new WasmMemoryGrowthResult(
                    false,
                    previous,
                    previous,
                    _memoryGeneration,
                    "WasmMemory.ExceedsValidationCeiling",
                    $"Requested growth to {targetPages} pages exceeds wasm32 validation ceiling of {MaxWasm32Pages} pages (4 GiB).");
            }
            if (targetPages > DeclaredMaxPages)
            {
                return new WasmMemoryGrowthResult(
                    false,
                    previous,
                    previous,
                    _memoryGeneration,
                    "WasmMemory.ExceedsDeclaredMaximum",
                    $"Requested growth to {targetPages} pages exceeds declared maximum {DeclaredMaxPages} pages.");
            }
            if (targetPages > _hostAllocationLimitPages || (FailGrowthPredicate?.Invoke(previous, deltaPages) ?? false))
            {
                return new WasmMemoryGrowthResult(
                    false,
                    previous,
                    previous,
                    _memoryGeneration,
                    "WasmMemory.AllocationGrowthFailed",
                    $"Host failed to allocate wasm32 memory growth from {previous} to {targetPages} pages (validation ceiling is not an allocation promise; II-14 §10).");
            }

            if (deltaPages == 0)
            {
                return new WasmMemoryGrowthResult(true, previous, previous, _memoryGeneration, null, "Zero-page growth succeeded without changing generation.");
            }

            if (_allocateBacking)
            {
                ulong newBytes = targetPages * WasmPageSizeBytes;
                if (newBytes > int.MaxValue)
                {
                    return new WasmMemoryGrowthResult(
                        false,
                        previous,
                        previous,
                        _memoryGeneration,
                        "WasmMemory.AllocationGrowthFailed",
                        $"Materialized backing size {newBytes} exceeds managed array capacity.");
                }

                // Allocate a fresh buffer (modeling ArrayBuffer detachment on growth in FixedLength mode).
                byte[] nextBacking = new byte[(int)newBytes];
                if (_backing is not null)
                {
                    Buffer.BlockCopy(_backing, 0, nextBacking, 0, _backing.Length);
                }
                _backing = nextBacking;
            }

            _currentPages = (uint)targetPages;
            _memoryGeneration++;
            return new WasmMemoryGrowthResult(
                true,
                previous,
                _currentPages,
                _memoryGeneration,
                null,
                $"Grew wasm32 memory {previous} -> {_currentPages} pages (generation={_memoryGeneration}, mode={Mode}).");
        }
    }

    /// <summary>Validate <c>pointer + length</c> in 32-bit wasm address space without 32-bit wraparound (II-14 §10, T-PLAT-15).</summary>
    public static WasmSpanValidationResult ValidateSpanWithinLimit(uint pointer, uint length, ulong currentByteLength)
    {
        ulong end = (ulong)pointer + (ulong)length;
        if (end > MaxWasm32ValidationCeilingBytes)
        {
            return new WasmSpanValidationResult(
                false,
                pointer,
                length,
                end,
                "WasmMemory.PointerLengthOverflow",
                $"wasm32 pointer 0x{pointer:X8} + length 0x{length:X8} = 0x{end:X} overflows 32-bit linear address space (4 GiB ceiling; II-14 §10, T-PLAT-15).");
        }
        if (end > currentByteLength)
        {
            return new WasmSpanValidationResult(
                false,
                pointer,
                length,
                end,
                "WasmMemory.SpanOutOfBounds",
                $"wasm32 span [0x{pointer:X8}, 0x{end:X}) exceeds current linear memory byte length 0x{currentByteLength:X}.");
        }
        return new WasmSpanValidationResult(true, pointer, length, end, null, "Valid wasm32 linear memory span.");
    }

    public WasmSpanValidationResult ValidateSpan(uint pointer, uint length)
    {
        ulong currentBytes = CurrentByteLength;
        return ValidateSpanWithinLimit(pointer, length, currentBytes);
    }

    /// <summary>Acquire a scoped, generation-checked view after validating bounds.</summary>
    public bool TryAcquireView(uint pointer, uint length, [NotNullWhen(true)] out LinearMemoryViewGuard? view, out string? refusalReason)
    {
        lock (_gate)
        {
            WasmSpanValidationResult check = ValidateSpanWithinLimit(pointer, length, (ulong)_currentPages * WasmPageSizeBytes);
            if (!check.IsValid)
            {
                view = null;
                refusalReason = check.RefusalReason;
                return false;
            }

            _activeViewCount++;
            view = new LinearMemoryViewGuard(this, _memoryGeneration, pointer, length);
            refusalReason = null;
            return true;
        }
    }

    /// <summary>
    /// Check that no live JavaScript typed-array view is retained across an asynchronous acquisition or broker wait boundary (II-14 §10).
    /// </summary>
    public bool CanCrossAsyncBoundary(out string? refusalReason)
    {
        lock (_gate)
        {
            if (_activeViewCount > 0)
            {
                refusalReason = "WasmMemory.LiveViewHeldAcrossAsyncBoundary";
                return false;
            }
            refusalReason = null;
            return true;
        }
    }

    public void AssertNoLiveViewsBeforeAsyncBoundary(string boundaryName)
    {
        if (!CanCrossAsyncBoundary(out string? refusal))
        {
            throw new InvalidOperationException(
                $"{refusal}: Cannot cross async/growth boundary '{boundaryName}' while {ActiveViewCount} live LinearMemoryViewGuard view(s) remain held (II-14 §10, T-PLAT-15).");
        }
    }

    /// <summary>
    /// Execute a direct synchronous read directly into a freshly acquired, bounds-checked linear memory view and drop
    /// the view immediately before returning so it can never survive a subsequent growth boundary (II-14 §10, T-PLAT-15).
    /// Requires a direct route (<see cref="BrowserRouteKind.DirectPreparedHandle"/> or <see cref="BrowserRouteKind.PrestagedDirectOnly"/>).
    /// </summary>
    public LinearMemoryTransferOutcome ExecuteDirectReadIntoLinearMemory(
        BrowserPositionedFile file,
        ulong fileOffset,
        uint wasmPointer,
        uint length,
        ulong maxFormatExtent = BrowserReceiptTranslator.DefaultFormatExtentLimit,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        if (file.Session.Route is not (BrowserRouteKind.DirectPreparedHandle or BrowserRouteKind.PrestagedDirectOnly))
        {
            return new LinearMemoryTransferOutcome(
                false,
                null,
                MemoryGeneration,
                false,
                "WasmMemory.DirectReadRequiresDirectRoute",
                $"Direct view-guarded read requires a direct route, not {file.Session.Route}; broker routes must use ExecuteBrokerReadIntoLinearMemory without holding a live view across the wait (II-14 §10).");
        }

        BrowserRangeValidation fileRange = BrowserReceiptTranslator.ValidateRange(fileOffset, length, maxFormatExtent);
        if (!fileRange.IsValid)
        {
            return new LinearMemoryTransferOutcome(false, null, MemoryGeneration, false, fileRange.RefusalReason, fileRange.Detail);
        }

        if (!_allocateBacking)
        {
            return new LinearMemoryTransferOutcome(
                false,
                null,
                MemoryGeneration,
                false,
                "WasmMemory.NoMaterializedBacking",
                "Cannot transfer bytes into a logical-only linear memory fixture without materialized backing.");
        }

        if (!TryAcquireView(wasmPointer, length, out LinearMemoryViewGuard? view, out string? spanRefusal))
        {
            return new LinearMemoryTransferOutcome(
                false,
                null,
                MemoryGeneration,
                false,
                spanRefusal,
                $"Rejected invalid linear memory span (ptr=0x{wasmPointer:X8}, len={length}) before touching storage.");
        }

        using (view)
        {
            if (!view.TryGetMemory(out Memory<byte> dest, out string? viewRefusal))
            {
                return new LinearMemoryTransferOutcome(false, null, MemoryGeneration, false, viewRefusal, "Acquired view became invalid before direct read.");
            }

            TransferReceipt receipt = file.ReadAt(fileOffset, dest, cancellation);

            // Detect concurrent memory growth that detached the view during the direct transfer (II-14 §10).
            if (view.NeedsReacquisition)
            {
                string detachedCode = Mode == WasmMemoryBufferMode.FixedLength
                    ? "WasmMemory.StaleDetachedView"
                    : "WasmMemory.ViewRequiresReacquisition";
                return new LinearMemoryTransferOutcome(
                    false,
                    receipt,
                    MemoryGeneration,
                    ReacquiredAfterGrowth: false,
                    detachedCode,
                    $"Linear memory grew during direct read (viewGen={view.CapturedGeneration}, currentGen={MemoryGeneration}); stale destination buffer cannot be treated as live.");
            }

            bool ok = receipt.Status == TransferStatus.Complete && receipt.ProvenPrefixBytes == length;
            return new LinearMemoryTransferOutcome(
                ok,
                receipt,
                view.CapturedGeneration,
                ReacquiredAfterGrowth: false,
                ok ? null : $"BrowserRead.{receipt.Status}",
                ok ? $"Direct read transferred {receipt.ProvenPrefixBytes} bytes into view generation {view.CapturedGeneration}." : $"Direct read settled with {receipt.Status} ({receipt.ProvenPrefixBytes}/{length} bytes).");
        }
    }

    /// <summary>
    /// Execute a broker read using a separate fixed arena buffer outside growable linear memory, forbid holding any live
    /// JS view across the broker wait boundary, and reacquire a fresh view at the current memory generation ONLY after
    /// the terminal read result arrives (II-14 §10, T-PLAT-15).
    /// </summary>
    public LinearMemoryTransferOutcome ExecuteBrokerReadIntoLinearMemory(
        BrowserPositionedFile file,
        ulong fileOffset,
        uint wasmPointer,
        uint length,
        ulong maxFormatExtent = BrowserReceiptTranslator.DefaultFormatExtentLimit,
        Action? onAfterBrokerTransferBeforeReacquire = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        if (file.Session.Route != BrowserRouteKind.BrokerOwnedHandle)
        {
            return new LinearMemoryTransferOutcome(
                false,
                null,
                MemoryGeneration,
                false,
                "WasmMemory.BrokerReadRequiresBrokerRoute",
                $"Broker view-guarded read requires BrokerOwnedHandle route, not {file.Session.Route}.");
        }

        if (!CanCrossAsyncBoundary(out string? asyncRefusal))
        {
            return new LinearMemoryTransferOutcome(
                false,
                null,
                MemoryGeneration,
                false,
                asyncRefusal,
                "Cannot enter broker transfer while a live LinearMemoryViewGuard is held (II-14 §10, T-PLAT-15).");
        }

        BrowserRangeValidation fileRange = BrowserReceiptTranslator.ValidateRange(fileOffset, length, maxFormatExtent);
        if (!fileRange.IsValid)
        {
            return new LinearMemoryTransferOutcome(false, null, MemoryGeneration, false, fileRange.RefusalReason, fileRange.Detail);
        }

        if (!_allocateBacking)
        {
            return new LinearMemoryTransferOutcome(
                false,
                null,
                MemoryGeneration,
                false,
                "WasmMemory.NoMaterializedBacking",
                "Cannot transfer bytes into a logical-only linear memory fixture without materialized backing before touching storage.");
        }

        if (length > (uint)Array.MaxLength)
        {
            return new LinearMemoryTransferOutcome(
                false,
                null,
                MemoryGeneration,
                false,
                "WasmMemory.LengthExceedsHostBuffer",
                $"Requested transfer length {length} exceeds host staging buffer capacity.");
        }

        WasmSpanValidationResult initialSpan = ValidateSpan(wasmPointer, length);
        if (!initialSpan.IsValid)
        {
            return new LinearMemoryTransferOutcome(false, null, MemoryGeneration, false, initialSpan.RefusalReason, initialSpan.Detail);
        }

        ulong genBeforeBroker = MemoryGeneration;
        byte[] separateStaging = length > 0 ? new byte[length] : [];
        TransferReceipt receipt = file.ReadAt(fileOffset, separateStaging, cancellation);

        onAfterBrokerTransferBeforeReacquire?.Invoke();

        bool readOk = receipt.Status == TransferStatus.Complete && receipt.ProvenPrefixBytes == length;
        if (!readOk)
        {
            return new LinearMemoryTransferOutcome(
                false,
                receipt,
                MemoryGeneration,
                MemoryGeneration != genBeforeBroker,
                $"BrowserRead.{receipt.Status}",
                $"Broker read settled with {receipt.Status} ({receipt.ProvenPrefixBytes}/{length} bytes); no bytes copied into linear memory.");
        }

        // Re-validate and copy atomically under _gate so a concurrent TryGrow cannot detach _backing mid-copy.
        if (!TryCopyIntoCurrentGenerationLocked(wasmPointer, separateStaging, out ulong copiedGeneration, out string? postRefusal))
        {
            return new LinearMemoryTransferOutcome(
                false,
                receipt,
                MemoryGeneration,
                MemoryGeneration != genBeforeBroker,
                postRefusal,
                "Post-transfer linear memory span reacquisition failed.");
        }

        return new LinearMemoryTransferOutcome(
            true,
            receipt,
            copiedGeneration,
            ReacquiredAfterGrowth: copiedGeneration != genBeforeBroker,
            null,
            $"Copied {length} proven bytes from broker staging into freshly reacquired view generation {copiedGeneration}.");
    }

    private bool TryCopyIntoCurrentGenerationLocked(uint wasmPointer, ReadOnlySpan<byte> source, out ulong copiedGeneration, out string? refusalReason)
    {
        lock (_gate)
        {
            copiedGeneration = _memoryGeneration;
            WasmSpanValidationResult check = ValidateSpanWithinLimit(wasmPointer, (uint)source.Length, (ulong)_currentPages * WasmPageSizeBytes);
            if (!check.IsValid)
            {
                refusalReason = check.RefusalReason;
                return false;
            }
            if (!_allocateBacking || _backing is null)
            {
                refusalReason = "WasmMemory.NoMaterializedBacking";
                return false;
            }

            source.CopyTo(_backing.AsSpan(checked((int)wasmPointer), source.Length));
            refusalReason = null;
            return true;
        }
    }

    internal bool TryGetSliceForView(LinearMemoryViewGuard view, out Memory<byte> memory, out string? refusalReason)
    {
        lock (_gate)
        {
            if (view.CapturedGeneration != _memoryGeneration)
            {
                memory = default;
                refusalReason = Mode == WasmMemoryBufferMode.FixedLength
                    ? "WasmMemory.StaleDetachedView"
                    : "WasmMemory.ViewRequiresReacquisition";
                return false;
            }
            if (!_allocateBacking || _backing is null)
            {
                memory = default;
                refusalReason = "WasmMemory.NoMaterializedBacking";
                return false;
            }

            memory = _backing.AsMemory(checked((int)view.Pointer), checked((int)view.Length));
            refusalReason = null;
            return true;
        }
    }

    internal void ReleaseView()
    {
        lock (_gate)
        {
            if (_activeViewCount > 0)
            {
                _activeViewCount--;
            }
        }
    }
}

/// <summary>
/// Checked 64-bit file-offset and page-boundary validation independent of wasm32 pointers (II-14 §10, T-PLAT-15).
/// Exercises the <c>0x1_0000_0000</c> high-word arithmetic fixture while still enforcing the selected format's extent limit.
/// </summary>
public static class BrowserFileOffsetValidation
{
    /// <summary>High-word 64-bit offset witness (<c>0x1_0000_0000</c> = 4 GiB) from II-14 §10.</summary>
    public const ulong HighWordWitnessOffset = 0x1_0000_0000UL;

    public static ulong CombineUnsignedFileOffsetWords(uint lowWord, uint highWord) =>
        BrowserMailbox.CombineUnsignedWords(lowWord, highWord);

    public static BrowserRangeValidation ValidatePageRange(
        ulong pageNumber,
        uint pageSize,
        ulong maximumPageNumber,
        ulong maximumFileExtent,
        ulong? observedFileExtent = null)
    {
        if (pageSize == 0)
        {
            return new BrowserRangeValidation(
                false,
                default,
                "BrowserRange.InvalidPageSize",
                "Page size must be greater than zero.");
        }

        PageRangeRefusal pageRefusal = PageReads.TryPageRange(
            pageNumber,
            pageSize,
            maximumPageNumber,
            maximumFileExtent,
            BrowserReceiptTranslator.MaxSafeJsInteger,
            out ByteRange range);

        if (pageRefusal != PageRangeRefusal.None)
        {
            string refusalCode = pageRefusal switch
            {
                PageRangeRefusal.Overflow => "BrowserRange.OffsetCountOverflow",
                PageRangeRefusal.BeyondProfileExtent => "BrowserRange.ExceedsFormatExtentLimit",
                PageRangeRefusal.BeyondBackendLimit => "BrowserRange.ExceedsSafeJsInteger",
                PageRangeRefusal.PageOutsideReferenceDomain => "BrowserRange.PageOutsideReferenceDomain",
                _ => $"BrowserRange.{pageRefusal}",
            };
            return new BrowserRangeValidation(
                false,
                default,
                refusalCode,
                $"Page {pageNumber} (pageSize={pageSize}) refused: {pageRefusal}.");
        }

        BrowserRangeValidation jsCheck = BrowserReceiptTranslator.ValidateRange(range.Start, range.Length, maximumFileExtent);
        if (!jsCheck.IsValid)
        {
            return jsCheck;
        }

        if (observedFileExtent is { } extent && range.End > extent)
        {
            string reason = range.Start < extent
                ? "BrowserRange.FinalPartialPageBeyondExtent"
                : "BrowserRange.PageBeyondFileExtent";
            return new BrowserRangeValidation(
                false,
                range,
                reason,
                $"Page {pageNumber} range {range} extends beyond observed file extent 0x{extent:X} (partial/truncated pages are never zero-filled).");
        }

        return new BrowserRangeValidation(true, range, null, $"Validated 64-bit page range {range}.");
    }
}
