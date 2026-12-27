namespace CalcDb.Storage.Browser;

/// <summary>
/// Browser admission profiles from Figure F-164 (II-14 §9, T-PLAT-18, T-PLAT-19, T-PLAT-22).
/// Selected by measured capability; none claims live Windows ACE lock-file sharing over an OPFS file.
/// </summary>
public enum BrowserAdmissionProfile
{
    ExclusiveDirect,
    ExclusiveBroker,
    QualifiedNativeReaders,
    CooperatingReaderFallback,
    PrestagedFallbackNoSab,
}

/// <summary>Decision returned when checking a browser admission profile, handle mode, or runtime open (II-14 §9).</summary>
public sealed record BrowserAdmissionDecision(
    bool IsAdmitted,
    BrowserAdmissionProfile? SelectedProfile,
    string? RefusalReason,
    string Detail)
{
    /// <summary>Browser admission profiles never claim live Windows ACE <c>.laccdb</c>/<c>.ldb</c> interoperability.</summary>
    public bool ClaimsNativeAceLockInterop => false;
}

/// <summary>Evidence bundle required to evaluate reopening D-WASM-1 with JSPI / stack suspension (II-14 §2, WASM-ALT, T-PLAT-22).</summary>
public sealed record JspiReopeningEvidence(
    bool IdentifiesSuspendedStack,
    bool SpecifiesAllowedEventHandlers,
    bool ProvesReentryAdmissionBoundary,
    bool ProvesNestedCallbackOwnership,
    bool ProvesCloseAndCancellationInteraction,
    bool ObservedInTargetCalcVbaBuild);

/// <summary>
/// Policy checks governing browser admission profiles, prohibited <c>readwrite-unsafe</c> mode,
/// requested-vs-effective mode verification, no-SAB prestaged restrictions, and JSPI reopening gates (II-14 §§2, 4, 9).
/// </summary>
public static class BrowserAdmissionPolicy
{
    public const string BannedReadWriteUnsafeMode = "readwrite-unsafe";

    /// <summary>
    /// Rejects <c>readwrite-unsafe</c> unconditionally (II-14 §9).
    /// Also distinguishes requested mode from effective mode so an ignored browser option is never promoted.
    /// </summary>
    public static BrowserAdmissionDecision ValidateRequestedHandleMode(string? modeRequested, string? modeEffective)
    {
        if (string.Equals(modeRequested, BannedReadWriteUnsafeMode, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modeEffective, BannedReadWriteUnsafeMode, StringComparison.OrdinalIgnoreCase))
        {
            return new BrowserAdmissionDecision(
                false,
                null,
                "NotModelled.ReadWriteUnsafeSelection",
                "Selecting 'readwrite-unsafe' is prohibited: it removes initial writer exclusion without a native coherence/rebase protocol (II-14 §9).");
        }

        return new BrowserAdmissionDecision(true, null, null, "Requested handle mode is permitted.");
    }

    /// <summary>
    /// Select a reader-only admission profile from tested browser capabilities (II-14 §9, F-164, T-PLAT-18).
    /// An accepted <c>read-only</c> option that was ignored by the browser does not qualify <see cref="BrowserAdmissionProfile.QualifiedNativeReaders"/>.
    /// </summary>
    public static BrowserAdmissionDecision SelectReaderProfile(
        BrowserFaultProfile faultProfile,
        bool nativeReadOnlyRequested,
        bool nativeReadOnlyEffectiveVerified,
        bool writerDenialVerified)
    {
        ArgumentNullException.ThrowIfNull(faultProfile);

        if (nativeReadOnlyRequested &&
            faultProfile.SupportsNativeReadOnlyAccessHandle &&
            nativeReadOnlyEffectiveVerified &&
            writerDenialVerified)
        {
            return new BrowserAdmissionDecision(
                true,
                BrowserAdmissionProfile.QualifiedNativeReaders,
                null,
                "Qualified native read-only access handles verified (many readers + continuous writer denial).");
        }

        if (faultProfile.SupportsCooperatingWebLocks)
        {
            return new BrowserAdmissionDecision(
                true,
                BrowserAdmissionProfile.CooperatingReaderFallback,
                null,
                nativeReadOnlyRequested && !nativeReadOnlyEffectiveVerified
                    ? "Native read-only option was not verified effective; falling back to cooperating shared Web Lock + retained File source (II-14 §9)."
                    : "Selected cooperating shared Web Lock + retained File source reader profile (all host mutators must take exclusive lock).");
        }

        if (!faultProfile.SupportsSharedArrayBuffer)
        {
            return new BrowserAdmissionDecision(
                true,
                BrowserAdmissionProfile.PrestagedFallbackNoSab,
                null,
                "No SharedArrayBuffer and no cooperating reader lock; restricted to prestaged direct handles only (WASM-ALT, T-PLAT-22).");
        }

        return new BrowserAdmissionDecision(
            false,
            null,
            "NotModelled.BrowserSharedReadersUnqualified",
            "Neither verified native read-only handles nor cooperating Web Locks are available for many-reader admission (II-14 §9).");
    }

