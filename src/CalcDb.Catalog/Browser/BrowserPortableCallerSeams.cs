using CalcDb.Foundation;
using CalcDb.Isam.Browser;
using CalcDb.Isam.Portable;
using CalcDb.Storage.Browser;
using CalcDb.Values.Portable;

namespace CalcDb.Catalog.Browser;

/// <summary>
/// Request context passed to <see cref="IBrowserDatabaseRouteProvider"/> and downstream browser seams when
/// <c>DBEngine.OpenDatabase</c> resolves a database name (<c>W-08/portable-caller</c>, <c>W-08/browser-dynamic-path</c>,
/// <c>W-10/browser-readers-only</c>).
/// </summary>
public sealed record BrowserOpenRouteRequest(
    string RequestedName,
    bool ReadOnly,
    bool Exclusive,
    string Connect,
    ActiveDeploymentBinding ActiveBinding,
    CallDomainId CallDomain,
    CancellationToken Cancellation = default);

/// <summary>
/// Disposable multi-reader admission lease returned by <see cref="IBrowserReaderAdmissionPolicy"/>
/// (extension seam for downstream <c>W-10/browser-readers-only</c> <c>mdjx</c>; <c>II-14 §9</c>, <c>T-PLAT-18/19</c>).
/// </summary>
public interface IBrowserReaderAdmissionLease : IDisposable
{
    string CanonicalFileKey { get; }
    BrowserAdmissionProfile EffectiveAdmissionProfile { get; }
    bool IsHeld { get; }
}

/// <summary>
/// Extended cooperating reader/exclusive admission lease for <c>W-10/browser-readers-only</c> (<c>mdjx</c>,
/// <c>II-14 §§8–9</c>, <c>WASM-READERS</c>, <c>WASM-IDENTITY</c>, <c>WASM-BROKER-LOSS</c>, <c>VIEW-ADMIT</c>):
/// carries canonical file incarnation/generation identity, broker-loss fault state, <see cref="ReadView"/> registration
/// guarded by lease liveness, and deterministic fault-observer registration.
/// </summary>
public interface IBrowserCooperatingReaderLease : IBrowserReaderAdmissionLease
{
    ulong FileIncarnation { get; }
    ulong? SnapshotGenerationTag { get; }
    bool IsExclusive { get; }
    bool IsFaulted { get; }
    SupervisorFailureRecord? BrokerLossFailure { get; }
    IDisposable RegisterBrokerLossCallback(Action<SupervisorFailureRecord> onBrokerLoss);
    CalcDb.Storage.ViewResult TryRegisterView(
        CalcDb.Storage.PublicationAttempt? within = null,
        CancellationToken cancellation = default);
    void ReleaseTrackedView(CalcDb.Storage.ReadView view);
}

/// <summary>Outcome of requesting reader-only admission from <see cref="IBrowserReaderAdmissionPolicy"/>.</summary>
public sealed record BrowserReaderAdmissionResult(
    bool IsAdmitted,
    IBrowserReaderAdmissionLease? Lease,
    PortableServiceFailure? Failure);

/// <summary>
/// Extension seam for <c>W-10/browser-readers-only</c> (<c>mdjx</c>, <c>II-14 §9</c>, <c>R-WASM-1 WASM-READERS</c>):
/// mediates cooperating multi-reader admission and late-writer exclusion on <c>OpenDatabase</c> and deterministic
/// release on <c>Database.Close</c> without duplicating <see cref="PortableDaoDbEngine"/>.
/// </summary>
public interface IBrowserReaderAdmissionPolicy
{
    BrowserReaderAdmissionResult TryAcquireReader(
        string canonicalFileKey,
        BrowserOpenRouteRequest request,
        BrowserReadCacheSession cacheSession);
}

/// <summary>
/// Optional extension implemented by concrete <c>W-10/browser-readers-only</c> policies so
/// <c>OpenDatabase(..., exclusive: true)</c> also acquires an exclusive cooperating lock on
/// <see cref="CooperatingWebLockCoordinator"/> and mutually excludes cooperating readers and host writers
/// across contexts (<c>II-14 §9</c>, <c>T-PLAT-18</c>).
/// </summary>
public interface IBrowserExclusiveAdmissionPolicy : IBrowserReaderAdmissionPolicy
{
    BrowserReaderAdmissionResult TryAcquireReader(
        string canonicalFileKey,
        BrowserOpenRouteRequest request,
        BrowserReadCacheSession cacheSession,
        ulong? snapshotGenerationTag);

    BrowserReaderAdmissionResult TryAcquireExclusive(
        string canonicalFileKey,
        BrowserOpenRouteRequest request,
        BrowserReadCacheSession cacheSession,
        ulong? snapshotGenerationTag = null);
}

