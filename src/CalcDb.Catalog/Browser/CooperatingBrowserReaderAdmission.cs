using System.Runtime.CompilerServices;
using CalcDb.Foundation;
using CalcDb.Isam.Portable;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values.Portable;

namespace CalcDb.Catalog.Browser;

/// <summary>
/// Policy governing how <see cref="CooperatingBrowserReaderAdmissionPolicy"/> handles an incoming reader whose
/// file incarnation or snapshot generation tag differs from an already-active cooperating reader cohort on the same
/// canonical entry key (<c>W-10/browser-readers-only</c>, <c>mdjx</c>, <c>II-14 §9</c>, <c>WASM-IDENTITY</c>, <c>T-PLAT-19</c>).
/// Neither mode ever permits mixing pages from two incarnations or snapshots in one shared <see cref="PageCache"/>.
/// </summary>
public enum BrowserReaderIdentityMismatchPolicy
{
    /// <summary>
    /// Refuse the incoming reader by name (<c>BrowserIdentity.CompetingIncarnationMismatch</c> or
    /// <c>BrowserIdentity.SnapshotGenerationMismatch</c>) while an earlier incarnation/generation cohort remains active.
    /// </summary>
    RefuseOnMismatch,

    /// <summary>
    /// Admit the incoming reader as a separate isolated view ONLY when it supplies a distinct
    /// <see cref="BrowserReadCacheSession"/> (never reusing an active cohort's <see cref="PageCache"/>).
    /// </summary>
    SeparateIsolatedView,
}

/// <summary>
/// Configuration for <see cref="CooperatingBrowserReaderAdmissionPolicy"/> (<c>W-10/browser-readers-only</c>,
/// <c>mdjx</c>, <c>II-14 §§8–9</c>, <c>F-164</c>, <c>T-PLAT-18/19</c>).
/// </summary>
public sealed record CooperatingBrowserReaderPolicyOptions
{
    /// <summary>Whether the host requested browser-native <c>read-only</c> access handles (II-14 §9).</summary>
    public bool NativeReadOnlyRequested { get; init; }

    /// <summary>Whether browser-native <c>read-only</c> was actually verified effective (an ignored option does not qualify; II-14 §9).</summary>
    public bool NativeReadOnlyEffectiveVerified { get; init; }

    /// <summary>Whether continuous writer denial was verified alongside native <c>read-only</c> handles (T-PLAT-18).</summary>
    public bool WriterDenialVerified { get; init; }

    /// <summary>Optional bounded concurrency ceiling for cooperating readers per canonical file; null allows unbounded cooperating readers.</summary>
    public int? MaxConcurrentReaders { get; init; }

    /// <summary>Storage partition ID passed to <see cref="CooperatingWebLockCoordinator"/>; defaults to the coordinator's partition.</summary>
    public string? StoragePartitionId { get; init; }

    /// <summary>How competing incarnations or snapshot generation tags on the same canonical key are handled (<c>WASM-IDENTITY</c>).</summary>
    public BrowserReaderIdentityMismatchPolicy IdentityMismatchPolicy { get; init; } = BrowserReaderIdentityMismatchPolicy.RefuseOnMismatch;

    /// <summary>Optional live-incarnation oracle verifying that a backing file entry has not been removed/recreated (<c>T-PLAT-19</c>).</summary>
    public Func<string, ulong>? LiveIncarnationProvider { get; init; }

    /// <summary>Optional snapshot generation/version tag provider for <c>WASM-IDENTITY</c> cohort consistency checks.</summary>
    public Func<string, BrowserReadCacheSession, ulong?>? SnapshotGenerationTagProvider { get; init; }

    /// <summary>Optional ancestor owner IDs for incompatible-lock reentry detection before deadlock (<c>II-14 §9</c>).</summary>
    public Func<string, BrowserOpenRouteRequest, IReadOnlySet<string>?>? AncestorOwnerIdsProvider { get; init; }

    /// <summary>Optional <see cref="BrowserLifecycleSupervisor"/> resolver for broker-backed cooperating sessions (<c>WASM-BROKER-LOSS</c>).</summary>
    public Func<string, BrowserLifecycleSupervisor?>? SupervisorProvider { get; init; }
}

/// <summary>
/// Concrete cooperating reader or exclusive admission lease issued by <see cref="CooperatingBrowserReaderAdmissionPolicy"/>
/// (<c>W-10/browser-readers-only</c>, <c>mdjx</c>, <c>II-14 §§8–9</c>, <c>F-164</c>, <c>WASM-READERS</c>,
/// <c>WASM-IDENTITY</c>, <c>WASM-BROKER-LOSS</c>, <c>VIEW-ADMIT</c>).
/// </summary>
public sealed class CooperatingBrowserReaderLease : IBrowserCooperatingReaderLease
{
    private readonly Lock _gate = new();
    private readonly CooperatingBrowserReaderAdmissionPolicy _policy;
    private readonly List<BrokerLossCallbackSubscription> _brokerLossCallbacks = [];
    private readonly List<ReadView> _trackedViews = [];
    private SupervisorFailureRecord? _brokerLossFailure;
    private int _released;