    /// <summary>
    /// Evaluate whether a runtime dynamic open/create is admitted under <see cref="BrowserAdmissionProfile.PrestagedFallbackNoSab"/>
    /// (II-14 §4, WASM-ALT, T-PLAT-22). Unprepared paths remain visible named refusals rather than hidden coverage.
    /// </summary>
    public static BrowserAdmissionDecision EvaluatePrestagedOpen(
        string canonicalEntryKey,
        IReadOnlySet<string> prestagedCanonicalKeys)
    {
        ArgumentNullException.ThrowIfNull(prestagedCanonicalKeys);
        if (prestagedCanonicalKeys.Contains(canonicalEntryKey))
        {
            return new BrowserAdmissionDecision(
                true,
                BrowserAdmissionProfile.PrestagedFallbackNoSab,
                null,
                $"Entry '{canonicalEntryKey}' was prestaged prior to entering VBA.");
        }

        return new BrowserAdmissionDecision(
            false,
            BrowserAdmissionProfile.PrestagedFallbackNoSab,
            "NotModelled.BrowserDynamicOpenWithoutSharedMemory",
            $"Entry '{canonicalEntryKey}' is not in the prestaged set; dynamic runtime acquisition without SharedArrayBuffer remains incomplete WASM coverage (II-14 §4, WASM-ALT, T-PLAT-22).");
    }

    /// <summary>
    /// Gate any proposed JSPI/stack-suspension reopening of D-WASM-1 (II-14 §2, WASM-ALT, T-PLAT-22).
    /// </summary>
    public static BrowserAdmissionDecision EvaluateJspiReopening(JspiReopeningEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (evidence.IdentifiesSuspendedStack &&
            evidence.SpecifiesAllowedEventHandlers &&
            evidence.ProvesReentryAdmissionBoundary &&
            evidence.ProvesNestedCallbackOwnership &&
            evidence.ProvesCloseAndCancellationInteraction &&
            evidence.ObservedInTargetCalcVbaBuild)
        {
            return new BrowserAdmissionDecision(
                true,
                null,
                null,
                "JSPI reopening evidence satisfies D-WASM-1 blocking, callback, Close, and reentry ownership checks.");
        }

        return new BrowserAdmissionDecision(
            false,
            null,
            "NotModelled.BrowserJspiUnqualified",
            "JSPI / stack-suspension alternative lacks complete stack, event-handler, reentry, nested-callback, Close, or target-CalcVBA evidence (II-14 §2, WASM-ALT, T-PLAT-22).");
    }
}

/// <summary>Lock mode requested from <see cref="CooperatingWebLockCoordinator"/> (II-14 §9).</summary>
public enum CooperatingLockMode
{
    Shared,
    Exclusive,
}

/// <summary>Host operation class taking a cooperating Web Lock (all mutators MUST take Exclusive; II-14 §9).</summary>
public enum CooperatingHostOperation
{
    ReaderSession,
    WriterSession,
    Replacement,
    ImportPublication,
    Removal,
    RebuildPublication,
}