/// <summary>
/// Extension seam for <c>W-08/browser-dynamic-path</c> (<c>pr9k</c>, <c>II-14 §§4–7</c>, <c>R-WASM-1 WASM-OPEN</c>):
/// acquires a runtime-opened <see cref="BrowserReadCacheSession"/> through the dedicated storage broker when a
/// database name is not already prepared/prestaged before the VBA call.
/// </summary>
public interface IBrowserDynamicRouteAcquirer
{
    BrowserRouteAcquireResult TryAcquireDynamic(BrowserOpenRouteRequest request);
}

/// <summary>
/// Extension seam for downstream <c>W-08/browser-query-write</c> (<c>stzj</c>, <c>II-16 §24</c> F-221 line 690):
/// enables future writable browser opens, <c>CreateDatabase</c>, and Access SQL queries/action statements over
/// direct or broker-owned sessions without duplicating <see cref="PortableDaoDbEngine"/> or <see cref="PortableDaoDatabase"/>.
/// Absent in <c>W-08/browser-dynamic-path</c>, keeping writable opens (<c>NotImplemented.BrowserWritableOpen</c>) and
/// SQL queries (<c>NotModelled.BrowserQueryOrWrite</c>) honestly refused.
/// </summary>
public interface IBrowserQueryWriteSeam
{
    bool SupportsWritableOpen { get; }
    bool SupportsSqlQueries { get; }
}

/// <summary>
/// Owned route lease returned by <see cref="IBrowserDatabaseRouteProvider.TryAcquire"/> and released deterministically
/// when the opened <see cref="PortableDaoDatabase"/> closes.
/// </summary>
public sealed class BrowserOpenRouteLease : IDisposable
{
    private readonly Action? _onRelease;
    private int _disposed;

    public BrowserOpenRouteLease(
        string canonicalFileKey,
        StorageRouteKind routeKind,
        BrowserReadCacheSession cacheSession,
        BrowserDatabaseOpenOptions? openOptions = null,
        IBrowserReaderAdmissionLease? readerAdmission = null,
        bool ownsCacheSession = false,
        Action? onRelease = null,
        bool isSharedCacheSession = false,
        ulong? snapshotGenerationTag = null,
        BrowserLifecycleSupervisor? lifecycleSupervisor = null,
        Func<BrowserPrimitiveResult>? closeHandleAction = null)
    {
        ArgumentNullException.ThrowIfNull(cacheSession);
        CanonicalFileKey = canonicalFileKey;
        RouteKind = routeKind;
        CacheSession = cacheSession;
        OpenOptions = openOptions;
        ReaderAdmission = readerAdmission;
        OwnsCacheSession = ownsCacheSession;
        _onRelease = onRelease;
        IsSharedCacheSession = isSharedCacheSession;
        SnapshotGenerationTag = snapshotGenerationTag;
        LifecycleSupervisor = lifecycleSupervisor;
        CloseHandleAction = closeHandleAction;
    }

    public string CanonicalFileKey { get; }
    public StorageRouteKind RouteKind { get; }
    public BrowserReadCacheSession CacheSession { get; }
    public BrowserDatabaseOpenOptions? OpenOptions { get; }
    public IBrowserReaderAdmissionLease? ReaderAdmission { get; }
    public bool OwnsCacheSession { get; }
    public bool IsSharedCacheSession { get; }
    public ulong? SnapshotGenerationTag { get; }
    public BrowserLifecycleSupervisor? LifecycleSupervisor { get; }
    public Func<BrowserPrimitiveResult>? CloseHandleAction { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                ReaderAdmission?.Dispose();
            }
            finally
            {
                try
                {
                    _onRelease?.Invoke();
                }
                finally
                {
                    if (OwnsCacheSession)
                    {
                        CacheSession.Dispose();
                    }
                }
            }
        }
    }
}

/// <summary>Outcome of acquiring a browser database route for <c>OpenDatabase</c>.</summary>
public sealed record BrowserRouteAcquireResult(
    bool Succeeded,
    BrowserOpenRouteLease? Lease,
    PortableServiceFailure? Failure);

/// <summary>
/// Database-open route provider consumed by <see cref="BrowserPortableCallerRuntime"/> and
/// <see cref="PortableDaoDbEngine"/> (<c>WASM-DIRECT</c>, <c>W-08/portable-caller</c>, <c>W-08/browser-dynamic-path</c>).
/// </summary>
public interface IBrowserDatabaseRouteProvider
{
    BrowserRouteAcquireResult TryAcquire(BrowserOpenRouteRequest request);
}

