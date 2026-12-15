using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Browser;
using CalcDb.Isam.Portable;
using CalcDb.Storage.Browser;
using CalcDb.Values;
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
    CancellationToken Cancellation = default)
{
    public bool AllowWritable { get; init; }
}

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
/// Request context for <c>DBEngine.CreateDatabase</c> over browser storage (<c>W-08/browser-query-write</c>,
/// <c>II-14 §5.1</c>, <c>R-WASM-1 WASM-CREATE</c>, <c>T-PLAT-65</c>).
/// </summary>
public sealed record BrowserCreateDatabaseRequest(
    string RequestedName,
    string Locale,
    int? Option,
    ActiveDeploymentBinding ActiveBinding,
    CallDomainId CallDomain,
    Func<ulong>? CreationDateBitsProvider = null,
    CancellationToken Cancellation = default);

/// <summary>
/// Outcome of <c>WASM-CREATE</c> dynamic database creation (<c>II-14 §5.1</c>, <c>T-PLAT-65</c>), retaining the
/// exact <see cref="CreationAttempt"/> receipt alongside the opened <see cref="BrowserOpenRouteLease"/> or failure.
/// </summary>
public sealed record BrowserCreateDatabaseResult(
    bool Succeeded,
    BrowserOpenRouteLease? Lease,
    CreationAttempt? CreationAttempt,
    PortableServiceFailure? Failure);

/// <summary>
/// Optional route-provider / acquirer capability for exclusive dynamic database creation (<c>WASM-CREATE</c>,
/// <c>II-14 §5.1</c>, <c>T-PLAT-65</c>). Implemented by <see cref="BrowserDynamicRouteAcquirer"/> and
/// <see cref="BrowserDynamicPathRouteProvider"/>.
/// </summary>
public interface IBrowserDynamicCreateAcquirer
{
    BrowserCreateDatabaseResult TryCreateDynamic(
        BrowserCreateDatabaseRequest request,
        byte[][] synthesizedPages);
}

/// <summary>
/// Per-DBEngine workspace transaction session supplied by <see cref="IBrowserQueryWriteSeam"/>
/// over shared <c>CalcDb.Isam.Transactions.TransactionCoordinator</c> (<c>W-05/resolution-live-rollback</c>).
/// </summary>
public interface IBrowserWorkspaceSession : IDisposable
{
    int TransactionDepth { get; }
    bool IsFaulted { get; }
    PortableServiceFailure? BeginTrans();
    PortableServiceFailure? CommitTrans(int options = 0);
    PortableServiceFailure? Rollback();
    void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord);
    void DeferClosedDatabaseCleanup(Action onSettled);
}

/// <summary>Outcome of executing a SQL DML or DDL statement through <see cref="IBrowserDatabaseQueryWriteSession"/>.</summary>
public sealed record BrowserSqlExecuteResult(
    bool Succeeded,
    int RecordsAffected,
    bool PreservesRecordsAffected,
    PortableServiceFailure? Failure,
    bool SchemaChanged = false);

/// <summary>Metadata for one column of a SQL-backed or writable table-backed browser recordset.</summary>
public sealed record BrowserRecordsetFieldInfo(
    string Name,
    int Ordinal,
    short DaoType,
    int Size,
    int Attributes,
    int CollatingOrder,
    string SourceField,
    string SourceTable,
    bool DataUpdatable,
    bool Required = false,
    bool AllowZeroLength = false,
    ColumnDescriptor? UnderlyingColumn = null);

/// <summary>
/// Live cursor session returned by <see cref="IBrowserDatabaseQueryWriteSession"/> for either a SQL SELECT / saved
/// QueryDef cursor (with bounded <see cref="BrowserSpillBackingPool"/> and <see cref="BrowserMemoryBudget"/> accounting)
/// or a writable table cursor over shared <c>CalcDb.Isam.Edit.EditFrame</c> + <c>TransactionCoordinator</c>.
/// </summary>
public interface IBrowserQueryWriteCursor : IDisposable
{
    string SourceName { get; }
    short RecordsetType { get; }
    bool IsSqlCursor { get; }
    bool Updatable { get; }
    short EditMode { get; }
    bool Bof { get; }
    bool Eof { get; }
    bool NoMatch { get; }
    long RecordCount { get; }
    bool Bookmarkable { get; }
    int? AbsolutePosition { get; }
    string CurrentIndexName { get; }
    bool IsClosed { get; }
    IReadOnlyList<BrowserRecordsetFieldInfo> Fields { get; }
    TableDefinition? UnderlyingTable { get; }
    int SpillBackingsUsed { get; }
    long SpillBytesWritten { get; }

    PortableServiceResult<OwnedVariant?> ReadField(int ordinal);
    PortableServiceResult<int> GetFieldSize(int ordinal);
    PortableServiceFailure? WriteField(int ordinal, OwnedVariant value);

    PortableServiceFailure? MoveFirst();
    PortableServiceFailure? MoveLast();
    PortableServiceFailure? MoveNext();
    PortableServiceFailure? MovePrevious();
    PortableServiceFailure? Move(int rows, byte[]? startBookmark = null);