/// <summary>Typed refusal reasons from <see cref="CooperatingWebLockCoordinator"/>.</summary>
public enum BrowserLockRefusal
{
    None,
    StealProhibited,
    MutatorRequiresExclusiveLock,
    IncompatibleLockHeldByAnotherOwner,
    AncestorIncompatibleLockReentry,
    StoragePartitionMismatch,
}

/// <summary>Outcome of requesting a cooperating Web Lock grant (II-14 §9, T-PLAT-18, T-PLAT-19).</summary>
public sealed record CooperatingLockGrantResult(
    bool Granted,
    CooperatingLockGrant? Grant,
    BrowserLockRefusal Refusal,
    string? RefusalReason,
    string Detail);

/// <summary>
/// Live cooperating Web Lock grant held until explicitly released (II-14 §9).
/// For reader sessions, release immediately invalidates any attached <see cref="RetainedReaderSource"/> so no
/// reload can continue after writer exclusion ends.
/// </summary>
public sealed class CooperatingLockGrant : IBrowserLease
{
    private readonly CooperatingWebLockCoordinator _coordinator;
    private int _released;

    internal CooperatingLockGrant(
        CooperatingWebLockCoordinator coordinator,
        string leaseId,
        string storagePartitionId,
        string canonicalEntryKey,
        string ownerId,
        CooperatingLockMode mode,
        CooperatingHostOperation operation,
        RetainedReaderSource? readerSource)
    {
        _coordinator = coordinator;
        LeaseId = leaseId;
        StoragePartitionId = storagePartitionId;
        CanonicalEntryKey = canonicalEntryKey;
        OwnerId = ownerId;
        Mode = mode;
        Operation = operation;
        ReaderSource = readerSource;
    }

    public string LeaseId { get; }

    public string StoragePartitionId { get; }

    public string CanonicalEntryKey { get; }

    public string OwnerId { get; }

    public CooperatingLockMode Mode { get; }

    public CooperatingHostOperation Operation { get; }

    public RetainedReaderSource? ReaderSource { get; }

    public bool IsHeld => Volatile.Read(ref _released) == 0;

    public bool IsExclusive => Mode == CooperatingLockMode.Exclusive;

    public DateTimeOffset? ReleasedAtUtc { get; private set; }

    public void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            ReaderSource?.Invalidate("Cooperating Web Lock grant released (II-14 §9).");
            ReleasedAtUtc = TimeProvider.System.GetUtcNow();
            _coordinator.ReleaseGrant(this);
        }
    }

    public void Dispose() => Release();
}

/// <summary>
/// Retained File/Blob-style reader source bound to a shared cooperating Web Lock grant (II-14 §9, T-PLAT-18, T-PLAT-19).
/// Validates both lease liveness and entry incarnation on every bounded slice read; never silently reopens on
/// removal/recreation or <c>NotReadableError</c>.
/// </summary>
public sealed class RetainedReaderSource
{
    private readonly Func<ulong> _currentIncarnationProvider;
    private readonly Func<ulong, Span<byte>, BrowserPrimitiveResult> _sliceReader;
    private readonly Lock _gate = new();
    private bool _invalidated;
    private string? _invalidationReason;

    public RetainedReaderSource(
        string canonicalEntryKey,
        ulong capturedIncarnation,
        Func<ulong> currentIncarnationProvider,
        Func<ulong, Span<byte>, BrowserPrimitiveResult> sliceReader)
    {
        CanonicalEntryKey = canonicalEntryKey;
        CapturedIncarnation = capturedIncarnation;
        _currentIncarnationProvider = currentIncarnationProvider;
        _sliceReader = sliceReader;
    }

    public string CanonicalEntryKey { get; }

    public ulong CapturedIncarnation { get; }

    public bool IsLive
    {
        get
        {
            lock (_gate)
            {
                return !_invalidated;
            }
        }
    }

    public string? InvalidationReason
    {
        get
        {
            lock (_gate)
            {
                return _invalidationReason;
            }
        }
    }

    /// <summary>Counts explicit ArrayBuffer-style slice copies charged to the FileReaderSync fallback cost ledger (II-14 §9).</summary>
    public long SliceCopyCount { get; private set; }