/// <summary>
/// Prepared/prestaged <c>WASM-DIRECT</c> route provider for <c>W-08/portable-caller</c> (<c>69q3</c>, <c>II-14 §§4–5</c>,
/// <c>T-PLAT-04</c>): resolves prepared direct handles registered before VBA entry, delegates unprepared names to an
/// optional <see cref="IBrowserDynamicRouteAcquirer"/> (<c>W-08/browser-dynamic-path</c> seam), and otherwise refuses
/// unprepared names honestly (<c>NotImplemented.DynamicAcquisitionPrestagedOnly</c> on prestaged-only sessions or
/// DAO <c>3024</c>).
/// </summary>
public sealed class PrestagedBrowserRouteProvider : IBrowserDatabaseRouteProvider
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PreparedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly IBrowserDynamicRouteAcquirer? _dynamicAcquirer;

    public PrestagedBrowserRouteProvider(IBrowserDynamicRouteAcquirer? dynamicAcquirer = null)
    {
        _dynamicAcquirer = dynamicAcquirer;
    }

    public int RegisteredCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Registers a prepared/prestaged <see cref="BrowserReadCacheSession"/> for direct open by <paramref name="databaseName"/>.</summary>
    public void RegisterPrepared(
        string databaseName,
        BrowserReadCacheSession cacheSession,
        BrowserDatabaseOpenOptions? openOptions = null,
        bool ownsCacheSession = false)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new ArgumentException("Database name cannot be empty.", nameof(databaseName));
        }
        ArgumentNullException.ThrowIfNull(cacheSession);

        lock (_gate)
        {
            _entries[databaseName] = new PreparedEntry(cacheSession, openOptions, ownsCacheSession);
        }
    }

    /// <summary>Registers a factory producing a fresh <see cref="BrowserReadCacheSession"/> for repeated direct opens.</summary>
    public void RegisterPreparedFactory(
        string databaseName,
        Func<BrowserReadCacheSession> sessionFactory,
        BrowserDatabaseOpenOptions? openOptions = null,
        bool ownsCacheSession = true)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new ArgumentException("Database name cannot be empty.", nameof(databaseName));
        }
        ArgumentNullException.ThrowIfNull(sessionFactory);

        lock (_gate)
        {
            _entries[databaseName] = new PreparedEntry(null, openOptions, ownsCacheSession, sessionFactory);
        }
    }

    public bool Unregister(string databaseName)
    {
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            return false;
        }
        lock (_gate)
        {
            return _entries.Remove(databaseName);
        }
    }

    public BrowserRouteAcquireResult TryAcquire(BrowserOpenRouteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        PreparedEntry? entry;
        lock (_gate)
        {
            _entries.TryGetValue(request.RequestedName, out entry);
        }

        if (entry is not null)
        {
            BrowserReadCacheSession cacheSession = entry.StaticSession ?? entry.SessionFactory!();
            string canonicalKey = cacheSession.File.Session.Binding.CanonicalEntryKey;
            StorageRouteKind routeKind = MapRouteKind(cacheSession.File.Session.Route);
            BrowserOpenRouteLease lease = new(
                canonicalKey,
                routeKind,
                cacheSession,
                entry.OpenOptions,
                readerAdmission: null,
                ownsCacheSession: entry.OwnsCacheSession);
            return new BrowserRouteAcquireResult(true, lease, null);
        }

        // II-14 §4: On a prestaged-only binding, refuse unprepared names BEFORE calling any dynamic acquirer.
        if (request.ActiveBinding.ExecutionProfile.IsPrestagedOnly ||
            request.ActiveBinding.StorageProfile.Enumeration == NamespaceEnumerationSemantics.FixedPrestagedSetOnly)
        {
            return new BrowserRouteAcquireResult(
                false,
                null,
                PortableDaoErrorBridge.MakeRefusal(
                    "NotImplemented.DynamicAcquisitionPrestagedOnly",
                    $"Database '{request.RequestedName}' is not in the prestaged direct set and prestaged-only sessions prohibit dynamic acquisition (II-14 §4).",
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

    private static StorageRouteKind MapRouteKind(BrowserRouteKind route) => route switch
    {
        BrowserRouteKind.DirectPreparedHandle => StorageRouteKind.DirectPreparedHandle,
        BrowserRouteKind.BrokerOwnedHandle => StorageRouteKind.BrokerOwnedHandle,
        BrowserRouteKind.PrestagedDirectOnly => StorageRouteKind.PrestagedDirectOnly,
        _ => throw new ArgumentOutOfRangeException(nameof(route), route, null),
    };

    private sealed record PreparedEntry(
        BrowserReadCacheSession? StaticSession,
        BrowserDatabaseOpenOptions? OpenOptions,
        bool OwnsCacheSession,
        Func<BrowserReadCacheSession>? SessionFactory = null);
}