    private sealed class BrokerLossCallbackSubscription(
        CooperatingBrowserReaderLease lease,
        Action<SupervisorFailureRecord> callback) : IDisposable
    {
        private int _disposed;
        public Action<SupervisorFailureRecord> Callback { get; } = callback;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lease.UnsubscribeBrokerLossCallback(this);
            }
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static NoOpDisposable Instance { get; } = new();
        public void Dispose()
        {
        }
    }

    internal CooperatingBrowserReaderLease(
        CooperatingBrowserReaderAdmissionPolicy policy,
        string canonicalFileKey,
        ulong fileIncarnation,
        ulong? snapshotGenerationTag,
        BrowserRouteKind storageRoute,
        BrowserAdmissionProfile effectiveAdmissionProfile,
        CooperatingLockGrant lockGrant,
        BrowserReadCacheSession cacheSession,
        BrowserLifecycleSupervisor? supervisor,
        bool isExclusive)
    {
        _policy = policy;
        CanonicalFileKey = canonicalFileKey;
        FileIncarnation = fileIncarnation;
        SnapshotGenerationTag = snapshotGenerationTag;
        StorageRoute = storageRoute;
        EffectiveAdmissionProfile = effectiveAdmissionProfile;
        LockGrant = lockGrant;
        CacheSession = cacheSession;
        Supervisor = supervisor;
        IsExclusive = isExclusive;
    }

    public string CanonicalFileKey { get; }

    public ulong FileIncarnation { get; }

    public ulong? SnapshotGenerationTag { get; }

    public BrowserRouteKind StorageRoute { get; }

    public BrowserAdmissionProfile EffectiveAdmissionProfile { get; }

    public CooperatingLockGrant LockGrant { get; }

    public BrowserReadCacheSession CacheSession { get; }

    public BrowserLifecycleSupervisor? Supervisor { get; }

    public bool IsExclusive { get; }

    public bool IsHeld => Volatile.Read(ref _released) == 0 && LockGrant.IsHeld;

    public bool IsFaulted => Volatile.Read(ref _brokerLossFailure) is not null;

    public SupervisorFailureRecord? BrokerLossFailure => Volatile.Read(ref _brokerLossFailure);

    public string OwnerId => LockGrant.OwnerId;

    /// <summary>
    /// Register a callback invoked deterministically if the backing storage broker/cohort fails (<c>WASM-BROKER-LOSS</c>).
    /// If failure has already occurred, invokes <paramref name="onBrokerLoss"/> immediately outside the lease lock.
    /// </summary>
    public IDisposable RegisterBrokerLossCallback(Action<SupervisorFailureRecord> onBrokerLoss)
    {
        ArgumentNullException.ThrowIfNull(onBrokerLoss);

        SupervisorFailureRecord? existing;
        BrokerLossCallbackSubscription? subscription = null;
        lock (_gate)
        {
            existing = _brokerLossFailure;
            if (existing is null && Volatile.Read(ref _released) == 0)
            {
                subscription = new BrokerLossCallbackSubscription(this, onBrokerLoss);
                _brokerLossCallbacks.Add(subscription);
            }
        }

        if (existing is not null)
        {
            onBrokerLoss(existing);
            return NoOpDisposable.Instance;
        }

        return (IDisposable?)subscription ?? NoOpDisposable.Instance;
    }

    /// <summary>
    /// Register a <see cref="ReadView"/> (<c>R-CURSOR-1: VIEW-ADMIT</c>, <c>T-LOCK-19..24/66</c>) on the shared
    /// <see cref="BrowserReadCacheSession"/> guarded by this lease's liveness and broker-loss state.
    /// Refuses registration after lease release or broker loss so no reader remains reloadable after its grant ends (<c>II-14 §9</c>).
    /// </summary>
    public ViewResult TryRegisterView(PublicationAttempt? within = null, CancellationToken cancellation = default)
    {
        if (BrokerLossFailure is { } loss)
        {
            string code = loss.SelectedExit == BrowserFailureExitKind.ReturnError
                ? "BrowserRead.BrokerLossReturnError"
                : "BrowserRead.BrokerCohortAbandoned";
            return new ViewResult(null, ViewFailureKind.SessionClosed, $"{code}: {loss.Detail}");
        }

        if (!IsHeld)
        {
            return new ViewResult(
                null,
                ViewFailureKind.SessionClosed,
                "BrowserReader.LeaseExpiredOrReleased: Cannot register ReadView after cooperating reader admission lease was released (II-14 §9).");
        }

        ViewResult result = CacheSession.RegisterView(within, cancellation);
        if (result.Succeeded && result.View is not null)
        {
            bool mustDisposeImmediately = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _released) != 0 || _brokerLossFailure is not null)
                {
                    mustDisposeImmediately = true;
                }
                else
                {
                    _trackedViews.Add(result.View);
                }
            }

            if (mustDisposeImmediately)
            {
                result.View.Dispose();
                return new ViewResult(
                    null,
                    ViewFailureKind.SessionClosed,
                    "Cooperating reader admission lease was released or faulted concurrently with ReadView registration.");
            }
        }

        return result;
    }

    /// <summary>Release a <see cref="ReadView"/> previously registered via <see cref="TryRegisterView"/>.</summary>
    public void ReleaseTrackedView(ReadView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        lock (_gate)
        {
            _trackedViews.Remove(view);
        }
        view.Dispose();
    }

    /// <summary>
    /// Deterministically fault this lease on broker/cohort loss (<c>WASM-BROKER-LOSS</c>, <c>II-14 §8</c>):
    /// marks the lease faulted, disposes any tracked <see cref="ReadView"/>s, releases its Web Lock grant so surviving
    /// sessions are never wedged, and invokes all registered reader/cursor fault callbacks.
    /// </summary>
    internal void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        ArgumentNullException.ThrowIfNull(failureRecord);

        Action<SupervisorFailureRecord>[] callbacks;
        ReadView[] views;
        bool firstRelease;
        lock (_gate)
        {
            _brokerLossFailure ??= failureRecord;
            firstRelease = Interlocked.Exchange(ref _released, 1) == 0;
            callbacks = _brokerLossCallbacks.Count == 0
                ? []
                : _brokerLossCallbacks.Select(static c => c.Callback).ToArray();
            _brokerLossCallbacks.Clear();
            views = _trackedViews.Count == 0 ? [] : [.. _trackedViews];
            _trackedViews.Clear();
        }

        foreach (ReadView view in views)
        {
            view.Dispose();
        }

        if (firstRelease)
        {
            LockGrant.Release();
            _policy.UntrackLease(this);
        }

        List<Exception>? callbackExceptions = null;
        foreach (Action<SupervisorFailureRecord> callback in callbacks)
        {
            try
            {
                callback(failureRecord);
            }
            catch (Exception ex)
            {
                callbackExceptions ??= [];
                callbackExceptions.Add(ex);
            }
        }

        if (callbackExceptions is { Count: > 0 })
        {
            throw new AggregateException("One or more broker-loss reader callbacks threw.", callbackExceptions);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        ReadView[] views;
        lock (_gate)
        {
            _brokerLossCallbacks.Clear();
            views = _trackedViews.Count == 0 ? [] : [.. _trackedViews];
            _trackedViews.Clear();
        }

        foreach (ReadView view in views)
        {
            view.Dispose();
        }

        LockGrant.Release();
        _policy.UntrackLease(this);
    }

    private void UnsubscribeBrokerLossCallback(BrokerLossCallbackSubscription subscription)
    {
        lock (_gate)
        {
            _brokerLossCallbacks.Remove(subscription);
        }
    }
}

/// <summary>
/// Concrete cooperating multi-reader admission policy for <c>W-10/browser-readers-only</c> (<c>mdjx</c>,
/// <c>II-16 §24</c>, <c>II-14 §§8–9</c>, <c>F-164</c>, <c>T-PLAT-18/19</c>, <c>T-LOCK-19..24/66</c>):
/// backs <see cref="IBrowserReaderAdmissionPolicy"/> and <see cref="IBrowserExclusiveAdmissionPolicy"/> with
/// <see cref="CooperatingWebLockCoordinator"/>, <see cref="BrowserAdmissionPolicy"/> (<c>F-164</c>), canonical
/// <c>WASM-IDENTITY</c> incarnation/generation verification, and deterministic <see cref="BrowserLifecycleSupervisor"/>
/// <c>WASM-BROKER-LOSS</c> fault propagation across all active cooperating readers without wedging surviving sessions.
/// </summary>
public sealed class CooperatingBrowserReaderAdmissionPolicy : IBrowserExclusiveAdmissionPolicy, IDisposable
{
    private const string WorkspaceErrorSource = "DAO.Workspace";