    public long SliceCopyBytes { get; private set; }

    internal void Invalidate(string reason)
    {
        lock (_gate)
        {
            _invalidated = true;
            _invalidationReason ??= reason;
        }
    }

    /// <summary>
    /// Read a bounded slice from the retained source. Refuses after lease release and fails with <c>NotReadableError</c>
    /// if the underlying entry was removed/recreated (incarnation changed) — never reopens and mixes views (II-14 §9, T-PLAT-19).
    /// </summary>
    public BrowserPrimitiveResult ReadSlice(ulong offset, Span<byte> destination)
    {
        lock (_gate)
        {
            if (_invalidated)
            {
                return BrowserPrimitiveResult.Failure(
                    nativeCauseCode: BrowserReceiptTranslator.CauseSessionRevoked,
                    exceptionName: "InvalidStateError",
                    detail: $"Reader reload refused after grant release: {_invalidationReason}",
                    threwException: true);
            }
        }

        ulong liveIncarnation = _currentIncarnationProvider();
        if (liveIncarnation != CapturedIncarnation)
        {
            Invalidate($"Entry '{CanonicalEntryKey}' incarnation changed ({CapturedIncarnation} -> {liveIncarnation}); stale File snapshot cannot reopen or mix pages (II-14 §9, T-PLAT-19).");
            return BrowserPrimitiveResult.Failure(
                nativeCauseCode: BrowserReceiptTranslator.CauseNotReadable,
                exceptionName: "NotReadableError",
                detail: $"Stale File source for '{CanonicalEntryKey}': expected incarnation {CapturedIncarnation}, observed {liveIncarnation}.",
                threwException: true);
        }

        BrowserPrimitiveResult result = _sliceReader(offset, destination);
        if (result.Succeeded && result.RawByteCount.HasValue)
        {
            lock (_gate)
            {
                SliceCopyCount++;
                SliceCopyBytes += checked((long)result.RawByteCount.Value);
            }
        }
        return result;
    }
}