    PortableServiceResult<byte[]> GetBookmark();
    PortableServiceFailure? SetBookmark(byte[] bookmark);
    PortableServiceResult<float> GetPercentPosition();
    PortableServiceFailure? SetPercentPosition(float percent);
    PortableServiceFailure? SetAbsolutePosition(int position);
    PortableServiceFailure? SetIndex(string? indexName);
    PortableServiceFailure? Seek(SeekOperator op, IReadOnlyList<OwnedVariant> keys, uint lcid);

    PortableServiceFailure? AddNew();
    PortableServiceFailure? Edit();
    PortableServiceFailure? Update(int updateType = 1, bool force = false);
    PortableServiceFailure? CancelUpdate();
    PortableServiceFailure? Delete();

    PortableServiceResult<IBrowserQueryWriteCursor> Clone();
    void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord);
    void Close();
}

/// <summary>
/// Per-database writable/SQL session attached to a <see cref="PortableDaoDatabase"/> when
/// <see cref="BrowserPortableCallerRuntime.QueryWriteSeam"/> is configured (<c>W-08/browser-query-write</c>).
/// </summary>
public interface IBrowserDatabaseQueryWriteSession : IDisposable
{
    bool IsWritable { get; }
    bool IsFaulted { get; }
    ulong CurrentPageCount { get; }
    CatalogSnapshot CurrentCatalog { get; }
    DatabaseHeader Header { get; }
    FileProfile Profile { get; }

    void RefreshCatalog();
    bool TryDecodeTableDefinition(CatalogEntry entry, out TableDefinition? table, out PortableServiceFailure? failure);
    PropertyBlob? TryReadPropertyBlob(CatalogEntry entry);
    bool IsSavedQuery(string name);

    PortableServiceResult<IBrowserQueryWriteCursor> OpenRecordset(
        string source,
        short recordsetType,
        bool typeOmitted,
        bool readOnlyOption,
        CancellationToken cancellation = default);

    BrowserSqlExecuteResult ExecuteSql(
        string sql,
        int options = 0,
        CancellationToken cancellation = default);

    PortableServiceResult<byte[]> ExportPhysicalBytes();
    bool HasActiveTransactionParticipation { get; }
    void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord);
    PortableServiceFailure? Close();
}

/// <summary>
/// Extension seam for <c>W-08/browser-query-write</c> (<c>stzj</c>, <c>II-16 §24</c> F-221 line 690):
/// enables writable browser opens, <c>CreateDatabase</c>, Access SQL queries/action/DDL statements,
/// bounded <c>WASM-SPILL</c>, and live workspace transactions over direct or broker-owned sessions without
/// duplicating <see cref="PortableDaoDbEngine"/> or <see cref="PortableDaoDatabase"/>.
/// Absent in <c>W-08/browser-dynamic-path</c>, keeping writable opens (<c>NotImplemented.BrowserWritableOpen</c>) and
/// SQL queries (<c>NotModelled.BrowserQueryOrWrite</c>) honestly refused.
/// </summary>
public interface IBrowserQueryWriteSeam
{
    bool SupportsWritableOpen { get; }
    bool SupportsSqlQueries { get; }
    bool SupportsCreateDatabase { get; }

    IBrowserWorkspaceSession CreateWorkspaceSession(BrowserPortableCallerRuntime runtime);

    PortableServiceResult<IBrowserDatabaseQueryWriteSession> AttachDatabaseSession(
        IBrowserWorkspaceSession workspace,
        BrowserDatabaseReader reader,
        BrowserOpenRouteLease routeLease,
        bool readOnly);

    BrowserCreateDatabaseResult CreateDatabase(
        IBrowserWorkspaceSession workspace,
        BrowserCreateDatabaseRequest request,
        IBrowserDatabaseRouteProvider routeProvider);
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
public sealed class PrestagedBrowserRouteProvider : IBrowserDatabaseRouteProvider, IBrowserDynamicCreateAcquirer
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

    public BrowserCreateDatabaseResult TryCreateDynamic(BrowserCreateDatabaseRequest request, byte[][] synthesizedPages)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(synthesizedPages);

        if (request.ActiveBinding.ExecutionProfile.IsPrestagedOnly ||
            request.ActiveBinding.StorageProfile.Enumeration == NamespaceEnumerationSemantics.FixedPrestagedSetOnly)
        {
            return new BrowserCreateDatabaseResult(
                false,
                null,
                null,
                PortableDaoErrorBridge.MakeRefusal(
                    "NotImplemented.DynamicAcquisitionPrestagedOnly",
                    $"Database '{request.RequestedName}' cannot be created dynamically on a prestaged-only session (II-14 §§4, 5.1).",
                    source: "DAO.Workspace"));
        }

        if (_dynamicAcquirer is IBrowserDynamicCreateAcquirer creator)
        {
            return creator.TryCreateDynamic(request, synthesizedPages);
        }

        return new BrowserCreateDatabaseResult(
            false,
            null,
            null,
            PortableDaoErrorBridge.MakeRefusal(
                "NotImplemented.BrowserCreateDatabase",
                "Route provider has no dynamic creation acquirer attached for WASM-CREATE.",
                source: "DAO.Workspace"));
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