    private static long s_nextOwnerSeq;
    private readonly Lock _gate = new();
    private readonly string _storagePartitionId;
    private readonly CooperatingBrowserReaderPolicyOptions _options;
    private readonly Dictionary<string, List<CooperatingBrowserReaderLease>> _activeByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BrowserLifecycleSupervisor> _attachedSupervisors = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Key, BrowserLifecycleSupervisor Supervisor), IDisposable> _supervisorSubscriptions = [];
    private int _disposed;

    public CooperatingBrowserReaderAdmissionPolicy(
        CooperatingWebLockCoordinator lockCoordinator,
        BrowserFaultProfile faultProfile,
        CooperatingBrowserReaderPolicyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(lockCoordinator);
        ArgumentNullException.ThrowIfNull(faultProfile);

        LockCoordinator = lockCoordinator;
        FaultProfile = faultProfile;
        _options = options ?? new CooperatingBrowserReaderPolicyOptions();
        if (_options.MaxConcurrentReaders is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentReaders must be positive when specified.");
        }

        _storagePartitionId = string.IsNullOrWhiteSpace(_options.StoragePartitionId)
            ? lockCoordinator.StoragePartitionId
            : _options.StoragePartitionId;

        ProfileDecision = BrowserAdmissionPolicy.SelectReaderProfile(
            faultProfile,
            _options.NativeReadOnlyRequested,
            _options.NativeReadOnlyEffectiveVerified,
            _options.WriterDenialVerified);
    }

    public CooperatingWebLockCoordinator LockCoordinator { get; }

    public BrowserFaultProfile FaultProfile { get; }

    public CooperatingBrowserReaderPolicyOptions Options => _options;

    /// <summary>Evaluated Figure F-164 reader admission profile decision from the bound <see cref="BrowserFaultProfile"/>.</summary>
    public BrowserAdmissionDecision ProfileDecision { get; }

    /// <summary>Honest constructed-model provenance: always <c>false</c> unless backed by observed live browser execution (<c>R-WASM-1</c>).</summary>
    public bool IsObservedBrowserRuntime => FaultProfile.IsObservedBrowserRuntime;

    /// <summary>Honest limit: browser cooperating reader admission never claims Windows ACE <c>.laccdb</c>/<c>.ldb</c> lock-file interop (<c>II-14 §9</c>).</summary>
    public bool ClaimsNativeAceLockInterop => false;

    /// <summary>Honest limit: Web Locks coordinates cooperating host code only, not non-participating bypass writers (<c>II-14 §9</c>, <c>T-PLAT-19</c>).</summary>
    public bool ExcludesNonParticipatingCode => LockCoordinator.ExcludesNonParticipatingCode;

    public int TotalActiveReaderCount
    {
        get
        {
            lock (_gate)
            {
                int total = 0;
                foreach (List<CooperatingBrowserReaderLease> list in _activeByKey.Values)
                {
                    foreach (CooperatingBrowserReaderLease lease in list)
                    {
                        if (!lease.IsExclusive && lease.IsHeld)
                        {
                            total++;
                        }
                    }
                }
                return total;
            }
        }
    }

    public int ActiveReaderCount(string canonicalFileKey)
    {
        lock (_gate)
        {
            if (!_activeByKey.TryGetValue(canonicalFileKey, out List<CooperatingBrowserReaderLease>? list))
            {
                return 0;
            }
            int count = 0;
            foreach (CooperatingBrowserReaderLease lease in list)
            {
                if (!lease.IsExclusive && lease.IsHeld)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public bool HasExclusiveHolder(string canonicalFileKey) => LockCoordinator.HasExclusiveHolder(canonicalFileKey);

    public ulong? ActiveIncarnation(string canonicalFileKey)
    {
        lock (_gate)
        {
            if (_activeByKey.TryGetValue(canonicalFileKey, out List<CooperatingBrowserReaderLease>? list) && list.Count > 0)
            {
                return list[0].FileIncarnation;
            }
            return null;
        }
    }

    public ulong? ActiveSnapshotGenerationTag(string canonicalFileKey)
    {
        lock (_gate)
        {
            if (_activeByKey.TryGetValue(canonicalFileKey, out List<CooperatingBrowserReaderLease>? list) && list.Count > 0)
            {
                return list[0].SnapshotGenerationTag;
            }
            return null;
        }
    }

    /// <summary>
    /// Explicitly associate a <see cref="BrowserLifecycleSupervisor"/> with <paramref name="canonicalFileKey"/> so
    /// broker/worker loss deterministically faults every active cooperating reader in that cohort (<c>WASM-BROKER-LOSS</c>).
    /// Replacing an already-failed supervisor with a fresh healthy supervisor models clean recovery after broker loss (<c>II-14 §8</c>).
    /// </summary>
    public void AttachSupervisor(string canonicalFileKey, BrowserLifecycleSupervisor supervisor)
    {
        if (string.IsNullOrWhiteSpace(canonicalFileKey))
        {
            throw new ArgumentException("CanonicalFileKey is required.", nameof(canonicalFileKey));
        }
        ArgumentNullException.ThrowIfNull(supervisor);

        lock (_gate)
        {
            _attachedSupervisors[canonicalFileKey] = supervisor;
        }

        EnsureSupervisorSubscription(canonicalFileKey, supervisor);
    }

    /// <summary>
    /// Acquire a cooperating host mutator lock (<c>WriterSession</c>, <c>Replacement</c>, <c>ImportPublication</c>,
    /// <c>Removal</c>, <c>RebuildPublication</c>) through the same <see cref="CooperatingWebLockCoordinator"/>
    /// (<c>II-14 §9</c>, <c>T-PLAT-18</c>). Always rejects <paramref name="steal"/> and non-exclusive mutator requests.
    /// </summary>
    public CooperatingLockGrantResult TryAcquireHostMutator(
        string canonicalFileKey,
        string ownerId,
        CooperatingHostOperation operation = CooperatingHostOperation.WriterSession,
        CooperatingLockMode mode = CooperatingLockMode.Exclusive,
        bool steal = false,
        IReadOnlySet<string>? ancestorOwnerIds = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new CooperatingLockGrantResult(
                false,
                null,
                BrowserLockRefusal.IncompatibleLockHeldByAnotherOwner,
                "BrowserReaderAdmission.PolicyDisposed",
                "Cannot acquire host mutator lock on a disposed CooperatingBrowserReaderAdmissionPolicy.");
        }

        return LockCoordinator.TryAcquire(
            _storagePartitionId,
            canonicalFileKey,
            ownerId,
            mode,
            operation,
            steal: steal,
            ancestorOwnerIds: ancestorOwnerIds);
    }

    /// <summary>
    /// Acquire a shared cooperating reader admission lease for <paramref name="canonicalFileKey"/>
    /// (<c>WASM-READERS</c>, <c>WASM-IDENTITY</c>, <c>WASM-BROKER-LOSS</c>, <c>F-164</c>, <c>T-PLAT-18/19</c>).
    /// </summary>
    public BrowserReaderAdmissionResult TryAcquireReader(
        string canonicalFileKey,
        BrowserOpenRouteRequest request,
        BrowserReadCacheSession cacheSession) =>
        TryAcquireReader(canonicalFileKey, request, cacheSession, snapshotGenerationTag: null);

    /// <summary>
    /// Acquire a shared cooperating reader admission lease for <paramref name="canonicalFileKey"/> carrying an optional
    /// route-supplied <paramref name="snapshotGenerationTag"/> (<c>WASM-READERS</c>, <c>WASM-IDENTITY</c>,
    /// <c>WASM-BROKER-LOSS</c>, <c>F-164</c>, <c>T-PLAT-18/19</c>).
    /// </summary>
    public BrowserReaderAdmissionResult TryAcquireReader(
        string canonicalFileKey,
        BrowserOpenRouteRequest request,
        BrowserReadCacheSession cacheSession,
        ulong? snapshotGenerationTag)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(cacheSession);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return Refuse("BrowserReaderAdmission.PolicyDisposed", "CooperatingBrowserReaderAdmissionPolicy has been disposed.");
        }

        if (!request.ReadOnly)
        {
            return Refuse(
                "NotImplemented.BrowserWritableOpen",
                "Cooperating reader admission admits ReadOnly=true opens only; host mutators must take Exclusive locks (II-14 §9).");
        }

        if (request.Exclusive)
        {
            return TryAcquireExclusive(canonicalFileKey, request, cacheSession, snapshotGenerationTag);
        }

        if (!ProfileDecision.IsAdmitted || ProfileDecision.SelectedProfile is not { } selectedProfile)
        {
            return Refuse(
                ProfileDecision.RefusalReason ?? "NotModelled.BrowserSharedReadersUnqualified",
                ProfileDecision.Detail);
        }

        BrowserRouteKind storageRoute = cacheSession.File.Session.Route;

        // F-164 / II-14 §§4, 9: PrestagedFallbackNoSab (no SAB, no cooperating Web Locks) admits ONLY PrestagedDirectOnly
        // routes — never SAB-requiring BrokerOwnedHandle or non-prestaged dynamic routes.
        if (selectedProfile == BrowserAdmissionProfile.PrestagedFallbackNoSab &&
            storageRoute != BrowserRouteKind.PrestagedDirectOnly)
        {
            return Refuse(
                "NotModelled.BrowserDynamicOpenWithoutSharedMemory",
                $"PrestagedFallbackNoSab profile requires BrowserRouteKind.PrestagedDirectOnly, not {storageRoute} (II-14 §§4, 9, F-164, T-PLAT-22).");
        }

        if (ValidateIdentityAndSession(
            canonicalFileKey,
            cacheSession,
            snapshotGenerationTag,
            out ulong incarnation,
            out ulong? resolvedSnapshotTag,
            out BrowserLifecycleSupervisor? supervisor) is { } identityFailure)
        {
            return identityFailure;
        }

        string ownerId = $"coop-reader:{request.CallDomain.Value}:{Interlocked.Increment(ref s_nextOwnerSeq)}";
        IReadOnlySet<string>? ancestorOwners = _options.AncestorOwnerIdsProvider?.Invoke(canonicalFileKey, request);

        // Under PrestagedFallbackNoSab (SupportsCooperatingWebLocks == false), enforce single-reader exclusivity
        // even across multiple policy instances sharing LockCoordinator.
        CooperatingLockMode lockMode = selectedProfile == BrowserAdmissionProfile.PrestagedFallbackNoSab
            ? CooperatingLockMode.Exclusive
            : CooperatingLockMode.Shared;

        // Pre-validate cohort invariants under _gate before acquiring the Web Lock, then commit atomically.
        CooperatingLockGrant? acquiredGrant = null;
        CooperatingBrowserReaderLease? lease = null;

        lock (_gate)
        {
            if (ValidateActiveCohortLocked(
                canonicalFileKey,
                incarnation,
                resolvedSnapshotTag,
                storageRoute,
                selectedProfile,
                cacheSession,
                isExclusive: false) is { } cohortFailure)
            {
                return cohortFailure;
            }

            CooperatingLockGrantResult lockRes = LockCoordinator.TryAcquire(
                _storagePartitionId,
                canonicalFileKey,
                ownerId,
                lockMode,
                CooperatingHostOperation.ReaderSession,
                steal: false,
                ancestorOwnerIds: ancestorOwners,
                readerSource: null);

            if (!lockRes.Granted || lockRes.Grant is null)
            {
                if (selectedProfile == BrowserAdmissionProfile.PrestagedFallbackNoSab &&
                    lockRes.Refusal == BrowserLockRefusal.IncompatibleLockHeldByAnotherOwner)
                {
                    return Refuse(
                        "NotModelled.BrowserSharedReadersUnqualified",
                        $"PrestagedFallbackNoSab profile does not qualify concurrent multi-reader sharing on '{canonicalFileKey}' (II-14 §9, F-164, T-PLAT-22).");
                }
                return RefuseFromLock(lockRes);
            }

            acquiredGrant = lockRes.Grant;
            lease = new CooperatingBrowserReaderLease(
                this,
                canonicalFileKey,
                incarnation,
                resolvedSnapshotTag,
                storageRoute,
                selectedProfile,
                acquiredGrant,
                cacheSession,
                supervisor,
                isExclusive: false);

            if (!_activeByKey.TryGetValue(canonicalFileKey, out List<CooperatingBrowserReaderLease>? list))
            {
                list = [];
                _activeByKey[canonicalFileKey] = list;
            }
            list.Add(lease);
        }

        if (supervisor is not null)
        {
            EnsureSupervisorSubscription(canonicalFileKey, supervisor);

            // Guard against broker loss racing right between ValidateIdentityAndSession and subscription.
            if (supervisor.IsSessionFailed && supervisor.FailureRecord is { } racedFailure)
            {
                PropagateBrokerLoss(canonicalFileKey, supervisor, racedFailure);
                return Refuse(
                    "BrowserBrokerLoss.CohortFailed",
                    $"Storage broker cohort failed concurrently with cooperating reader admission: {racedFailure.Detail}",
                    isNotModelled: false);
            }
        }

        return new BrowserReaderAdmissionResult(true, lease, null);
    }

    /// <summary>
    /// Acquire an exclusive cooperating admission lease on <see cref="CooperatingWebLockCoordinator"/> for
    /// <c>OpenDatabase(..., exclusive: true)</c> so exclusive opens and cooperating readers/writers mutually exclude
    /// each other across contexts (<c>II-14 §9</c>, <c>T-PLAT-18</c>).
    /// </summary>
    public BrowserReaderAdmissionResult TryAcquireExclusive(
        string canonicalFileKey,
        BrowserOpenRouteRequest request,
        BrowserReadCacheSession cacheSession,
        ulong? snapshotGenerationTag = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(cacheSession);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return Refuse("BrowserReaderAdmission.PolicyDisposed", "CooperatingBrowserReaderAdmissionPolicy has been disposed.");
        }

        if (ValidateIdentityAndSession(
            canonicalFileKey,
            cacheSession,
            snapshotGenerationTag,
            out ulong incarnation,
            out ulong? resolvedSnapshotTag,
            out BrowserLifecycleSupervisor? supervisor) is { } identityFailure)
        {
            return identityFailure;
        }

        BrowserRouteKind storageRoute = cacheSession.File.Session.Route;
        BrowserAdmissionProfile effectiveProfile = storageRoute == BrowserRouteKind.BrokerOwnedHandle
            ? BrowserAdmissionProfile.ExclusiveBroker
            : BrowserAdmissionProfile.ExclusiveDirect;

        string ownerId = $"coop-exclusive:{request.CallDomain.Value}:{Interlocked.Increment(ref s_nextOwnerSeq)}";
        IReadOnlySet<string>? ancestorOwners = _options.AncestorOwnerIdsProvider?.Invoke(canonicalFileKey, request);

        CooperatingBrowserReaderLease? lease;
        lock (_gate)
        {
            CooperatingLockGrantResult lockRes = LockCoordinator.TryAcquire(
                _storagePartitionId,
                canonicalFileKey,
                ownerId,
                CooperatingLockMode.Exclusive,
                CooperatingHostOperation.ReaderSession,
                steal: false,
                ancestorOwnerIds: ancestorOwners,
                readerSource: null);

            if (!lockRes.Granted || lockRes.Grant is null)
            {
                return RefuseFromLock(lockRes);
            }

            lease = new CooperatingBrowserReaderLease(
                this,
                canonicalFileKey,
                incarnation,
                resolvedSnapshotTag,
                storageRoute,
                effectiveProfile,
                lockRes.Grant,
                cacheSession,
                supervisor,
                isExclusive: true);

            if (!_activeByKey.TryGetValue(canonicalFileKey, out List<CooperatingBrowserReaderLease>? list))
            {
                list = [];
                _activeByKey[canonicalFileKey] = list;
            }
            list.Add(lease);
        }

        if (supervisor is not null)
        {
            EnsureSupervisorSubscription(canonicalFileKey, supervisor);
            if (supervisor.IsSessionFailed && supervisor.FailureRecord is { } racedFailure)
            {
                PropagateBrokerLoss(canonicalFileKey, supervisor, racedFailure);
                return Refuse(
                    "BrowserBrokerLoss.CohortFailed",
                    $"Storage broker cohort failed concurrently with exclusive admission: {racedFailure.Detail}",
                    isNotModelled: false);
            }
        }

        return new BrowserReaderAdmissionResult(true, lease, null);
    }

    /// <summary>
    /// Deterministically propagate broker/worker loss across every active cooperating reader in the cohort bound to
    /// <paramref name="canonicalFileKey"/> (and matching <paramref name="supervisor"/> when non-null):
    /// releases all held Web Lock grants, closes affected <see cref="BrowserReadCacheSession"/> admission so no
    /// partial/corrupt frame can publish, and faults every active reader/cursor without wedging surviving sessions
    /// (<c>W-10/browser-readers-only</c>, <c>WASM-BROKER-LOSS</c>, <c>II-14 §8</c>, <c>T-PLAT-13</c>).
    /// </summary>
    public int PropagateBrokerLoss(
        string canonicalFileKey,
        BrowserLifecycleSupervisor? supervisor,
        SupervisorFailureRecord failureRecord)
    {
        ArgumentNullException.ThrowIfNull(failureRecord);

        List<CooperatingBrowserReaderLease> toFault = [];
        HashSet<BrowserReadCacheSession> cachesToClose = new(ReferenceEqualityComparer.Instance);
        IDisposable? removedSubscription = null;

        lock (_gate)
        {
            if (_activeByKey.TryGetValue(canonicalFileKey, out List<CooperatingBrowserReaderLease>? list))
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    CooperatingBrowserReaderLease candidate = list[i];
                    if (supervisor is null || ReferenceEquals(candidate.Supervisor, supervisor))
                    {
                        toFault.Add(candidate);
                        cachesToClose.Add(candidate.CacheSession);
                        list.RemoveAt(i);
                    }
                }

                if (list.Count == 0)
                {
                    _activeByKey.Remove(canonicalFileKey);
                }
            }

            if (supervisor is not null)
            {
                _supervisorSubscriptions.Remove((canonicalFileKey, supervisor), out removedSubscription);
            }
        }

        // Dispose supervisor subscription OUTSIDE _gate (II-09 §29 single-latch discipline).
        removedSubscription?.Dispose();

        // 1. Close shared cache admission FIRST so no in-flight load can publish partial/corrupt frames (T-PAGER-09/15).
        foreach (BrowserReadCacheSession cache in cachesToClose)
        {
            cache.Close();
        }

        // 2. Fault every active reader lease (releases Web Locks immediately and terminates all open databases/cursors).
        // Isolate per-lease callback exceptions so one throwing listener never leaves sibling Web Locks wedged.
        List<Exception>? faultExceptions = null;
        foreach (CooperatingBrowserReaderLease lease in toFault)
        {
            try
            {
                lease.FaultFromBrokerLoss(failureRecord);
            }
            catch (Exception ex)
            {
                faultExceptions ??= [];
                faultExceptions.Add(ex);
            }
        }

        if (faultExceptions is { Count: > 0 })
        {
            throw new AggregateException("One or more cooperating reader leases threw while propagating broker loss.", faultExceptions);
        }

        return toFault.Count;
    }

    internal void UntrackLease(CooperatingBrowserReaderLease lease)
    {
        lock (_gate)
        {
            if (_activeByKey.TryGetValue(lease.CanonicalFileKey, out List<CooperatingBrowserReaderLease>? list))
            {
                list.Remove(lease);
                if (list.Count == 0)
                {
                    _activeByKey.Remove(lease.CanonicalFileKey);
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IDisposable[] subs;
        CooperatingBrowserReaderLease[] leases;
        lock (_gate)
        {
            subs = [.. _supervisorSubscriptions.Values];
            _supervisorSubscriptions.Clear();
            _attachedSupervisors.Clear();

            List<CooperatingBrowserReaderLease> all = [];
            foreach (List<CooperatingBrowserReaderLease> list in _activeByKey.Values)
            {
                all.AddRange(list);
            }
            _activeByKey.Clear();
            leases = [.. all];
        }

        foreach (IDisposable sub in subs)
        {
            sub.Dispose();
        }

        foreach (CooperatingBrowserReaderLease lease in leases)
        {
            lease.Dispose();
        }
    }

    private BrowserReaderAdmissionResult? ValidateIdentityAndSession(
        string canonicalFileKey,
        BrowserReadCacheSession cacheSession,
        ulong? explicitSnapshotGenerationTag,
        out ulong incarnation,
        out ulong? snapshotTag,
        out BrowserLifecycleSupervisor? supervisor)
    {
        incarnation = 0;
        snapshotTag = null;
        supervisor = null;

        EntryBinding binding = cacheSession.File.Session.Binding;
        BrowserAdmissionDecision modeCheck = BrowserAdmissionPolicy.ValidateRequestedHandleMode(
            binding.HandleModeRequested,
            binding.HandleModeEffective);
        if (!modeCheck.IsAdmitted)
        {
            return Refuse(
                modeCheck.RefusalReason ?? "NotModelled.ReadWriteUnsafeSelection",
                modeCheck.Detail);
        }

        if (!string.Equals(binding.CanonicalEntryKey, canonicalFileKey, StringComparison.Ordinal))
        {
            return Refuse(
                "BrowserIdentity.CanonicalKeyMismatch",
                $"Requested canonical file key '{canonicalFileKey}' does not match session EntryBinding canonical key '{binding.CanonicalEntryKey}' (WASM-IDENTITY, T-PLAT-19).",
                isNotModelled: false);
        }

        // II-14 §9 / T-PLAT-19: locator equality (isSameEntry) is NEVER promoted to persistent incarnation proof.
        if (binding.IsSameEntryLocatorOnly)
        {
            return Refuse(
                "BrowserIdentity.LocatorOnlyInsufficient",
                $"Entry '{canonicalFileKey}' carries locator-only isSameEntry evidence without persistent incarnation proof; shared reader admission refused (II-14 §9, T-PLAT-19).",
                isNotModelled: false);
        }

        if (cacheSession.File.Incarnation != binding.EntryIncarnation)
        {
            return Refuse(
                "BrowserIdentity.IncarnationMismatch",
                $"File incarnation ({cacheSession.File.Incarnation}) disagrees with EntryBinding incarnation ({binding.EntryIncarnation}) for '{canonicalFileKey}' (WASM-IDENTITY).",
                isNotModelled: false);
        }

        if (_options.LiveIncarnationProvider is { } liveProvider)
        {
            ulong liveIncarnation = liveProvider(canonicalFileKey);
            if (liveIncarnation != binding.EntryIncarnation)
            {
                return Refuse(
                    "BrowserIdentity.StaleIncarnation",
                    $"Backing entry '{canonicalFileKey}' incarnation advanced ({binding.EntryIncarnation} -> {liveIncarnation}); stale snapshot cannot be admitted (II-14 §9, T-PLAT-19).",
                    isNotModelled: false);
            }
        }

        // Check broker-cohort failure BEFORE cacheSession.IsClosed so dead-cohort reopens reliably surface
        // BrowserBrokerLoss.CohortFailed rather than generic BrowserReader.SessionClosed (II-14 §8).
        supervisor = ResolveSupervisor(canonicalFileKey);
        if (supervisor is { IsSessionFailed: true })
        {
            return Refuse(
                "BrowserBrokerLoss.CohortFailed",
                $"Storage broker cohort for '{canonicalFileKey}' already failed ({supervisor.FailureRecord?.ObservationKind}); open on a fresh broker cohort after reacquiring exclusion (II-14 §8).",
                isNotModelled: false);
        }

        if (cacheSession.IsClosed || cacheSession.File.Session.IsClosed || cacheSession.File.Session.IsClosing)
        {
            return Refuse(
                "BrowserReader.SessionClosed",
                $"Cannot admit cooperating reader on closed or closing BrowserReadCacheSession for '{canonicalFileKey}'.",
                isNotModelled: false);
        }

        if (cacheSession.File.Session.IsRevoked)
        {
            return Refuse(
                "BrowserReader.SessionRevoked",
                $"Cannot admit cooperating reader on revoked session for '{canonicalFileKey}' ({cacheSession.File.Session.RevocationReason ?? "SessionRevoked"}).",
                isNotModelled: false);
        }

        if (cacheSession.File.Session.Lease is { IsHeld: false })
        {
            return Refuse(
                "BrowserReader.LeaseExpiredOrReleased",
                $"Cannot admit cooperating reader after underlying file lease was released for '{canonicalFileKey}' (II-14 §9).",
                isNotModelled: false);
        }

        incarnation = binding.EntryIncarnation;
        snapshotTag = explicitSnapshotGenerationTag ?? _options.SnapshotGenerationTagProvider?.Invoke(canonicalFileKey, cacheSession);
        return null;
    }

    private BrowserReaderAdmissionResult? ValidateActiveCohortLocked(
        string canonicalFileKey,
        ulong incarnation,
        ulong? snapshotTag,
        BrowserRouteKind storageRoute,
        BrowserAdmissionProfile selectedProfile,
        BrowserReadCacheSession cacheSession,
        bool isExclusive)
    {
        if (!_activeByKey.TryGetValue(canonicalFileKey, out List<CooperatingBrowserReaderLease>? active) || active.Count == 0)
        {
            return null;
        }

        if (selectedProfile == BrowserAdmissionProfile.PrestagedFallbackNoSab)
        {
            return Refuse(
                "NotModelled.BrowserSharedReadersUnqualified",
                $"PrestagedFallbackNoSab profile does not qualify concurrent multi-reader sharing on '{canonicalFileKey}' (II-14 §9, F-164, T-PLAT-22).");
        }

        if (!isExclusive && _options.MaxConcurrentReaders is int maxReaders)
        {
            int activeReaders = 0;
            foreach (CooperatingBrowserReaderLease existing in active)
            {
                if (!existing.IsExclusive && existing.IsHeld)
                {
                    activeReaders++;
                }
            }
            if (activeReaders >= maxReaders)
            {
                return Refuse(
                    "BrowserReaderAdmission.MaxReadersReached",
                    $"Cooperating reader ceiling ({maxReaders}) reached for '{canonicalFileKey}'.",
                    isNotModelled: false);
            }
        }

        foreach (CooperatingBrowserReaderLease existing in active)
        {
            if (existing.IsExclusive)
            {
                // Let LockCoordinator return the authoritative BrowserLock.IncompatibleLockHeld / Reentry refusal.
                continue;
            }

            if (existing.StorageRoute != storageRoute)
            {
                return Refuse(
                    "FileRoute.CompetingRouteKindMismatch",
                    $"File '{canonicalFileKey}' already has cooperating reader(s) on storage route {existing.StorageRoute}; mixing {storageRoute} is prohibited (II-14 §4).",
                    isNotModelled: false);
            }

            if (existing.EffectiveAdmissionProfile != selectedProfile)
            {
                return Refuse(
                    "BrowserReaderAdmission.CompetingProfileMismatch",
                    $"File '{canonicalFileKey}' already has cooperating reader(s) under profile {existing.EffectiveAdmissionProfile}; mixing {selectedProfile} is prohibited (II-14 §9).",
                    isNotModelled: false);
            }

            bool incarnationDiffers = existing.FileIncarnation != incarnation;
            bool generationDiffers = existing.SnapshotGenerationTag != snapshotTag;
            if (incarnationDiffers || generationDiffers)
            {
                if (_options.IdentityMismatchPolicy == BrowserReaderIdentityMismatchPolicy.RefuseOnMismatch)
                {
                    return incarnationDiffers
                        ? Refuse(
                            "BrowserIdentity.CompetingIncarnationMismatch",
                            $"File '{canonicalFileKey}' has active cooperating reader(s) on incarnation {existing.FileIncarnation}; incoming incarnation {incarnation} refused to prevent mixing old/new source pages (II-14 §9, WASM-IDENTITY, T-PLAT-19).",
                            isNotModelled: false)
                        : Refuse(
                            "BrowserIdentity.SnapshotGenerationMismatch",
                            $"File '{canonicalFileKey}' has active cooperating reader(s) on snapshot generation {existing.SnapshotGenerationTag}; incoming generation {snapshotTag} refused (II-14 §9, WASM-IDENTITY).",
                            isNotModelled: false);
                }

                // SeparateIsolatedView mode: still strictly prohibits sharing the SAME PageCache across differing incarnations/generations!
                if (ReferenceEquals(existing.CacheSession, cacheSession))
                {
                    return Refuse(
                        "BrowserIdentity.SharedCacheIncarnationConflict",
                        $"Cannot share one BrowserReadCacheSession across differing incarnations/generations on '{canonicalFileKey}' (II-14 §9, WASM-IDENTITY).",
                        isNotModelled: false);
                }
            }
        }

        return null;
    }

    private BrowserLifecycleSupervisor? ResolveSupervisor(string canonicalFileKey)
    {
        lock (_gate)
        {
            if (_attachedSupervisors.TryGetValue(canonicalFileKey, out BrowserLifecycleSupervisor? attached))
            {
                return attached;
            }
        }
        return _options.SupervisorProvider?.Invoke(canonicalFileKey);
    }

    private void EnsureSupervisorSubscription(string canonicalFileKey, BrowserLifecycleSupervisor supervisor)
    {
        lock (_gate)
        {
            if (_supervisorSubscriptions.ContainsKey((canonicalFileKey, supervisor)))
            {
                return;
            }
        }

        IDisposable subscription = supervisor.RegisterFailureObserver(record =>
            PropagateBrokerLoss(canonicalFileKey, supervisor, record));

        bool discard = false;
        lock (_gate)
        {
            // Never retain dead subscriptions if supervisor already failed or policy is disposed.
            if (Volatile.Read(ref _disposed) != 0 ||
                supervisor.IsSessionFailed ||
                !_supervisorSubscriptions.TryAdd((canonicalFileKey, supervisor), subscription))
            {
                discard = true;
            }
        }

        if (discard)
        {
            subscription.Dispose();
        }
    }

    private static BrowserReaderAdmissionResult Refuse(string code, string detail, bool isNotModelled = true)
    {
        PortableServiceFailure failure = isNotModelled ||
                                         code.StartsWith("NotModelled.", StringComparison.Ordinal) ||
                                         code.StartsWith("NotImplemented.", StringComparison.Ordinal)
            ? PortableDaoErrorBridge.MakeRefusal(code, detail, WorkspaceErrorSource)
            : new PortableServiceFailure(PortableHResults.E_FAIL, code, detail, Source: WorkspaceErrorSource);
        return new BrowserReaderAdmissionResult(false, null, failure);
    }

    private static BrowserReaderAdmissionResult RefuseFromLock(CooperatingLockGrantResult lockRes)
    {
        string code = lockRes.RefusalReason ?? lockRes.Refusal switch
        {
            BrowserLockRefusal.StealProhibited => "NotModelled.WebLockStealProhibited",
            BrowserLockRefusal.MutatorRequiresExclusiveLock => "BrowserLock.MutatorRequiresExclusiveLock",
            BrowserLockRefusal.AncestorIncompatibleLockReentry => "BrowserLock.AncestorIncompatibleLockReentry",
            BrowserLockRefusal.StoragePartitionMismatch => "BrowserLock.StoragePartitionMismatch",
            _ => "BrowserLock.IncompatibleLockHeld",
        };
        return Refuse(code, lockRes.Detail, isNotModelled: code.StartsWith("NotModelled.", StringComparison.Ordinal));
    }
}

/// <summary>
/// Mount-aware, canonical-identity-enforcing <see cref="IBrowserDatabaseRouteProvider"/> for
/// <c>W-10/browser-readers-only</c> (<c>mdjx</c>, <c>II-14 §§5, 9</c>, <c>WASM-READERS</c>, <c>WASM-IDENTITY</c>,
/// <c>T-PLAT-18/19</c>): resolves requested paths and host aliases through <see cref="BrowserMount.ResolvePath"/> so
/// alias paths resolve onto one canonical key, share one <see cref="BrowserReadCacheSession"/> when incarnations match,
/// and enforce <see cref="BrowserMount"/> path/traversal/authority boundaries.
/// </summary>
public sealed class CooperatingBrowserRouteProvider : IBrowserDatabaseRouteProvider, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CanonicalRouteEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<BrowserReadCacheSession> _retiredOwnedSessions = [];
    private readonly ConditionalWeakTable<BrowserReadCacheSession, StrongBox<ulong>> _sessionSnapshotTags = new();
    private readonly IBrowserDynamicRouteAcquirer? _dynamicAcquirer;
    private int _disposed;

    public CooperatingBrowserRouteProvider(
        BrowserMount mount,
        IBrowserDynamicRouteAcquirer? dynamicAcquirer = null)
    {
        ArgumentNullException.ThrowIfNull(mount);
        Mount = mount;
        _dynamicAcquirer = dynamicAcquirer;
    }

    public BrowserMount Mount { get; }

    public int RegisteredCanonicalCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Register a shared <see cref="BrowserReadCacheSession"/> for <paramref name="relativePath"/> (resolved through
    /// <see cref="Mount"/> to its canonical entry key). Any alias registered in <see cref="Mount"/> pointing to this
    /// entry automatically resolves to the same shared <see cref="BrowserReadCacheSession"/> and canonical key.
    /// </summary>
    public string RegisterCanonicalSession(
        string relativePath,
        BrowserReadCacheSession sharedCacheSession,
        BrowserDatabaseOpenOptions? openOptions = null,
        ulong? snapshotGenerationTag = null,
        bool ownsCacheSession = false)
    {
        ArgumentNullException.ThrowIfNull(sharedCacheSession);
        BrowserPathResolutionResult resolved = Mount.ResolvePath(relativePath);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            throw new InvalidOperationException($"Path '{relativePath}' is not admitted in mount '{Mount.MountId}': {resolved.Detail}");
        }

        lock (_gate)
        {
            if (snapshotGenerationTag.HasValue)
            {
                _sessionSnapshotTags.AddOrUpdate(sharedCacheSession, new StrongBox<ulong>(snapshotGenerationTag.Value));
            }
            else
            {
                _sessionSnapshotTags.Remove(sharedCacheSession);
            }

            if (_entries.TryGetValue(resolved.CanonicalEntryKey, out CanonicalRouteEntry? previous) &&
                previous.OwnsCacheSession &&
                previous.StaticSession is not null &&
                !ReferenceEquals(previous.StaticSession, sharedCacheSession))
            {
                _retiredOwnedSessions.Add(previous.StaticSession);
            }

            _entries[resolved.CanonicalEntryKey] = new CanonicalRouteEntry(
                StaticSession: sharedCacheSession,
                SessionFactory: null,
                OpenOptions: openOptions,
                StaticSnapshotTag: snapshotGenerationTag,
                SnapshotTagProvider: null,
                OwnsCacheSession: ownsCacheSession,
                IsSharedCacheSession: true);
        }

        return resolved.CanonicalEntryKey;
    }

    /// <summary>
    /// Resolve the snapshot generation/version tag associated with <paramref name="cacheSession"/> (usable directly as
    /// <see cref="CooperatingBrowserReaderPolicyOptions.SnapshotGenerationTagProvider"/>).
    /// </summary>
    public ulong? GetSnapshotGenerationTag(string canonicalFileKey, BrowserReadCacheSession cacheSession)
    {
        ArgumentNullException.ThrowIfNull(cacheSession);
        if (_sessionSnapshotTags.TryGetValue(cacheSession, out StrongBox<ulong>? tag))
        {
            return tag.Value;
        }

        CanonicalRouteEntry? entry;
        lock (_gate)
        {
            _entries.TryGetValue(canonicalFileKey, out entry);
        }

        if (entry is null)
        {
            return null;
        }

        if (entry.SnapshotTagProvider is not null)
        {
            return entry.SnapshotTagProvider(canonicalFileKey, cacheSession);
        }

        return ReferenceEquals(entry.StaticSession, cacheSession) ? entry.StaticSnapshotTag : null;
    }

    /// <summary>
    /// Register a canonical session factory (for per-open or broker-backed dynamic sessions bound to a canonical key).
    /// </summary>
    public string RegisterCanonicalFactory(
        string relativePath,
        Func<string, BrowserOpenRouteRequest, BrowserReadCacheSession> sessionFactory,
        BrowserDatabaseOpenOptions? openOptions = null,
        Func<string, BrowserReadCacheSession, ulong?>? snapshotTagProvider = null,
        bool ownsCacheSession = true,
        bool isSharedCacheSession = false)
    {
        ArgumentNullException.ThrowIfNull(sessionFactory);
        BrowserPathResolutionResult resolved = Mount.ResolvePath(relativePath);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            throw new InvalidOperationException($"Path '{relativePath}' is not admitted in mount '{Mount.MountId}': {resolved.Detail}");
        }

        lock (_gate)
        {
            _entries[resolved.CanonicalEntryKey] = new CanonicalRouteEntry(
                StaticSession: null,
                SessionFactory: sessionFactory,
                OpenOptions: openOptions,
                StaticSnapshotTag: null,
                SnapshotTagProvider: snapshotTagProvider,
                OwnsCacheSession: ownsCacheSession,
                IsSharedCacheSession: isSharedCacheSession);
        }

        return resolved.CanonicalEntryKey;
    }

    /// <summary>
    /// Replace the backing <see cref="BrowserReadCacheSession"/> for a canonical entry (modeling a replaced backing
    /// snapshot / new incarnation after removal/recreation; <c>WASM-IDENTITY</c>, <c>T-PLAT-19</c>).
    /// </summary>
    public string ReplaceCanonicalSession(
        string relativePath,
        BrowserReadCacheSession replacementSession,
        BrowserDatabaseOpenOptions? openOptions = null,
        ulong? newSnapshotGenerationTag = null,
        bool ownsCacheSession = false) =>
        RegisterCanonicalSession(relativePath, replacementSession, openOptions, newSnapshotGenerationTag, ownsCacheSession);

    public BrowserRouteAcquireResult TryAcquire(BrowserOpenRouteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return new BrowserRouteAcquireResult(
                false,
                null,
                new PortableServiceFailure(
                    PortableHResults.E_FAIL,
                    "BrowserRoute.ProviderDisposed",
                    "CooperatingBrowserRouteProvider has been disposed.",
                    Source: "DAO.Workspace"));
        }

        BrowserPathResolutionResult resolved = Mount.ResolvePath(request.RequestedName);
        if (!resolved.IsAdmitted || string.IsNullOrWhiteSpace(resolved.CanonicalEntryKey))
        {
            string code = resolved.RefusalReason ?? "NotModelled.UnadmittedBrowserPath";
            return new BrowserRouteAcquireResult(
                false,
                null,
                PortableDaoErrorBridge.MakeRefusal(code, resolved.Detail, source: "DAO.Workspace"));
        }

        string canonicalKey = resolved.CanonicalEntryKey;
        CanonicalRouteEntry? entry;
        lock (_gate)
        {
            _entries.TryGetValue(canonicalKey, out entry);
        }

        if (entry is not null)
        {
            BrowserReadCacheSession cacheSession = entry.StaticSession ?? entry.SessionFactory!(canonicalKey, request);
            StorageRouteKind routeKind = MapRouteKind(cacheSession.File.Session.Route);
            ulong? tag = entry.SnapshotTagProvider is not null
                ? entry.SnapshotTagProvider(canonicalKey, cacheSession)
                : entry.StaticSnapshotTag;

            // Shared static sessions remain owned by CooperatingBrowserRouteProvider.Dispose() — never handed
            // to an individual reader lease whose Close() would dispose the shared cache out from under siblings.
            bool leaseOwnsCacheSession = entry.StaticSession is null && !entry.IsSharedCacheSession && entry.OwnsCacheSession;
            BrowserOpenRouteLease lease = new(
                canonicalKey,
                routeKind,
                cacheSession,
                entry.OpenOptions,
                readerAdmission: null,
                ownsCacheSession: leaseOwnsCacheSession,
                onRelease: null,
                isSharedCacheSession: entry.IsSharedCacheSession,
                snapshotGenerationTag: tag);
            return new BrowserRouteAcquireResult(true, lease, null);
        }

        if (request.ActiveBinding.ExecutionProfile.IsPrestagedOnly ||
            request.ActiveBinding.StorageProfile.Enumeration == NamespaceEnumerationSemantics.FixedPrestagedSetOnly)
        {
            return new BrowserRouteAcquireResult(
                false,
                null,
                PortableDaoErrorBridge.MakeRefusal(
                    "NotImplemented.DynamicAcquisitionPrestagedOnly",
                    $"Database '{request.RequestedName}' (canonical '{canonicalKey}') is not prestaged and prestaged-only sessions prohibit dynamic acquisition (II-14 §4).",
                    source: "DAO.Workspace"));
        }

        if (_dynamicAcquirer is not null)
        {
            return _dynamicAcquirer.TryAcquireDynamic(request);
        }

        return new BrowserRouteAcquireResult(
            false,
            null,
            PortableDaoErrorBridge.MakeDaoFailure(
                3024,
                "DAO.Workspace",
                PortableDaoErrorBridge.FileNotFound(request.RequestedName)));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CanonicalRouteEntry[] entries;
        BrowserReadCacheSession[] retired;
        lock (_gate)
        {
            entries = [.. _entries.Values];
            _entries.Clear();
            retired = [.. _retiredOwnedSessions];
            _retiredOwnedSessions.Clear();
        }

        foreach (CanonicalRouteEntry entry in entries)
        {
            if (entry.OwnsCacheSession)
            {
                entry.StaticSession?.Dispose();
            }
        }

        foreach (BrowserReadCacheSession session in retired)
        {
            session.Dispose();
        }
    }

    private static StorageRouteKind MapRouteKind(BrowserRouteKind route) => route switch
    {
        BrowserRouteKind.DirectPreparedHandle => StorageRouteKind.DirectPreparedHandle,
        BrowserRouteKind.BrokerOwnedHandle => StorageRouteKind.BrokerOwnedHandle,
        BrowserRouteKind.PrestagedDirectOnly => StorageRouteKind.PrestagedDirectOnly,
        _ => throw new ArgumentOutOfRangeException(nameof(route), route, null),
    };

    private sealed record CanonicalRouteEntry(
        BrowserReadCacheSession? StaticSession,
        Func<string, BrowserOpenRouteRequest, BrowserReadCacheSession>? SessionFactory,
        BrowserDatabaseOpenOptions? OpenOptions,
        ulong? StaticSnapshotTag,
        Func<string, BrowserReadCacheSession, ulong?>? SnapshotTagProvider,
        bool OwnsCacheSession,
        bool IsSharedCacheSession);
}