/// <summary>
/// Cooperating shared/exclusive Web-Lock-style lease coordinator keyed by <c>(StoragePartitionId, CanonicalEntryKey)</c>
/// (II-14 §9, F-164, T-PLAT-18, T-PLAT-19).
/// Prohibits <c>steal</c>, enforces continuous writer exclusion while any shared reader is live, detects incompatible
/// ancestor reentry before deadlock, and honestly declares that cooperating locks do not exclude non-participating code.
/// </summary>
public sealed class CooperatingWebLockCoordinator
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<CooperatingLockGrant>> _heldByKey = new(StringComparer.Ordinal);
    private readonly List<string> _auditLog = [];
    private long _nextLeaseId;

    public CooperatingWebLockCoordinator(string storagePartitionId)
    {
        if (string.IsNullOrWhiteSpace(storagePartitionId))
        {
            throw new ArgumentException("StoragePartitionId is required.", nameof(storagePartitionId));
        }
        StoragePartitionId = storagePartitionId;
    }

    public string StoragePartitionId { get; }

    /// <summary>Honest limit: Web Locks coordinates cooperating host code only, not non-participating bypass writers (II-14 §9, T-PLAT-19).</summary>
    public bool ExcludesNonParticipatingCode => false;

    /// <summary>Honest limit: browser Web Locks never participates in Windows ACE <c>.laccdb</c>/<c>.ldb</c> locking (II-14 §9).</summary>
    public bool ParticipatesInNativeAceLockProtocol => false;

    public IReadOnlyList<string> AuditLog
    {
        get
        {
            lock (_gate)
            {
                return [.. _auditLog];
            }
        }
    }

    /// <summary>
    /// Request a cooperating Web Lock on <paramref name="canonicalEntryKey"/>.
    /// Rejects <paramref name="steal"/>, rejects non-exclusive locks for mutators, detects incompatible ancestor reentry,
    /// and enforces continuous writer exclusion while any shared reader grant remains live.
    /// </summary>
    public CooperatingLockGrantResult TryAcquire(
        string storagePartitionId,
        string canonicalEntryKey,
        string ownerId,
        CooperatingLockMode mode,
        CooperatingHostOperation operation,
        bool steal = false,
        IReadOnlySet<string>? ancestorOwnerIds = null,
        RetainedReaderSource? readerSource = null)
    {
        if (steal)
        {
            return new CooperatingLockGrantResult(
                false,
                null,
                BrowserLockRefusal.StealProhibited,
                "NotModelled.WebLockStealProhibited",
                "Web Locks 'steal' invalidates exclusivity while prior code continues and is prohibited (II-14 §9).");
        }

        if (!string.Equals(storagePartitionId, StoragePartitionId, StringComparison.Ordinal))
        {
            return new CooperatingLockGrantResult(
                false,
                null,
                BrowserLockRefusal.StoragePartitionMismatch,
                "BrowserLock.StoragePartitionMismatch",
                $"Requested partition '{storagePartitionId}' does not match coordinator partition '{StoragePartitionId}' (II-14 §9).");
        }

        if (operation != CooperatingHostOperation.ReaderSession && mode != CooperatingLockMode.Exclusive)
        {
            return new CooperatingLockGrantResult(
                false,
                null,
                BrowserLockRefusal.MutatorRequiresExclusiveLock,
                "BrowserLock.MutatorRequiresExclusiveLock",
                $"Host mutator '{operation}' must acquire an Exclusive cooperating lock on '{canonicalEntryKey}' (II-14 §9).");
        }

        lock (_gate)
        {
            if (!_heldByKey.TryGetValue(canonicalEntryKey, out List<CooperatingLockGrant>? holders))
            {
                holders = [];
                _heldByKey[canonicalEntryKey] = holders;
            }

            // Scan all incompatible holders for self/ancestor reentry FIRST so a sibling holder never masks deadlock (II-14 §9).
            CooperatingLockGrant? blockingOther = null;
            foreach (CooperatingLockGrant existing in holders)
            {
                bool incompatible = mode == CooperatingLockMode.Exclusive || existing.Mode == CooperatingLockMode.Exclusive;
                if (!incompatible)
                {
                    continue;
                }

                bool sameOrAncestorOwner =
                    string.Equals(existing.OwnerId, ownerId, StringComparison.Ordinal) ||
                    (ancestorOwnerIds is not null && ancestorOwnerIds.Contains(existing.OwnerId));

                if (sameOrAncestorOwner)
                {
                    _auditLog.Add($"REFUSE_REENTRY key={canonicalEntryKey} owner={ownerId} mode={mode} existingOwner={existing.OwnerId} existingMode={existing.Mode}");
                    return new CooperatingLockGrantResult(
                        false,
                        null,
                        BrowserLockRefusal.AncestorIncompatibleLockReentry,
                        "BrowserLock.AncestorIncompatibleLockReentry",
                        $"Owner '{ownerId}' requested {mode} lock on '{canonicalEntryKey}' while ancestor/self '{existing.OwnerId}' holds incompatible {existing.Mode} lock (II-14 §9).");
                }

                blockingOther ??= existing;
            }

            if (blockingOther is not null)
            {
                _auditLog.Add($"DENY key={canonicalEntryKey} owner={ownerId} mode={mode} blockedBy={blockingOther.OwnerId}({blockingOther.Mode})");
                return new CooperatingLockGrantResult(
                    false,
                    null,
                    BrowserLockRefusal.IncompatibleLockHeldByAnotherOwner,
                    "BrowserLock.IncompatibleLockHeld",
                    $"Cannot grant {mode} lock on '{canonicalEntryKey}' to '{ownerId}': held by '{blockingOther.OwnerId}' ({blockingOther.Mode}).");
            }

            string leaseId = $"wl-{Interlocked.Increment(ref _nextLeaseId)}";
            CooperatingLockGrant grant = new(
                this,
                leaseId,
                storagePartitionId,
                canonicalEntryKey,
                ownerId,
                mode,
                operation,
                readerSource);
            holders.Add(grant);
            _auditLog.Add($"GRANT id={leaseId} key={canonicalEntryKey} owner={ownerId} mode={mode} op={operation}");
            return new CooperatingLockGrantResult(true, grant, BrowserLockRefusal.None, null, $"Granted {mode} lock '{leaseId}' on '{canonicalEntryKey}'.");
        }
    }

    public int ActiveSharedCount(string canonicalEntryKey)
    {
        lock (_gate)
        {
            if (!_heldByKey.TryGetValue(canonicalEntryKey, out List<CooperatingLockGrant>? holders))
            {
                return 0;
            }
            int count = 0;
            foreach (CooperatingLockGrant grant in holders)
            {
                if (grant.Mode == CooperatingLockMode.Shared)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public bool HasExclusiveHolder(string canonicalEntryKey)
    {
        lock (_gate)
        {
            if (!_heldByKey.TryGetValue(canonicalEntryKey, out List<CooperatingLockGrant>? holders))
            {
                return false;
            }
            foreach (CooperatingLockGrant grant in holders)
            {
                if (grant.Mode == CooperatingLockMode.Exclusive)
                {
                    return true;
                }
            }
            return false;
        }
    }

    internal void ReleaseGrant(CooperatingLockGrant grant)
    {
        lock (_gate)
        {
            if (_heldByKey.TryGetValue(grant.CanonicalEntryKey, out List<CooperatingLockGrant>? holders))
            {
                holders.Remove(grant);
                if (holders.Count == 0)
                {
                    _heldByKey.Remove(grant.CanonicalEntryKey);
                }
            }
            _auditLog.Add($"RELEASE id={grant.LeaseId} key={grant.CanonicalEntryKey} owner={grant.OwnerId} mode={grant.Mode}");
        }
    }
}

/// <summary>Outcome of acquiring bounded spill backing from <see cref="BrowserSpillBackingPool"/> (II-14 §10, T-PLAT-06).</summary>
public sealed record BrowserSpillBackingResult(
    bool Succeeded,
    IPositionedFile? BackingFile,
    bool GrewDynamicallyViaBroker,
    string? RefusalReason,
    string Detail);

/// <summary>
/// Bounded temporary spill backing pool for browser sessions (II-14 §§4, 10; T-PLAT-06, WASM-SPILL).
/// Serves prepared direct backing first and optionally grows via the storage broker up to a declared maximum;
/// never silently falls back to unbounded memory buffers or uncommitted main-database spill.
/// </summary>
public sealed class BrowserSpillBackingPool
{
    private readonly Lock _gate = new();
    private readonly Queue<IPositionedFile> _preparedBacking;
    private readonly HashSet<IPositionedFile> _checkedOut = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IPositionedFile> _preparedSet = new(ReferenceEqualityComparer.Instance);
    private readonly Func<int, IPositionedFile?>? _brokerGrowthAllocator;
    private readonly int _maxTotalBackings;
    private int _allocatedTotal;
    private int _releasedTotal;

    public BrowserSpillBackingPool(
        IEnumerable<IPositionedFile> preparedBacking,
        int maxTotalBackings,
        Func<int, IPositionedFile?>? brokerGrowthAllocator = null)
    {
        ArgumentNullException.ThrowIfNull(preparedBacking);
        _preparedBacking = new Queue<IPositionedFile>(preparedBacking);
        foreach (IPositionedFile prepared in _preparedBacking)
        {
            _preparedSet.Add(prepared);
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTotalBackings, _preparedBacking.Count);
        _maxTotalBackings = maxTotalBackings;
        _brokerGrowthAllocator = brokerGrowthAllocator;
    }

    public int MaxTotalBackings => _maxTotalBackings;

    public int PreparedAvailable
    {
        get
        {
            lock (_gate)
            {
                return _preparedBacking.Count;
            }
        }
    }

    public int AllocatedTotal
    {
        get
        {
            lock (_gate)
            {
                return _allocatedTotal;
            }
        }
    }

    public int ActiveCheckedOut
    {
        get
        {
            lock (_gate)
            {
                return _checkedOut.Count;
            }
        }
    }

    public int ReleasedTotal
    {
        get
        {
            lock (_gate)
            {
                return _releasedTotal;
            }
        }
    }

    public BrowserSpillBackingResult AcquireBacking()
    {
        int reservedSlotIndex;
        Func<int, IPositionedFile?>? growthAllocator;

        lock (_gate)
        {
            if (_preparedBacking.Count > 0)
            {
                IPositionedFile prepared = _preparedBacking.Dequeue();
                _allocatedTotal++;
                _checkedOut.Add(prepared);
                return new BrowserSpillBackingResult(
                    true,
                    prepared,
                    false,
                    null,
                    "Acquired pre-prepared direct spill backing.");
            }

            if (_allocatedTotal >= _maxTotalBackings)
            {
                return new BrowserSpillBackingResult(
                    false,
                    null,
                    false,
                    "BrowserSpill.PoolLimitExhausted",
                    $"Spill backing pool reached its bounded limit of {_maxTotalBackings}; no uncommitted main-file spill or unbounded buffer substitution permitted (T-PLAT-06).");
            }

            if (_brokerGrowthAllocator is null)
            {
                return new BrowserSpillBackingResult(
                    false,
                    null,
                    false,
                    "NotModelled.BrowserSpillGrowthWithoutBroker",
                    "Prepared spill backing exhausted and no dynamic broker growth route is available (T-PLAT-06, T-PLAT-22).");
            }

            // Reserve capacity under lock, then invoke external broker allocator outside _gate.
            _allocatedTotal++;
            reservedSlotIndex = _allocatedTotal;
            growthAllocator = _brokerGrowthAllocator;
        }

        IPositionedFile? grown;
        try
        {
            grown = growthAllocator(reservedSlotIndex);
        }
        catch
        {
            lock (_gate)
            {
                _allocatedTotal--;
            }
            throw;
        }

        if (grown is null)
        {
            lock (_gate)
            {
                _allocatedTotal--;
            }
            return new BrowserSpillBackingResult(
                false,
                null,
                false,
                "BrowserSpill.DynamicAllocationFailed",
                "Broker failed to allocate additional spill backing (quota or storage refusal).");
        }

        lock (_gate)
        {
            _checkedOut.Add(grown);
        }

        return new BrowserSpillBackingResult(
            true,
            grown,
            true,
            null,
            "Acquired dynamically grown spill backing via broker.");
    }

    /// <summary>
    /// Reclaims a previously acquired spill backing (<c>WASM-SPILL</c>, <c>T-PLAT-06/16</c>):
    /// returns reusable prepared backings (truncated to 0 bytes) to the prepared queue when requested, or disposes
    /// dynamically grown broker backings and decrements <see cref="AllocatedTotal"/> cleanly.
    /// </summary>
    public bool ReleaseBacking(IPositionedFile backing, bool returnPreparedToPool = true)
    {
        ArgumentNullException.ThrowIfNull(backing);

        bool wasPrepared;
        lock (_gate)
        {
            if (!_checkedOut.Remove(backing))
            {
                return false;
            }
            wasPrepared = _preparedSet.Contains(backing);
        }

        bool recycled = false;
        if (wasPrepared && returnPreparedToPool)
        {
            try
            {
                FileOperationResult trunc = backing.SetExtent(0);
                recycled = trunc.Succeeded;
            }
            catch
            {
                recycled = false;
            }
        }

        if (!recycled)
        {
            try
            {
                backing.Dispose();
            }
            catch
            {
                // Best-effort disposal during spill settlement; slot capacity still reclaims.
            }
        }

        lock (_gate)
        {
            if (recycled)
            {
                _preparedBacking.Enqueue(backing);
            }
            if (_allocatedTotal > 0)
            {
                _allocatedTotal--;
            }
            _releasedTotal++;
        }

        return true;
    }

    /// <summary>Reclaims all currently checked-out spill backings (used on cancellation, close, or broker-loss cleanup).</summary>
    public int ReclaimAll(bool returnPreparedToPool = false)
    {
        IPositionedFile[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _checkedOut];
        }

        int reclaimed = 0;
        foreach (IPositionedFile backing in snapshot)
        {
            if (ReleaseBacking(backing, returnPreparedToPool))
            {
                reclaimed++;
            }
        }
        return reclaimed;
    }
}
