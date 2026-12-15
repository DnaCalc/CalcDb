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
/// Base class for all portable DAO objects exposed by <see cref="BrowserPortableCallerRuntime"/>
/// (<c>W-08/portable-caller</c>, <c>69q3</c>; <c>WASM-ABI</c>, <c>FND-DISPATCH</c>, <c>FND-ERROR</c>).
/// Binds an immutable <see cref="PortableObjectHandle"/>, <see cref="PortableTypeInfo"/>, and
/// <see cref="PortableDispatchCoordinator"/> and deterministically revokes its 32-bit handle on final release.
/// </summary>
public abstract class PortableDaoObjectBase : PortableObjectBase, IPortableSupportErrorInfo
{
    private readonly PortableDispatchCoordinator _coordinator;
    private readonly Guid _primaryInterfaceId;

    protected PortableDaoObjectBase(
        BrowserPortableCallerRuntime runtime,
        Guid primaryInterfaceId,
        IEnumerable<Guid> supportedInterfaces,
        string daoSourceName,
        Action? onFinalRelease = null)
        : base(
            Guid.NewGuid(),
            runtime.ActiveBinding.HostBinding,
            runtime.ActiveBinding.ProgramGeneration,
            [PortableHResults.IidIDispatch, primaryInterfaceId, .. supportedInterfaces],
            onFinalRelease)
    {
        Runtime = runtime;
        _primaryInterfaceId = primaryInterfaceId;
        DaoSourceName = daoSourceName;
        TypeInfo = runtime.RequireTypeInfo(primaryInterfaceId);
        _coordinator = new PortableDispatchCoordinator(TypeInfo, runtime.RuntimeDomain, runtime.ActiveBinding.TargetDeclaration);

        PortableServiceResult<PortableObjectHandle> reg = runtime.Handles.Register(this, primaryInterfaceId);
        if (!reg.Succeeded)
        {
            throw new InvalidOperationException(reg.Failure?.Message ?? "Unable to register portable object handle.");
        }
        Handle = reg.Value;
    }

    public BrowserPortableCallerRuntime Runtime { get; }
    public PortableObjectHandle Handle { get; }
    public PortableTypeInfo TypeInfo { get; }
    public string DaoSourceName { get; }

    public bool InterfaceSupportsErrorInfo(Guid interfaceId) =>
        interfaceId == _primaryInterfaceId || interfaceId == PortableHResults.IidIDispatch;

    public PortableDispatchInvokeResult InvokeDispatch(
        int dispId,
        PortableInvokeKind invokeKind,
        PortableDispParams dispParams,
        uint lcid,
        AllocationBudget budget,
        PortableErrorSlot? errorSlot) =>
        _coordinator.Invoke(
            dispId,
            invokeKind,
            dispParams,
            lcid,
            budget,
            InvokeMemberCore,
            errorSlot);

    protected abstract PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame);

    protected static PortableServiceResult<OwnedVariant?> OkVoid() =>
        PortableServiceResult.Ok<OwnedVariant?>(null);

    protected static PortableServiceResult<OwnedVariant?> OkValue(OwnedVariant value) =>
        PortableServiceResult.Ok<OwnedVariant?>(value);

    protected static PortableServiceResult<OwnedVariant?> OkHandle(PortableObjectHandle handle) =>
        PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt32(unchecked((int)handle.Address)));

    protected PortableServiceResult<OwnedVariant?> FailDao(
        PortableDaoErrorBridge errors,
        int number,
        string description,
        string? sourceOverride = null)
    {
        string source = sourceOverride ?? DaoSourceName;
        errors.RecordDaoError(number, source, description);
        return PortableServiceResult.Fail<OwnedVariant?>(PortableDaoErrorBridge.MakeDaoFailure(number, source, description));
    }

    /// <summary>
    /// Returns a named <c>NotModelled.*</c>/<c>NotImplemented.*</c> refusal (<c>E_NOTIMPL</c>) without polluting
    /// <c>DBEngine.Errors</c> (<c>R-ORACLE-1 OR-OBS</c>: only <c>0x800Axxxx</c> DAO failures populate <c>DBEngine.Errors</c>).
    /// </summary>
    protected PortableServiceResult<OwnedVariant?> FailRefusal(
        string refusalCode,
        string detail,
        string? sourceOverride = null)
    {
        PortableServiceFailure refusal = PortableDaoErrorBridge.MakeRefusal(refusalCode, detail, sourceOverride ?? DaoSourceName);
        return PortableServiceResult.Fail<OwnedVariant?>(refusal);
    }

    protected PortableServiceResult<OwnedVariant?> FailBrowser(
        PortableDaoErrorBridge errors,
        BrowserReaderFailure failure,
        string? sourceOverride = null)
    {
        string source = sourceOverride ?? DaoSourceName;
        PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(failure, source);
        errors.RecordFailure(mapped, source);
        return PortableServiceResult.Fail<OwnedVariant?>(mapped);
    }

    protected override void OnFinalReleaseCore()
    {
        Runtime.Handles.Revoke(this);
    }
}

/// <summary>
/// Portable <c>IEnumVARIANT</c> object handle wrapper returned by collection <c>_NewEnum</c> (<c>DISPID_NEWENUM = -4</c>,
/// <c>FND-ENUM</c>, <c>T-INT-44</c>). Retains an owning reference to its parent collection so releasing the collection
/// handle while an enumerator is live never revives released items or leaks handles.
/// </summary>
public sealed class PortableDaoEnumeratorObject : PortableObjectBase, IDisposable
{
    private static readonly Guid IidEnumVariant = new("00020404-0000-0000-C000-000000000046");
    private readonly BrowserPortableCallerRuntime _runtime;
    private readonly PortableDaoObjectBase _ownerCollection;
    private readonly Func<PortableServiceFailure?>? _brokerLossCheck;
    private int _disposed;

    internal PortableDaoEnumeratorObject(
        BrowserPortableCallerRuntime runtime,
        PortableDaoObjectBase ownerCollection,
        PortableEnumVariant enumerator,
        Func<PortableServiceFailure?>? brokerLossCheck = null)
        : base(
            Guid.NewGuid(),
            runtime.ActiveBinding.HostBinding,
            runtime.ActiveBinding.ProgramGeneration,
            [IidEnumVariant])
    {
        _runtime = runtime;
        _ownerCollection = ownerCollection;
        _brokerLossCheck = brokerLossCheck;
        Enumerator = enumerator;

        ownerCollection.AddRef();
        try
        {
            PortableServiceResult<PortableObjectHandle> reg = runtime.Handles.Register(this, IidEnumVariant);
            if (!reg.Succeeded)
            {
                enumerator.Dispose();
                throw new InvalidOperationException(reg.Failure?.Message ?? "Unable to register enumerator handle.");
            }
            Handle = reg.Value;
        }
        catch
        {
            ownerCollection.Release();
            throw;
        }
    }

    public PortableObjectHandle Handle { get; }
    public PortableEnumVariant Enumerator { get; }

    public PortableEnumNextResult Next(int requestedCount, AllocationBudget? budget = null) =>
        Enumerator.Next(requestedCount, budget);

    public int Skip(int count) =>
        _brokerLossCheck?.Invoke() is { } fault ? fault.HResult : Enumerator.Skip(count);

    public int Reset() =>
        _brokerLossCheck?.Invoke() is { } fault ? fault.HResult : Enumerator.Reset();

    public PortableServiceResult<PortableDaoEnumeratorObject> Clone()
    {
        if (_brokerLossCheck?.Invoke() is { } fault)
        {
            return PortableServiceResult.Fail<PortableDaoEnumeratorObject>(fault);
        }

        PortableServiceResult<PortableEnumVariant> cloned = Enumerator.Clone();
        if (!cloned.Succeeded || cloned.Value is null)
        {
            return PortableServiceResult.Fail<PortableDaoEnumeratorObject>(cloned.Failure!);
        }
        return PortableServiceResult.Ok<PortableDaoEnumeratorObject>(
            new PortableDaoEnumeratorObject(_runtime, _ownerCollection, cloned.Value, _brokerLossCheck));
    }

    protected override void OnFinalReleaseCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _runtime.Handles.Revoke(this);
            Enumerator.Dispose();
            _ownerCollection.Release();
        }
    }

    /// <summary>Idempotently drops the caller's single reference if still held (aligned with COM <see cref="PortableObjectBase.Release"/>).</summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) == 0 && RefCount > 0)
        {
            Release();
        }
    }
}

/// <summary>
/// Browser portable <c>DAO.DbEngine</c> (<c>_DBEngine</c>, <c>W-08/portable-caller</c>, <c>69q3</c>):
/// opens read-only <see cref="PortableDaoDatabase"/> instances through <see cref="IBrowserDatabaseRouteProvider"/>,
/// <see cref="BrowserFileRouteRegistry"/>, optional <see cref="IBrowserReaderAdmissionPolicy"/>, and
/// <see cref="BrowserDatabaseReader.TryOpen"/>, maintaining the live <see cref="PortableDaoErrorBridge"/> collection
/// (<c>R-ORACLE-1 OR-OBS</c>: latest DAO failure replaces earlier one; success never clears it).
/// </summary>
public sealed class PortableDaoDbEngine : PortableDaoObjectBase
{
    private const string WorkspaceErrorSource = "DAO.Workspace"; // DbEngine.cs:1670: OpenDatabase errors source from DAO.Workspace.
    private const string AceEngineVersion = "16.0"; // DbEngine.cs:243 (r-dao-1-err-1/manifest-library).

    private readonly Lock _gate = new();
    private readonly List<PortableDaoDatabase> _openDatabases = [];
    private readonly IBrowserWorkspaceSession? _workspaceSession;
    private PortableDaoErrors? _errorsCache; // Non-owning cache: PortableDaoErrors holds AddRef on this DBEngine.

    internal PortableDaoDbEngine(
        BrowserPortableCallerRuntime runtime,
        ActiveDeploymentBinding binding,
        Action onFinalRelease)
        : base(
            runtime,
            PortableDaoTypeCatalog.IidDbEngine,
            [PortableDaoTypeCatalog.IidDao],
            "DAO.DbEngine",
            onFinalRelease)
    {
        _ = binding;
        ErrorBridge = new PortableDaoErrorBridge();
        if (runtime.QueryWriteSeam is { } queryWriteSeam)
        {
            _workspaceSession = queryWriteSeam.CreateWorkspaceSession(runtime);
        }
    }

    public PortableDaoErrorBridge ErrorBridge { get; }

    /// <summary>Current explicit workspace transaction nesting depth (<c>W-05/resolution-live-rollback</c>).</summary>
    public int TransactionDepth => _workspaceSession?.TransactionDepth ?? 0;

    /// <summary>Most recent <see cref="CreationAttempt"/> receipt recorded by <see cref="CreateDatabase"/> (<c>WASM-CREATE</c>, <c>T-PLAT-65</c>).</summary>
    public CreationAttempt? LastCreationAttempt { get; private set; }

    /// <summary>Starts a workspace transaction (<c>DAO.Workspace.BeginTrans</c>; <c>W-05/resolution-live-rollback</c>).</summary>
    public PortableServiceFailure? BeginTrans()
    {
        if (_workspaceSession is null)
        {
            return PortableDaoErrorBridge.MakeRefusal(
                "NotImplemented.BrowserTransactions",
                "Workspace.BeginTrans requires W-08/browser-query-write.",
                WorkspaceErrorSource);
        }
        PortableServiceFailure? fail = _workspaceSession.BeginTrans();
        if (fail is not null)
        {
            ErrorBridge.RecordFailure(fail, WorkspaceErrorSource);
        }
        return fail;
    }

    /// <summary>Commits the current workspace transaction (<c>options=0</c> ordinary or <c>1</c> <c>dbForceOSFlush</c>; <c>T-PLAT-17</c>).</summary>
    public PortableServiceFailure? CommitTrans(int options = 0)
    {
        if (_workspaceSession is null)
        {
            return PortableDaoErrorBridge.MakeRefusal(
                "NotImplemented.BrowserTransactions",
                "Workspace.CommitTrans requires W-08/browser-query-write.",
                WorkspaceErrorSource);
        }
        PortableServiceFailure? fail = _workspaceSession.CommitTrans(options);
        if (fail is not null)
        {
            ErrorBridge.RecordFailure(fail, WorkspaceErrorSource);
            return fail;
        }
        RefreshOpenDatabaseCatalogs();
        return null;
    }

    /// <summary>Rolls back the current workspace transaction (<c>DAO.Workspace.Rollback</c>; <c>W-05/resolution-live-rollback</c>).</summary>
    public PortableServiceFailure? Rollback()
    {
        if (_workspaceSession is null)
        {
            return PortableDaoErrorBridge.MakeRefusal(
                "NotImplemented.BrowserTransactions",
                "Workspace.Rollback requires W-08/browser-query-write.",
                WorkspaceErrorSource);
        }
        PortableServiceFailure? fail = _workspaceSession.Rollback();
        if (fail is not null)
        {
            ErrorBridge.RecordFailure(fail, WorkspaceErrorSource);
            return fail;
        }
        RefreshOpenDatabaseCatalogs();
        return null;
    }

    internal void RefreshOpenDatabaseCatalogs()
    {
        PortableDaoDatabase[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _openDatabases];
        }
        foreach (PortableDaoDatabase db in snapshot)
        {
            db.InvalidateSchemaCaches();
        }
    }

    internal IBrowserWorkspaceSession? WorkspaceSession => _workspaceSession;

    internal void NotifyWorkspaceBrokerLoss(SupervisorFailureRecord failureRecord) =>
        _workspaceSession?.FaultFromBrokerLoss(failureRecord);

    public int OpenDatabaseCount
    {
        get
        {
            lock (_gate)
            {
                return _openDatabases.Count;
            }
        }
    }

    /// <summary>
    /// Opens a read-only database through the runtime's <see cref="IBrowserDatabaseRouteProvider"/>, enforcing
    /// <see cref="BrowserFileRouteRegistry"/> single-route exclusivity (or cooperating same-route-kind agreement under
    /// <see cref="IBrowserReaderAdmissionPolicy"/>).
    /// </summary>
    public PortableServiceResult<PortableDaoDatabase> OpenDatabase(
        string name,
        bool exclusive = false,
        bool readOnly = true,
        string connect = "",
        CallDomainId? callDomain = null,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            PortableServiceFailure badArg = PortableDaoErrorBridge.MakeDaoFailure(3001, WorkspaceErrorSource, PortableDaoErrorBridge.InvalidArgument);
            ErrorBridge.RecordFailure(badArg, WorkspaceErrorSource);
            return PortableServiceResult.Fail<PortableDaoDatabase>(badArg);
        }

        bool allowWritable = !readOnly && Runtime.QueryWriteSeam is { SupportsWritableOpen: true };
        if (!readOnly && !allowWritable)
        {
            return PortableServiceResult.Fail<PortableDaoDatabase>(
                PortableDaoErrorBridge.MakeRefusal(
                    "NotImplemented.BrowserWritableOpen",
                    "W-08/portable-caller and W-08/browser-dynamic-path admit ReadOnly=true opens only; writable browser mutation belongs to W-08/browser-query-write.",
                    WorkspaceErrorSource));
        }

        if (!string.IsNullOrWhiteSpace(connect) &&
            !connect.Trim().Equals(";", StringComparison.Ordinal))
        {
            return PortableServiceResult.Fail<PortableDaoDatabase>(
                PortableDaoErrorBridge.MakeRefusal(
                    "NotModelled.BrowserOpenConnectOption",
                    $"Connect string '{connect}' (database password / external ODBC / workgroup) is not modelled in browser direct-read W-08/portable-caller.",
                    WorkspaceErrorSource));
        }

        CallDomainId effectiveCallDomain = callDomain is { IsValid: true } cd ? cd : Runtime.RuntimeDomain.CallDomain;
        BrowserOpenRouteRequest request = new(name, readOnly, exclusive, connect, Runtime.ActiveBinding, effectiveCallDomain, cancellation)
        {
            AllowWritable = allowWritable,
        };
        BrowserRouteAcquireResult acquired = Runtime.RouteProvider.TryAcquire(request);
        if (!acquired.Succeeded || acquired.Lease is null)
        {
            PortableServiceFailure fail = acquired.Failure ??
                PortableDaoErrorBridge.MakeDaoFailure(3024, WorkspaceErrorSource, PortableDaoErrorBridge.FileNotFound(name));
            ErrorBridge.RecordFailure(fail, WorkspaceErrorSource);
            return PortableServiceResult.Fail<PortableDaoDatabase>(fail);
        }

        BrowserOpenRouteLease lease = acquired.Lease;
        if (!readOnly && lease.CacheSession.File.Session.EffectiveRights == BrowserAccessRights.ReadOnly)
        {
            lease.Dispose();
            PortableServiceFailure roFail = PortableDaoErrorBridge.MakeDaoFailure(3027, WorkspaceErrorSource, PortableDaoErrorBridge.ReadOnlyObject);
            ErrorBridge.RecordFailure(roFail, WorkspaceErrorSource);
            return PortableServiceResult.Fail<PortableDaoDatabase>(roFail);
        }
        IBrowserReaderAdmissionLease? extraAdmissionLease = null;
        bool exclusiveRouteRegistered = false;
        bool cooperatingRouteRegistered = false;
        FileSessionRouteBinding routeBinding = new(
            lease.CanonicalFileKey,
            lease.RouteKind,
            Runtime.ActiveBinding.HostBinding,
            Runtime.ActiveBinding.ProgramGeneration);

        try
        {
            // Single admission-lease ownership: writable opens NEVER share cooperating multi-reader admission
            // (WASM-IDENTITY / WASM-OPEN); they always take exclusive FileRoutes + exclusive Web Lock admission.
            bool usesCooperatingAdmission = readOnly && !exclusive && (lease.ReaderAdmission is not null || Runtime.ReaderAdmissionPolicy is not null);
            if (usesCooperatingAdmission)
            {
                // Enforce II-14 §4 single-route-kind agreement across cooperating readers AND mutual exclusion with exclusive opens via FileRoutes.
                ExecutionPolicyValidationResult coopKind = Runtime.TryAcquireCooperatingRouteKind(routeBinding);
                if (!coopKind.IsAdmitted)
                {
                    lease.Dispose();
                    return PortableServiceResult.Fail<PortableDaoDatabase>(new PortableServiceFailure(
                        PortableHResults.E_FAIL,
                        coopKind.RefusalCode ?? "FileRoute.CompetingRouteKindMismatch",
                        coopKind.Detail,
                        Source: WorkspaceErrorSource));
                }
                cooperatingRouteRegistered = true;

                if (lease.ReaderAdmission is null && Runtime.ReaderAdmissionPolicy is { } admissionPolicy)
                {
                    BrowserReaderAdmissionResult adm = admissionPolicy is IBrowserExclusiveAdmissionPolicy taggedPolicy
                        ? taggedPolicy.TryAcquireReader(lease.CanonicalFileKey, request, lease.CacheSession, lease.SnapshotGenerationTag)
                        : admissionPolicy.TryAcquireReader(lease.CanonicalFileKey, request, lease.CacheSession);
                    if (!adm.IsAdmitted)
                    {
                        Runtime.ReleaseCooperatingRouteKind(lease.CanonicalFileKey, lease.RouteKind);
                        cooperatingRouteRegistered = false;
                        lease.Dispose();
                        PortableServiceFailure admFail = adm.Failure ??
                            PortableDaoErrorBridge.MakeRefusal("BrowserReaderAdmission.Refused", $"Reader admission refused for '{name}'.", WorkspaceErrorSource);
                        ErrorBridge.RecordFailure(admFail, WorkspaceErrorSource);
                        return PortableServiceResult.Fail<PortableDaoDatabase>(admFail);
                    }
                    extraAdmissionLease = adm.Lease;
                }
            }
            else
            {
                ExecutionPolicyValidationResult routeRes = Runtime.FileRoutes.TryAcquireRoute(routeBinding);
                if (!routeRes.IsAdmitted)
                {
                    lease.Dispose();
                    return PortableServiceResult.Fail<PortableDaoDatabase>(new PortableServiceFailure(
                        PortableHResults.E_FAIL,
                        routeRes.RefusalCode ?? "FileRoute.CompetingRouteActive",
                        routeRes.Detail,
                        Source: WorkspaceErrorSource));
                }
                exclusiveRouteRegistered = true;

                // W-10/browser-readers-only (mdjx): when an IBrowserExclusiveAdmissionPolicy is attached,
                // exclusive opens also acquire an Exclusive cooperating Web Lock so cooperating readers and
                // host writers across contexts mutually exclude each other (II-14 §9, T-PLAT-18).
                if (lease.ReaderAdmission is null && Runtime.ReaderAdmissionPolicy is IBrowserExclusiveAdmissionPolicy exclusivePolicy)
                {
                    BrowserReaderAdmissionResult adm = exclusivePolicy.TryAcquireExclusive(
                        lease.CanonicalFileKey,
                        request,
                        lease.CacheSession,
                        lease.SnapshotGenerationTag);
                    if (!adm.IsAdmitted)
                    {
                        Runtime.FileRoutes.ReleaseRoute(
                            routeBinding.CanonicalFileKey,
                            routeBinding.RouteKind,
                            routeBinding.HostBinding,
                            routeBinding.ProgramGeneration);
                        exclusiveRouteRegistered = false;
                        lease.Dispose();
                        PortableServiceFailure admFail = adm.Failure ??
                            PortableDaoErrorBridge.MakeRefusal("BrowserReaderAdmission.ExclusiveRefused", $"Exclusive admission refused for '{name}'.", WorkspaceErrorSource);
                        ErrorBridge.RecordFailure(admFail, WorkspaceErrorSource);
                        return PortableServiceResult.Fail<PortableDaoDatabase>(admFail);
                    }
                    extraAdmissionLease = adm.Lease;
                }
            }

            BrowserReaderDomainOptions domainOptions = lease.OpenOptions?.DomainOptions ??
                BrowserReaderDomainOptions.ForSession(
                    lease.CacheSession,
                    activeBinding: Runtime.ActiveBinding,
                    participantContext: Runtime.RuntimeDomain);

            BrowserDatabaseOpenOptions openOptions = (lease.OpenOptions ?? new BrowserDatabaseOpenOptions()) with
            {
                DomainOptions = domainOptions,
                OwnsCacheSession = false,
            };

            BrowserDatabaseOpenResult openResult = BrowserDatabaseReader.TryOpen(lease.CacheSession, openOptions);
            if (!openResult.Succeeded || openResult.Reader is null)
            {
                SupervisorFailureRecord? midOpenBrokerLoss =
                    (lease.ReaderAdmission ?? extraAdmissionLease) is IBrowserCooperatingReaderLease coopMidLoss
                        ? coopMidLoss.BrokerLossFailure
                        : lease.LifecycleSupervisor?.FailureRecord;

                if (exclusiveRouteRegistered)
                {
                    Runtime.FileRoutes.ReleaseRoute(
                        routeBinding.CanonicalFileKey,
                        routeBinding.RouteKind,
                        routeBinding.HostBinding,
                        routeBinding.ProgramGeneration);
                }
                if (cooperatingRouteRegistered)
                {
                    Runtime.ReleaseCooperatingRouteKind(lease.CanonicalFileKey, lease.RouteKind);
                }
                extraAdmissionLease?.Dispose();
                lease.Dispose();

                // II-14 §8: if broker loss raced with TryOpen, report the named broker-loss failure without inventing DAO 3420.
                if (midOpenBrokerLoss is not null)
                {
                    string lossCode = midOpenBrokerLoss.SelectedExit == BrowserFailureExitKind.ReturnError
                        ? "BrowserRead.BrokerLossReturnError"
                        : "BrowserRead.BrokerCohortAbandoned";
                    return PortableServiceResult.Fail<PortableDaoDatabase>(new PortableServiceFailure(
                        PortableHResults.E_FAIL,
                        lossCode,
                        midOpenBrokerLoss.Detail,
                        Source: WorkspaceErrorSource));
                }

                PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(openResult.Failure!, WorkspaceErrorSource);
                ErrorBridge.RecordFailure(mapped, WorkspaceErrorSource);
                return PortableServiceResult.Fail<PortableDaoDatabase>(mapped);
            }

            IBrowserDatabaseQueryWriteSession? queryWriteSession = null;
            if (Runtime.QueryWriteSeam is { } qwSeam && _workspaceSession is { } wsSession && (qwSeam.SupportsSqlQueries || !readOnly))
            {
                PortableServiceResult<IBrowserDatabaseQueryWriteSession> attachRes = qwSeam.AttachDatabaseSession(
                    wsSession,
                    openResult.Reader,
                    lease,
                    readOnly);
                if (!attachRes.Succeeded || attachRes.Value is null)
                {
                    openResult.Reader.Dispose();
                    if (exclusiveRouteRegistered)
                    {
                        Runtime.FileRoutes.ReleaseRoute(
                            routeBinding.CanonicalFileKey,
                            routeBinding.RouteKind,
                            routeBinding.HostBinding,
                            routeBinding.ProgramGeneration);
                    }
                    if (cooperatingRouteRegistered)
                    {
                        Runtime.ReleaseCooperatingRouteKind(lease.CanonicalFileKey, lease.RouteKind);
                    }
                    extraAdmissionLease?.Dispose();
                    lease.Dispose();
                    PortableServiceFailure attachFail = attachRes.Failure ??
                        PortableDaoErrorBridge.MakeRefusal("BrowserQueryWrite.AttachFailed", "Failed to attach query/write session.", WorkspaceErrorSource);
                    ErrorBridge.RecordFailure(attachFail, WorkspaceErrorSource);
                    return PortableServiceResult.Fail<PortableDaoDatabase>(attachFail);
                }
                queryWriteSession = attachRes.Value;
            }

            PortableDaoDatabase db = new(
                this,
                name,
                openResult.Reader,
                lease,
                exclusiveRouteRegistered ? routeBinding : null,
                cooperatingRouteRegistered,
                extraAdmissionLease,
                queryWriteSession);

            // Track under _gate only while live so a concurrent Close/FaultFromBrokerLoss cannot leave db orphaned.
            bool tracked = false;
            PortableServiceFailure? racedFault = null;
            lock (_gate)
            {
                racedFault = db.CreateBrokerLossFailure(WorkspaceErrorSource);
                if (racedFault is null && !db.IsClosed)
                {
                    _openDatabases.Add(db);
                    tracked = true;
                }
            }

            if (!tracked)
            {
                db.Release();
                return PortableServiceResult.Fail<PortableDaoDatabase>(
                    racedFault ?? PortableDaoErrorBridge.MakeDaoFailure(3420, WorkspaceErrorSource, PortableDaoErrorBridge.ObjectInvalid));
            }

            return PortableServiceResult.Ok<PortableDaoDatabase>(db);
        }
        catch
        {
            if (exclusiveRouteRegistered)
            {
                Runtime.FileRoutes.ReleaseRoute(
                    routeBinding.CanonicalFileKey,
                    routeBinding.RouteKind,
                    routeBinding.HostBinding,
                    routeBinding.ProgramGeneration);
            }
            if (cooperatingRouteRegistered)
            {
                Runtime.ReleaseCooperatingRouteKind(lease.CanonicalFileKey, lease.RouteKind);
            }
            extraAdmissionLease?.Dispose();
            lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a brand-new Access database (ACCDB or Jet 4 MDB) in browser storage through
    /// <see cref="IBrowserQueryWriteSeam.CreateDatabase"/> (<c>W-08/browser-query-write</c>, <c>WASM-CREATE</c>,
    /// <c>II-14 §5.1</c>, <c>T-PLAT-65</c>) and returns the opened writable <see cref="PortableDaoDatabase"/>.
    /// </summary>
    public PortableServiceResult<PortableDaoDatabase> CreateDatabase(
        string name,
        string locale,
        int? option = null,
        CallDomainId? callDomain = null,
        Func<ulong>? creationDateBitsProvider = null,
        CancellationToken cancellation = default)
    {
        if (Runtime.QueryWriteSeam is not { SupportsCreateDatabase: true } seam || _workspaceSession is null)
        {
            return PortableServiceResult.Fail<PortableDaoDatabase>(
                PortableDaoErrorBridge.MakeRefusal(
                    "NotImplemented.BrowserCreateDatabase",
                    "DBEngine.CreateDatabase requires W-08/browser-query-write + W-07/new-database-image (WASM-CREATE).",
                    WorkspaceErrorSource));
        }

        CallDomainId effectiveCallDomain = callDomain is { IsValid: true } cd ? cd : Runtime.RuntimeDomain.CallDomain;
        BrowserCreateDatabaseRequest createReq = new(
            name,
            locale,
            option,
            Runtime.ActiveBinding,
            effectiveCallDomain,
            creationDateBitsProvider,
            cancellation);

        BrowserCreateDatabaseResult created = seam.CreateDatabase(_workspaceSession, createReq, Runtime.RouteProvider);
        LastCreationAttempt = created.CreationAttempt;
        if (!created.Succeeded || created.Lease is null)
        {
            PortableServiceFailure fail = created.Failure ??
                PortableDaoErrorBridge.MakeDaoFailure(3001, WorkspaceErrorSource, PortableDaoErrorBridge.InvalidArgument);
            ErrorBridge.RecordFailure(fail, WorkspaceErrorSource);
            return PortableServiceResult.Fail<PortableDaoDatabase>(fail);
        }

        BrowserOpenRouteLease lease = created.Lease;
        FileSessionRouteBinding routeBinding = new(
            lease.CanonicalFileKey,
            lease.RouteKind,
            Runtime.ActiveBinding.HostBinding,
            Runtime.ActiveBinding.ProgramGeneration);
        bool exclusiveRouteRegistered = false;
        IBrowserReaderAdmissionLease? extraAdmissionLease = null;

        try
        {
            ExecutionPolicyValidationResult routeRes = Runtime.FileRoutes.TryAcquireRoute(routeBinding);
            if (!routeRes.IsAdmitted)
            {
                created.CreationAttempt?.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, $"Post-create route registration refused: {routeRes.Detail}");
                lease.Dispose();
                return PortableServiceResult.Fail<PortableDaoDatabase>(new PortableServiceFailure(
                    PortableHResults.E_FAIL,
                    routeRes.RefusalCode ?? "FileRoute.CompetingRouteActive",
                    routeRes.Detail,
                    Source: WorkspaceErrorSource));
            }
            exclusiveRouteRegistered = true;

            if (lease.ReaderAdmission is null && Runtime.ReaderAdmissionPolicy is IBrowserExclusiveAdmissionPolicy exclusivePolicy)
            {
                BrowserOpenRouteRequest openReq = new(name, ReadOnly: false, Exclusive: true, string.Empty, Runtime.ActiveBinding, effectiveCallDomain, cancellation)
                {
                    AllowWritable = true,
                };
                BrowserReaderAdmissionResult adm = exclusivePolicy.TryAcquireExclusive(
                    lease.CanonicalFileKey,
                    openReq,
                    lease.CacheSession,
                    lease.SnapshotGenerationTag);
                if (!adm.IsAdmitted)
                {
                    created.CreationAttempt?.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, $"Post-create exclusive admission refused for '{name}'.");
                    Runtime.FileRoutes.ReleaseRoute(routeBinding.CanonicalFileKey, routeBinding.RouteKind, routeBinding.HostBinding, routeBinding.ProgramGeneration);
                    exclusiveRouteRegistered = false;
                    lease.Dispose();
                    PortableServiceFailure admFail = adm.Failure ??
                        PortableDaoErrorBridge.MakeRefusal("BrowserReaderAdmission.ExclusiveRefused", $"Exclusive admission refused for created database '{name}'.", WorkspaceErrorSource);
                    ErrorBridge.RecordFailure(admFail, WorkspaceErrorSource);
                    return PortableServiceResult.Fail<PortableDaoDatabase>(admFail);
                }
                extraAdmissionLease = adm.Lease;
            }

            BrowserReaderDomainOptions domainOptions = lease.OpenOptions?.DomainOptions ??
                BrowserReaderDomainOptions.ForSession(
                    lease.CacheSession,
                    activeBinding: Runtime.ActiveBinding,
                    participantContext: Runtime.RuntimeDomain);

            BrowserDatabaseOpenOptions openOptions = (lease.OpenOptions ?? new BrowserDatabaseOpenOptions()) with
            {
                DomainOptions = domainOptions,
                OwnsCacheSession = false,
            };

            BrowserDatabaseOpenResult openResult = BrowserDatabaseReader.TryOpen(lease.CacheSession, openOptions);
            if (!openResult.Succeeded || openResult.Reader is null)
            {
                created.CreationAttempt?.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, $"Post-create open failed for '{name}': {openResult.Failure?.Detail}");
                if (exclusiveRouteRegistered)
                {
                    Runtime.FileRoutes.ReleaseRoute(routeBinding.CanonicalFileKey, routeBinding.RouteKind, routeBinding.HostBinding, routeBinding.ProgramGeneration);
                }
                extraAdmissionLease?.Dispose();
                lease.Dispose();
                PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(openResult.Failure!, WorkspaceErrorSource);
                ErrorBridge.RecordFailure(mapped, WorkspaceErrorSource);
                return PortableServiceResult.Fail<PortableDaoDatabase>(mapped);
            }

            PortableServiceResult<IBrowserDatabaseQueryWriteSession> attachRes = seam.AttachDatabaseSession(
                _workspaceSession,
                openResult.Reader,
                lease,
                readOnly: false);
            if (!attachRes.Succeeded || attachRes.Value is null)
            {
                created.CreationAttempt?.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, $"Post-create session attach failed for '{name}': {attachRes.Failure?.Message}");
                openResult.Reader.Dispose();
                if (exclusiveRouteRegistered)
                {
                    Runtime.FileRoutes.ReleaseRoute(routeBinding.CanonicalFileKey, routeBinding.RouteKind, routeBinding.HostBinding, routeBinding.ProgramGeneration);
                }
                extraAdmissionLease?.Dispose();
                lease.Dispose();
                PortableServiceFailure attachFail = attachRes.Failure ??
                    PortableDaoErrorBridge.MakeRefusal("BrowserQueryWrite.AttachFailed", "Failed to attach query/write session to created database.", WorkspaceErrorSource);
                ErrorBridge.RecordFailure(attachFail, WorkspaceErrorSource);
                return PortableServiceResult.Fail<PortableDaoDatabase>(attachFail);
            }

            PortableDaoDatabase db = new(
                this,
                name,
                openResult.Reader,
                lease,
                routeBinding,
                cooperatingRouteRegistered: false,
                extraAdmissionLease,
                attachRes.Value);

            bool tracked = false;
            PortableServiceFailure? racedFault = null;
            lock (_gate)
            {
                racedFault = db.CreateBrokerLossFailure(WorkspaceErrorSource);
                if (racedFault is null && !db.IsClosed)
                {
                    _openDatabases.Add(db);
                    tracked = true;
                }
            }

            if (!tracked)
            {
                created.CreationAttempt?.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, $"Post-create database tracking lost for '{name}'.");
                db.Release();
                return PortableServiceResult.Fail<PortableDaoDatabase>(
                    racedFault ?? PortableDaoErrorBridge.MakeDaoFailure(3420, WorkspaceErrorSource, PortableDaoErrorBridge.ObjectInvalid));
            }

            return PortableServiceResult.Ok<PortableDaoDatabase>(db);
        }
        catch
        {
            created.CreationAttempt?.RecordFailure(CreationFailurePoint.CompleteFileAcceptedReplyLost, $"Unexpected exception after CreateDatabase acceptance for '{name}'.");
            if (exclusiveRouteRegistered)
            {
                Runtime.FileRoutes.ReleaseRoute(routeBinding.CanonicalFileKey, routeBinding.RouteKind, routeBinding.HostBinding, routeBinding.ProgramGeneration);
            }
            extraAdmissionLease?.Dispose();
            lease.Dispose();
            throw;
        }
    }

    internal void CloseAllDatabases()
    {
        PortableDaoDatabase[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _openDatabases];
            _openDatabases.Clear();
        }
        foreach (PortableDaoDatabase db in snapshot)
        {
            db.Close();
        }
    }

    internal void UntrackDatabase(PortableDaoDatabase db)
    {
        lock (_gate)
        {
            _openDatabases.Remove(db);
        }
    }

    internal PortableDaoErrors GetOrCreateErrors()
    {
        lock (_gate)
        {
            if (_errorsCache is { RefCount: > 0 } existing)
            {
                existing.AddRef();
                return existing;
            }
            PortableDaoErrors created = new(this);
            _errorsCache = created;
            return created;
        }
    }

    internal void ClearErrorsCache(PortableDaoErrors errors)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_errorsCache, errors))
            {
                _errorsCache = null;
            }
        }
    }

    protected override void OnFinalReleaseCore()
    {
        // Note: every live child Database/Errors/Error holds AddRef() on DBEngine, so when DBEngine reaches RefCount==0
        // no caller holds any child Database or Error object.
        CloseAllDatabases();
        _workspaceSession?.Dispose();
        Runtime.UntrackEngine(this);
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdDbEngineVersion:
                return OkValue(OwnedVariant.FromText(AceEngineVersion));

            case PortableDaoTypeCatalog.DispIdDbEngineErrors:
                return OkHandle(GetOrCreateErrors().Handle);

            case PortableDaoTypeCatalog.DispIdDbEngineOpenDatabase:
            {
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string dbName))
                {
                    return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument, WorkspaceErrorSource);
                }

                bool exclusive = false;
                if (!frame.Arguments[1].WasOmitted && !PortableNativeValueCodec.IsMissingParam(frame.Arguments[1].Value))
                {
                    if (!PortableNativeValueCodec.TryReadBoolean(frame.Arguments[1].Value, out exclusive))
                    {
                        return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument, WorkspaceErrorSource);
                    }
                }

                // ACE defaults omitted ReadOnly to False (writable; R-ORACLE-1 OR-WIRE, DbEngine.cs:1670).
                // Never silently coerce an omitted ReadOnly to true on IDispatch; require ReadOnly=true explicitly
                // until W-08/browser-query-write implements browser writes.
                bool readOnly = false;
                if (!frame.Arguments[2].WasOmitted && !PortableNativeValueCodec.IsMissingParam(frame.Arguments[2].Value))
                {
                    if (!PortableNativeValueCodec.TryReadBoolean(frame.Arguments[2].Value, out readOnly))
                    {
                        return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument, WorkspaceErrorSource);
                    }
                }

                string connect = string.Empty;
                if (!frame.Arguments[3].WasOmitted && !PortableNativeValueCodec.IsMissingParam(frame.Arguments[3].Value))
                {
                    if (!PortableNativeValueCodec.TryReadString(frame.Arguments[3].Value, out connect))
                    {
                        return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument, WorkspaceErrorSource);
                    }
                }

                PortableServiceResult<PortableDaoDatabase> opened = OpenDatabase(dbName, exclusive, readOnly, connect, frame.CalleeDomain.CallDomain);
                return opened.Succeeded && opened.Value is not null
                    ? OkHandle(opened.Value.Handle)
                    : PortableServiceResult.Fail<OwnedVariant?>(opened.Failure!);
            }

            case PortableDaoTypeCatalog.DispIdDbEngineCreateDatabase:
            {
                if (Runtime.QueryWriteSeam is not { SupportsCreateDatabase: true })
                {
                    return FailRefusal(
                        "NotImplemented.BrowserCreateDatabase",
                        "DBEngine.CreateDatabase requires W-08/browser-query-write + W-07/new-database-image (WASM-CREATE).",
                        WorkspaceErrorSource);
                }

                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string dbName))
                {
                    return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument, WorkspaceErrorSource);
                }
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[1].Value, out string locale))
                {
                    return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument, WorkspaceErrorSource);
                }
                int? option = null;
                if (frame.Arguments.Count > 2 &&
                    !frame.Arguments[2].WasOmitted &&
                    !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[2].Value))
                {
                    // r-wire/opt-createdatabase (o3): VT_NULL Option raises DAO 3421 ("Data type conversion error.").
                    if (frame.Arguments[2].Value is { Type: VarType.Null })
                    {
                        return FailDao(ErrorBridge, 3421, "Data type conversion error.", WorkspaceErrorSource);
                    }
                    if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[2].Value, out int parsedOpt))
                    {
                        return FailRefusal("NotModelled.CreateOption", "CreateDatabase Option must be an integer constant.", WorkspaceErrorSource);
                    }
                    option = parsedOpt;
                }

                PortableServiceResult<PortableDaoDatabase> created = CreateDatabase(dbName, locale, option, frame.CalleeDomain.CallDomain);
                return created.Succeeded && created.Value is not null
                    ? OkHandle(created.Value.Handle)
                    : PortableServiceResult.Fail<OwnedVariant?>(created.Failure!);
            }

            case PortableDaoTypeCatalog.DispIdDbEngineCompactDatabase:
                return FailRefusal(
                    "NotModelled.BrowserCompactDatabase",
                    "DBEngine.CompactDatabase is not modelled in W-08/portable-caller direct-read slice.");

            default:
                return FailRefusal("NotImplemented.DbEngineMember", $"DBEngine.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>
/// Browser portable <c>DAO.Database</c> wrapping <see cref="BrowserDatabaseReader"/> (<c>W-04/browser-reader-cursor</c>)
/// for read-only catalog inspection (<c>TableDefs</c>, <c>TableDef</c>, <c>Fields</c>, <c>Indexes</c>) and
/// <c>OpenRecordset</c> (<c>WASM-DIRECT</c>, <c>T-PLAT-04</c>, <c>T-INT-59</c>).
/// Holds an owning reference on <see cref="Engine"/> so releasing <c>DBEngine</c> never closes live databases.
/// </summary>
public sealed class PortableDaoDatabase : PortableDaoObjectBase
{
    private const int HiddenFromTableDefs = 0x0003_0000;
    internal const int SystemObjectFlag = unchecked((int)0x8000_0000);
    internal const int MaskedTableDefFlags = 0x0004_0000 | 0x0000_0008; // TableDefs.cs:432, 441.

    private readonly Lock _gate = new();
    private readonly List<PortableDaoRecordset> _openRecordsets = [];
    private readonly Dictionary<string, TableDefinition> _decodedTableDefs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PropertyBlob?> _decodedPropertyBlobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly BrowserOpenRouteLease _routeLease;
    private readonly FileSessionRouteBinding? _exclusiveRouteBinding;
    private readonly bool _cooperatingRouteRegistered;
    private readonly IBrowserReaderAdmissionLease? _extraAdmissionLease;
    private readonly IBrowserDatabaseQueryWriteSession? _queryWriteSession;
    private IDisposable? _brokerLossSubscription;
    private SupervisorFailureRecord? _brokerLossFailure;
    private PortableDaoTableDefs? _tableDefsCache; // Non-owning cache: PortableDaoTableDefs holds AddRef on this Database.
    private int _recordsAffected;
    private int _lastDmlRecordsAffected;
    private int _closed;

    internal PortableDaoDatabase(
        PortableDaoDbEngine engine,
        string name,
        BrowserDatabaseReader reader,
        BrowserOpenRouteLease routeLease,
        FileSessionRouteBinding? exclusiveRouteBinding,
        bool cooperatingRouteRegistered,
        IBrowserReaderAdmissionLease? extraAdmissionLease,
        IBrowserDatabaseQueryWriteSession? queryWriteSession = null)
        : base(engine.Runtime, PortableDaoTypeCatalog.IidDatabase, [PortableDaoTypeCatalog.IidDao], "DAO.Database")
    {
        Engine = engine;
        Name = name;
        Reader = reader;
        _routeLease = routeLease;
        _exclusiveRouteBinding = exclusiveRouteBinding;
        _cooperatingRouteRegistered = cooperatingRouteRegistered;
        _extraAdmissionLease = extraAdmissionLease;
        _queryWriteSession = queryWriteSession;
        engine.AddRef();

        if (ActiveAdmissionLease is IBrowserCooperatingReaderLease coopLease)
        {
            _brokerLossSubscription = coopLease.RegisterBrokerLossCallback(FaultFromBrokerLoss);
        }
        else if (routeLease.LifecycleSupervisor is { } supervisor)
        {
            _brokerLossSubscription = supervisor.RegisterFailureObserver(FaultFromBrokerLoss);
        }
    }

    public PortableDaoDbEngine Engine { get; }
    public string Name { get; }
    public BrowserDatabaseReader Reader { get; }
    public IBrowserDatabaseQueryWriteSession? QueryWriteSession => _queryWriteSession;
    public bool IsWritable => _queryWriteSession is { IsWritable: true };
    public int RecordsAffected => Volatile.Read(ref _recordsAffected);
    public IBrowserReaderAdmissionLease? ActiveAdmissionLease => _routeLease.ReaderAdmission ?? _extraAdmissionLease;
    public bool IsFaulted => Volatile.Read(ref _brokerLossFailure) is not null || Reader.IsFaulted || (_queryWriteSession?.IsFaulted ?? false);
    public SupervisorFailureRecord? BrokerLossFailure => Volatile.Read(ref _brokerLossFailure) ?? Reader.BrokerLossFailure;
    public bool IsClosed => Volatile.Read(ref _closed) != 0 || Reader.IsClosed;

    internal PortableServiceFailure? CreateBrokerLossFailure(string source)
    {
        SupervisorFailureRecord? record = BrokerLossFailure;
        if (record is null)
        {
            return null;
        }
        string code = record.SelectedExit == BrowserFailureExitKind.ReturnError
            ? "BrowserRead.BrokerLossReturnError"
            : "BrowserRead.BrokerCohortAbandoned";
        return new PortableServiceFailure(
            PortableHResults.E_FAIL,
            code,
            record.Detail,
            Source: source);
    }

    public int OpenRecordsetCount
    {
        get
        {
            lock (_gate)
            {
                return _openRecordsets.Count;
            }
        }
    }

    /// <summary>Visible local tables matching ACE <c>Database.TableDefs</c> (excluding <c>MSysComplexType_*</c>).</summary>
    public IReadOnlyList<CatalogEntry> VisibleTableEntries()
    {
        IEnumerable<CatalogEntry> source = _queryWriteSession is not null
            ? _queryWriteSession.CurrentCatalog.LocalTables(Reader.Descriptor)
            : Reader.Catalog.LocalTables;
        List<CatalogEntry> result = [];
        foreach (CatalogEntry entry in source)
        {
            if ((entry.Flags & HiddenFromTableDefs) == HiddenFromTableDefs)
            {
                continue;
            }
            result.Add(entry);
        }
        return result;
    }

    internal void InvalidateSchemaCaches()
    {
        lock (_gate)
        {
            _decodedTableDefs.Clear();
            _decodedPropertyBlobs.Clear();
        }
        _queryWriteSession?.RefreshCatalog();
    }

    internal bool TryGetOrDecodeTableDef(CatalogEntry entry, out TableDefinition? table, out BrowserReaderFailure? failure)
    {
        lock (_gate)
        {
            if (_decodedTableDefs.TryGetValue(entry.Name, out TableDefinition? cached))
            {
                table = cached;
                failure = null;
                return true;
            }
        }

        if (_queryWriteSession is not null)
        {
            if (!_queryWriteSession.TryDecodeTableDefinition(entry, out TableDefinition? qwDecoded, out PortableServiceFailure? qwFail) || qwDecoded is null)
            {
                table = null;
                failure = new BrowserReaderFailure(
                    BrowserReaderFailureKind.FormatMalformed,
                    qwFail?.Code ?? "BrowserCatalog.TableDefDecodeFailed",
                    qwFail?.Message ?? $"Failed to decode table '{entry.Name}'.");
                return false;
            }
            lock (_gate)
            {
                _decodedTableDefs[entry.Name] = qwDecoded;
            }
            table = qwDecoded;
            failure = null;
            return true;
        }

        if (!Reader.Catalog.TryDecodeTableDefinition(entry, out TableDefinition? decoded, out failure) || decoded is null)
        {
            table = null;
            return false;
        }

        lock (_gate)
        {
            _decodedTableDefs[entry.Name] = decoded;
        }
        table = decoded;
        return true;
    }

    /// <summary>Lazily decodes and caches the MR2 <see cref="PropertyBlob"/> for <paramref name="entry"/> (<c>CAT-P</c>, <c>T-PLAT-04</c>).</summary>
    internal PropertyBlob? GetOrDecodePropertyBlob(CatalogEntry entry)
    {
        lock (_gate)
        {
            if (_decodedPropertyBlobs.TryGetValue(entry.Name, out PropertyBlob? cached))
            {
                return cached;
            }
        }

        PropertyBlob? blob = null;
        if (_queryWriteSession is not null)
        {
            blob = _queryWriteSession.TryReadPropertyBlob(entry);
        }
        else if (Reader.Catalog.TryReadPropertyBlob(entry, out PropertyBlob? parsed, out _))
        {
            blob = parsed;
        }

        lock (_gate)
        {
            _decodedPropertyBlobs[entry.Name] = blob;
        }
        return blob;
    }

    internal PropertyBlob? GetOrDecodePropertyBlob(string tableName)
    {
        CatalogEntry? entry = _queryWriteSession is not null
            ? _queryWriteSession.CurrentCatalog.LocalTables(Reader.Descriptor).FirstOrDefault(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase))
            : Reader.Catalog.FindLocalTable(tableName, ignoreCase: true);
        return entry is null ? null : GetOrDecodePropertyBlob(entry);
    }

    internal PortableDaoTableDefs GetOrCreateTableDefs()
    {
        lock (_gate)
        {
            if (_tableDefsCache is { RefCount: > 0 } existing)
            {
                existing.AddRef();
                return existing;
            }
            PortableDaoTableDefs created = new(this);
            _tableDefsCache = created;
            return created;
        }
    }

    internal void ClearTableDefsCache(PortableDaoTableDefs tableDefs)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_tableDefsCache, tableDefs))
            {
                _tableDefsCache = null;
            }
        }
    }

    /// <summary>
    /// Opens a <see cref="PortableDaoRecordset"/> over <paramref name="tableName"/> (local table, saved QueryDef, or
    /// SQL SELECT statement when <see cref="QueryWriteSession"/> is attached).
    /// </summary>
    public PortableServiceResult<PortableDaoRecordset> OpenRecordset(
        string tableName,
        short recordsetType = PortableDaoTypeCatalog.DbOpenTable,
        bool typeOmitted = false,
        bool fromTableDef = false,
        bool readOnlyOption = false,
        CancellationToken cancellation = default)
    {
        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<PortableDaoRecordset>(brokerFault);
        }

        if (IsClosed)
        {
            PortableServiceFailure closedFail = PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid);
            Engine.ErrorBridge.RecordFailure(closedFail, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(closedFail);
        }

        if (string.IsNullOrWhiteSpace(tableName))
        {
            PortableServiceFailure badArg = PortableDaoErrorBridge.MakeDaoFailure(3001, DaoSourceName, PortableDaoErrorBridge.InvalidArgument);
            Engine.ErrorBridge.RecordFailure(badArg, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(badArg);
        }

        CatalogEntry? entry = _queryWriteSession is not null
            ? _queryWriteSession.CurrentCatalog.LocalTables(Reader.Descriptor).FirstOrDefault(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase))
            : Reader.Catalog.FindLocalTable(tableName, ignoreCase: true);

        if (_queryWriteSession is { } qw)
        {
            bool explicitTableType = !typeOmitted && recordsetType == PortableDaoTypeCatalog.DbOpenTable;
            bool isSqlOrQuery = entry is null && (qw.IsSavedQuery(tableName) || (!explicitTableType && LooksLikeSqlStatement(tableName)));
            bool useWritableOrOverlayTable = entry is not null && (IsWritable || Engine.TransactionDepth > 0);

            if (isSqlOrQuery || useWritableOrOverlayTable)
            {
                PortableServiceResult<IBrowserQueryWriteCursor> openRes = qw.OpenRecordset(
                    tableName,
                    recordsetType,
                    typeOmitted,
                    readOnlyOption,
                    cancellation);
                if (!openRes.Succeeded || openRes.Value is null)
                {
                    PortableServiceFailure openFail = openRes.Failure ??
                        PortableDaoErrorBridge.MakeDaoFailure(3078, DaoSourceName, PortableDaoErrorBridge.NoInputTable(tableName));
                    Engine.ErrorBridge.RecordFailure(openFail, DaoSourceName);
                    return PortableServiceResult.Fail<PortableDaoRecordset>(openFail);
                }

                PortableDaoRecordset qwRs = new(this, openRes.Value);
                return TrackOpenedRecordset(qwRs);
            }
        }

        if (entry is null)
        {
            bool explicitTableType = !typeOmitted && recordsetType == PortableDaoTypeCatalog.DbOpenTable;
            if (IsSavedQuery(tableName) || (!explicitTableType && LooksLikeSqlStatement(tableName)))
            {
                return PortableServiceResult.Fail<PortableDaoRecordset>(
                    PortableDaoErrorBridge.MakeRefusal(
                        "NotModelled.BrowserQueryOrWrite",
                        $"Opening a SQL query or saved QueryDef ('{tableName}') is not modelled in W-08/browser-dynamic-path; browser query execution belongs to W-08/browser-query-write.",
                        DaoSourceName));
            }

            // Explicit Table-type (1) reports 3011 (r-oracle-1/failed-call-t1); omitted Type or non-table-type reports 3078 (r-dao-1-err-1/err-bind-types call 35).
            PortableServiceFailure notFound = explicitTableType
                ? PortableDaoErrorBridge.MakeDaoFailure(3011, DaoSourceName, PortableDaoErrorBridge.ObjectNotFound(tableName))
                : PortableDaoErrorBridge.MakeDaoFailure(3078, DaoSourceName, PortableDaoErrorBridge.NoInputTable(tableName));
            Engine.ErrorBridge.RecordFailure(notFound, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(notFound);
        }

        if ((entry.Flags & SystemObjectFlag) != 0)
        {
            // Default Admin cannot read system tables (Database.cs:1482-1491; r-cat-1/msys-queries, r-fmt-1/read-accdb-*).
            PortableServiceFailure sysFail = PortableDaoErrorBridge.MakeDaoFailure(
                3112,
                DaoSourceName,
                PortableDaoErrorBridge.NoReadPermission(entry.Name));
            Engine.ErrorBridge.RecordFailure(sysFail, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(sysFail);
        }

        if (!TryGetOrDecodeTableDef(entry, out TableDefinition? tableDef, out BrowserReaderFailure? defFail) || tableDef is null)
        {
            PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(defFail!, DaoSourceName);
            Engine.ErrorBridge.RecordFailure(mapped, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(mapped);
        }

        _ = fromTableDef;
        return OpenRecordsetForTable(entry, tableDef, recordsetType);
    }

    /// <summary>Executes a SQL DML or DDL statement over this browser database (<c>W-08/browser-query-write</c>).</summary>
    public BrowserSqlExecuteResult Execute(string sql, int options = 0, CancellationToken cancellation = default)
    {
        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return new BrowserSqlExecuteResult(false, 0, false, brokerFault);
        }

        if (IsClosed)
        {
            PortableServiceFailure closedFail = PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid);
            Engine.ErrorBridge.RecordFailure(closedFail, DaoSourceName);
            return new BrowserSqlExecuteResult(false, 0, false, closedFail);
        }

        if (_queryWriteSession is null)
        {
            return new BrowserSqlExecuteResult(
                false,
                0,
                false,
                PortableDaoErrorBridge.MakeRefusal(
                    "NotImplemented.BrowserSqlExecute",
                    "Database.Execute requires W-08/browser-query-write.",
                    DaoSourceName));
        }

        BrowserSqlExecuteResult res = _queryWriteSession.ExecuteSql(sql, options, cancellation);
        if (!res.Succeeded)
        {
            Volatile.Write(ref _recordsAffected, 0);
            if (res.Failure is not null)
            {
                Engine.ErrorBridge.RecordFailure(res.Failure, DaoSourceName);
            }
            return res;
        }

        if (res.PreservesRecordsAffected)
        {
            Volatile.Write(ref _recordsAffected, Volatile.Read(ref _lastDmlRecordsAffected));
        }
        else
        {
            Volatile.Write(ref _lastDmlRecordsAffected, res.RecordsAffected);
            Volatile.Write(ref _recordsAffected, res.RecordsAffected);
        }

        if (res.SchemaChanged)
        {
            InvalidateSchemaCaches();
        }

        return res;
    }

    /// <summary>Exports the exact physical stored bytes of this browser database (<c>T-PLAT-20</c>, <c>II-14 §11</c>).</summary>
    public PortableServiceResult<byte[]> ExportPhysicalBytes()
    {
        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<byte[]>(brokerFault);
        }
        if (IsClosed)
        {
            PortableServiceFailure closedFail = PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid);
            Engine.ErrorBridge.RecordFailure(closedFail, DaoSourceName);
            return PortableServiceResult.Fail<byte[]>(closedFail);
        }
        if (_queryWriteSession is not null)
        {
            return _queryWriteSession.ExportPhysicalBytes();
        }
        return PortableServiceResult.Fail<byte[]>(
            PortableDaoErrorBridge.MakeRefusal("NotImplemented.BrowserExport", "ExportPhysicalBytes requires W-08/browser-query-write.", DaoSourceName));
    }

    private PortableServiceResult<PortableDaoRecordset> TrackOpenedRecordset(PortableDaoRecordset rs)
    {
        bool tracked;
        PortableServiceFailure? racedFault;
        lock (_gate)
        {
            racedFault = CreateBrokerLossFailure(DaoSourceName);
            if (racedFault is null && Volatile.Read(ref _closed) == 0)
            {
                _openRecordsets.Add(rs);
                tracked = true;
            }
            else
            {
                tracked = false;
            }
        }

        if (!tracked)
        {
            if (BrokerLossFailure is { } loss)
            {
                rs.FaultFromBrokerLoss(loss);
            }
            else
            {
                rs.CloseFromDatabase();
            }
            rs.Release();
            return PortableServiceResult.Fail<PortableDaoRecordset>(
                racedFault ?? PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid));
        }

        return PortableServiceResult.Ok<PortableDaoRecordset>(rs);
    }

    internal PortableServiceResult<PortableDaoRecordset> OpenRecordsetForTable(
        CatalogEntry entry,
        TableDefinition tableDef,
        short recordsetType,
        bool readOnlyOption = false)
    {
        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<PortableDaoRecordset>(brokerFault);
        }

        if (IsClosed)
        {
            PortableServiceFailure closedFail = PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid);
            Engine.ErrorBridge.RecordFailure(closedFail, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(closedFail);
        }

        if ((entry.Flags & SystemObjectFlag) != 0)
        {
            PortableServiceFailure sysFail = PortableDaoErrorBridge.MakeDaoFailure(
                3112,
                DaoSourceName,
                PortableDaoErrorBridge.NoReadPermission(entry.Name));
            Engine.ErrorBridge.RecordFailure(sysFail, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(sysFail);
        }

        if (_queryWriteSession is { IsWritable: true } qw)
        {
            PortableServiceResult<IBrowserQueryWriteCursor> openRes = qw.OpenRecordset(
                entry.Name,
                recordsetType,
                typeOmitted: false,
                readOnlyOption: readOnlyOption);
            if (!openRes.Succeeded || openRes.Value is null)
            {
                PortableServiceFailure openFail = openRes.Failure ??
                    PortableDaoErrorBridge.MakeDaoFailure(3011, DaoSourceName, PortableDaoErrorBridge.ObjectNotFound(entry.Name));
                Engine.ErrorBridge.RecordFailure(openFail, DaoSourceName);
                return PortableServiceResult.Fail<PortableDaoRecordset>(openFail);
            }
            return TrackOpenedRecordset(new PortableDaoRecordset(this, openRes.Value));
        }

        PortableDaoRecordset rs;
        switch (recordsetType)
        {
            case PortableDaoTypeCatalog.DbOpenTable:
            {
                BrowserTableCursorOpenResult open = Reader.Cursors.TryOpenTableCursor(tableDef, tableIncarnation: tableDef.FirstPage);
                if (!open.Succeeded || open.Cursor is null)
                {
                    PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(open.Failure!, DaoSourceName);
                    Engine.ErrorBridge.RecordFailure(mapped, DaoSourceName);
                    return PortableServiceResult.Fail<PortableDaoRecordset>(mapped);
                }
                rs = new PortableDaoRecordset(this, entry, recordsetType, open.Cursor, populationCursor: null);
                break;
            }

            case PortableDaoTypeCatalog.DbOpenDynaset:
            case PortableDaoTypeCatalog.DbOpenSnapshot:
            case PortableDaoTypeCatalog.DbOpenForwardOnly:
            {
                BrowserPopulationCursorMode mode = recordsetType switch
                {
                    PortableDaoTypeCatalog.DbOpenDynaset => BrowserPopulationCursorMode.Dynaset,
                    PortableDaoTypeCatalog.DbOpenSnapshot => BrowserPopulationCursorMode.Snapshot,
                    _ => BrowserPopulationCursorMode.ForwardOnly,
                };
                BrowserPopulationCursorOpenResult open = Reader.Cursors.TryOpenPopulationCursor(tableDef, mode);
                if (!open.Succeeded || open.Cursor is null)
                {
                    PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(open.Failure!, DaoSourceName);
                    Engine.ErrorBridge.RecordFailure(mapped, DaoSourceName);
                    return PortableServiceResult.Fail<PortableDaoRecordset>(mapped);
                }
                rs = new PortableDaoRecordset(this, entry, recordsetType, tableCursor: null, open.Cursor);
                break;
            }

            default:
            {
                PortableServiceFailure badType = PortableDaoErrorBridge.MakeDaoFailure(3001, DaoSourceName, PortableDaoErrorBridge.InvalidArgument);
                Engine.ErrorBridge.RecordFailure(badType, DaoSourceName);
                return PortableServiceResult.Fail<PortableDaoRecordset>(badType);
            }
        }

        bool tracked;
        PortableServiceFailure? racedFault;
        lock (_gate)
        {
            racedFault = CreateBrokerLossFailure(DaoSourceName);
            if (racedFault is null && Volatile.Read(ref _closed) == 0)
            {
                _openRecordsets.Add(rs);
                tracked = true;
            }
            else
            {
                tracked = false;
            }
        }

        if (!tracked)
        {
            if (BrokerLossFailure is { } loss)
            {
                rs.FaultFromBrokerLoss(loss);
            }
            else
            {
                rs.CloseFromDatabase();
            }
            rs.Release();
            return PortableServiceResult.Fail<PortableDaoRecordset>(
                racedFault ?? PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid));
        }

        return PortableServiceResult.Ok<PortableDaoRecordset>(rs);
    }

    internal static bool TryParseOpenRecordsetArgs(
        PortableCallFrame frame,
        int typeArgIndex,
        int optionsArgIndex,
        int? lockEditArgIndex,
        PortableDaoErrorBridge errors,
        string sourceName,
        out short rsType,
        out bool typeOmitted,
        out bool readOnlyOption,
        out PortableServiceResult<OwnedVariant?>? failureResult)
    {
        rsType = PortableDaoTypeCatalog.DbOpenTable;
        typeOmitted = frame.Arguments[typeArgIndex].WasOmitted ||
                      PortableNativeValueCodec.IsMissingParam(frame.Arguments[typeArgIndex].Value);
        readOnlyOption = false;
        failureResult = null;

        if (!typeOmitted)
        {
            OwnedVariant typeVar = frame.Arguments[typeArgIndex].Value;
            if (typeVar.Type == VarType.Empty)
            {
                // r-dao-1-err-1/err-bind-optional-cells call 11: VT_EMPTY Type fails DAO 3001.
                errors.RecordDaoError(3001, sourceName, PortableDaoErrorBridge.InvalidArgument);
                failureResult = PortableServiceResult.Fail<OwnedVariant?>(
                    PortableDaoErrorBridge.MakeDaoFailure(3001, sourceName, PortableDaoErrorBridge.InvalidArgument));
                return false;
            }
            if (!PortableNativeValueCodec.TryReadInt32(typeVar, out int parsedType))
            {
                // VT_NULL or non-numeric BSTR fails DAO 3421 (Database.cs:1362-1367).
                errors.RecordDaoError(3421, sourceName, PortableDaoErrorBridge.ConversionError);
                failureResult = PortableServiceResult.Fail<OwnedVariant?>(
                    PortableDaoErrorBridge.MakeDaoFailure(3421, sourceName, PortableDaoErrorBridge.ConversionError));
                return false;
            }
            if (parsedType is < short.MinValue or > short.MaxValue)
            {
                errors.RecordDaoError(3001, sourceName, PortableDaoErrorBridge.InvalidArgument);
                failureResult = PortableServiceResult.Fail<OwnedVariant?>(
                    PortableDaoErrorBridge.MakeDaoFailure(3001, sourceName, PortableDaoErrorBridge.InvalidArgument));
                return false;
            }
            rsType = (short)parsedType;
        }

        bool optionsOmitted = frame.Arguments[optionsArgIndex].WasOmitted ||
                              PortableNativeValueCodec.IsMissingParam(frame.Arguments[optionsArgIndex].Value);
        if (!optionsOmitted)
        {
            OwnedVariant optVar = frame.Arguments[optionsArgIndex].Value;
            if (!PortableNativeValueCodec.TryReadInt32(optVar, out int optVal))
            {
                errors.RecordDaoError(3001, sourceName, PortableDaoErrorBridge.InvalidArgument);
                failureResult = PortableServiceResult.Fail<OwnedVariant?>(
                    PortableDaoErrorBridge.MakeDaoFailure(3001, sourceName, PortableDaoErrorBridge.InvalidArgument));
                return false;
            }
            // Admit 0 (none) and 4 (dbReadOnly); refuse unmodelled OpenRecordset Options explicitly by name.
            if (optVal is not (0 or 4))
            {
                failureResult = PortableServiceResult.Fail<OwnedVariant?>(
                    PortableDaoErrorBridge.MakeRefusal(
                        "NotModelled.BrowserOpenRecordsetOption",
                        $"OpenRecordset Options value {optVal} is not modelled in browser direct-read slice.",
                        sourceName));
                return false;
            }
            if (optVal == 4)
            {
                readOnlyOption = true;
            }
        }

        if (lockEditArgIndex is int lockIdx)
        {
            bool lockOmitted = frame.Arguments[lockIdx].WasOmitted ||
                               PortableNativeValueCodec.IsMissingParam(frame.Arguments[lockIdx].Value);
            if (!lockOmitted)
            {
                if (optionsOmitted)
                {
                    errors.RecordDaoError(3001, sourceName, PortableDaoErrorBridge.InvalidArgument);
                    failureResult = PortableServiceResult.Fail<OwnedVariant?>(
                        PortableDaoErrorBridge.MakeDaoFailure(3001, sourceName, PortableDaoErrorBridge.InvalidArgument));
                    return false;
                }
                if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[lockIdx].Value, out int lockVal) || lockVal != 4)
                {
                    failureResult = PortableServiceResult.Fail<OwnedVariant?>(
                        PortableDaoErrorBridge.MakeRefusal(
                            "NotModelled.BrowserOpenRecordsetOption",
                            "OpenRecordset LockEdit outside dbReadOnly (4) is not modelled in browser direct-read slice.",
                            sourceName));
                    return false;
                }
                readOnlyOption = true;
            }
        }

        return true;
    }

    internal void TrackClonedRecordset(PortableDaoRecordset clone)
    {
        SupervisorFailureRecord? loss = null;
        bool alreadyClosed = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                alreadyClosed = true;
                loss = BrokerLossFailure;
            }
            else
            {
                _openRecordsets.Add(clone);
            }
        }

        if (alreadyClosed)
        {
            if (loss is not null)
            {
                clone.FaultFromBrokerLoss(loss);
            }
            else
            {
                clone.CloseFromDatabase();
            }
        }
    }

    internal void UntrackRecordset(PortableDaoRecordset rs)
    {
        lock (_gate)
        {
            _openRecordsets.Remove(rs);
        }
    }

    /// <summary>
    /// Deterministically transitions this database and every open child <see cref="PortableDaoRecordset"/> to faulted
    /// state on broker/cohort loss (<c>W-10/browser-readers-only</c>, <c>WASM-BROKER-LOSS</c>, <c>II-14 §8</c>):
    /// closes cursors, releases route registrations and Web Lock leases without wedging surviving sessions, and ensures
    /// subsequent reads refuse cleanly by name without corrupting shared cache state.
    /// </summary>
    internal void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        ArgumentNullException.ThrowIfNull(failureRecord);

        PortableDaoRecordset[] snapshot;
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            // Publish _brokerLossFailure BEFORE setting _closed = 1 so concurrent callers never see IsClosed without BrokerLossFailure.
            Volatile.Write(ref _brokerLossFailure, failureRecord);
            Volatile.Write(ref _closed, 1);
            snapshot = [.. _openRecordsets];
            _openRecordsets.Clear();
        }

        Interlocked.Exchange(ref _brokerLossSubscription, null)?.Dispose();

        foreach (PortableDaoRecordset rs in snapshot)
        {
            rs.FaultFromBrokerLoss(failureRecord);
        }

        // Scope broker-loss faulting to this database's own query/write session & cache participant (never poison
        // unrelated sibling databases or permanently wedge a replacement cohort after the failed transaction settles).
        _queryWriteSession?.FaultFromBrokerLoss(failureRecord);
        Reader.FaultFromBrokerLoss(failureRecord);

        if (_exclusiveRouteBinding is { } binding)
        {
            Runtime.FileRoutes.ReleaseRoute(
                binding.CanonicalFileKey,
                binding.RouteKind,
                binding.HostBinding,
                binding.ProgramGeneration);
        }

        if (_cooperatingRouteRegistered)
        {
            Runtime.ReleaseCooperatingRouteKind(_routeLease.CanonicalFileKey, _routeLease.RouteKind);
        }

        _extraAdmissionLease?.Dispose();
        _routeLease.Dispose();
        Engine.UntrackDatabase(this);
    }

    /// <summary>
    /// Deterministic close ordering: closes all child <see cref="PortableDaoRecordset"/>s first, drains this reader's
    /// cursors and memory reservations (without tearing down a shared <see cref="BrowserReadCacheSession"/>
    /// registered for cooperating/reusable opens), releases the <see cref="BrowserFileRouteRegistry"/> or cooperating
    /// route-kind slot and admission lease, and disposes the route lease.
    /// </summary>
    public BrowserCloseObservation? Close(
        string? currentCallbackOwner = null,
        IReadOnlySet<string>? suspendedAncestorOwners = null,
        bool uiReplyDiscarded = false)
    {
        // II-09 / II-14 §8: enforce ancestor/self-wait close refusal BEFORE mutating _closed or closing child recordsets.
        BrowserFileSession fileSession = Reader.CacheSession.File.Session;
        bool isSelfOrAncestorWait = suspendedAncestorOwners is not null && (
            (!string.IsNullOrEmpty(currentCallbackOwner) && suspendedAncestorOwners.Contains(currentCallbackOwner)) ||
            (fileSession.Lease is CooperatingLockGrant grant && suspendedAncestorOwners.Contains(grant.OwnerId)));
        if (isSelfOrAncestorWait)
        {
            return new BrowserCloseObservation
            {
                Succeeded = false,
                Refusal = BrowserCloseRefusal.AncestorSelfWaitRefused,
                RefusalReason = "BrowserClose.AncestorSelfWaitRefused",
                RemainingObligations = ["Close deferred/refused because callback would wait on suspended ancestor owner (II-09, II-14 §8)."],
            };
        }

        // W-10/browser-readers-only (mdjx): whenever a route shares a reusable BrowserReadCacheSession
        // (including exclusive: true opens on a shared canonical route) or a cooperating reader does not own
        // the cache session, detach only this reader's cursors/catalog/reservations and release its lease,
        // leaving the shared BrowserFileSession and PageCache live for sibling or subsequent opens.
        bool detachSharedCacheSession =
            _routeLease.IsSharedCacheSession ||
            (_cooperatingRouteRegistered && !_routeLease.OwnsCacheSession);

        PortableDaoRecordset[] snapshot;
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return null;
            }

            Volatile.Write(ref _closed, 1);
            snapshot = [.. _openRecordsets];
            _openRecordsets.Clear();
        }

        foreach (PortableDaoRecordset rs in snapshot)
        {
            rs.CloseFromDatabase();
        }

        // II-14 §8: after closing child recordsets (which releases their own reload sources), check whether any
        // external active requests or retained reload sources still depend on this lease BEFORE tearing down
        // _queryWriteSession, so a ReloadSourcesStillActive refusal leaves the database operational for a retry.
        if (!detachSharedCacheSession && (fileSession.ActiveRequestCount > 0 || fileSession.RetainedReloadSourceCount > 0))
        {
            Func<BrowserPrimitiveResult>? probeClose = _routeLease.CloseHandleAction ??
                (_routeLease.OwnsCacheSession
                    ? () => Reader.CacheSession.File.CloseActiveHandleExplicit()
                    : null);
            BrowserCloseObservation refused = Reader.Close(
                drainOpenCursors: true,
                currentCallbackOwner: currentCallbackOwner,
                suspendedAncestorOwners: suspendedAncestorOwners,
                closeBackendHandle: probeClose,
                uiReplyDiscarded: uiReplyDiscarded);
            lock (_gate)
            {
                if (Volatile.Read(ref _brokerLossFailure) is null)
                {
                    Volatile.Write(ref _closed, 0);
                }
            }
            return refused;
        }

        // If this database participates in an open workspace transaction (Depth > 0), keep the underlying
        // CacheSession / File / route lease alive until CommitTrans/Rollback settles (mirroring native
        // WorkspaceObject.TrackClosedTransactionSession in DbEngine.cs), while closing this DAO handle for callers.
        if (_queryWriteSession is { HasActiveTransactionParticipation: true } activeQw &&
            Engine.WorkspaceSession is { } activeWorkspace)
        {
            Engine.UntrackDatabase(this);
            activeWorkspace.DeferClosedDatabaseCleanup(() =>
            {
                try
                {
                    _ = activeQw.Close();
                }
                catch
                {
                    // Best-effort deferred teardown after workspace transaction settlement.
                }
                FinalizeTransportClose(detachSharedCacheSession, currentCallbackOwner, suspendedAncestorOwners, uiReplyDiscarded);
            });
            return new BrowserCloseObservation
            {
                Succeeded = true,
                Refusal = BrowserCloseRefusal.None,
                NewAdmissionStopped = true,
                AcceptedRequestsDrained = true,
                LateAcquisitionsSettled = true,
                ReloadSourcesEnded = true,
                HandleCloseObserved = false,
                LeaseReleaseObserved = false,
                DiscardedUiReplyObserved = uiReplyDiscarded,
                RemainingObligations = ["Deferred underlying file close until enclosing workspace transaction commits or rolls back."],
            };
        }

        PortableServiceFailure? closeCommitFailure = _queryWriteSession?.Close();
        BrowserCloseObservation? obs = FinalizeTransportClose(
            detachSharedCacheSession,
            currentCallbackOwner,
            suspendedAncestorOwners,
            uiReplyDiscarded);

        if (closeCommitFailure is not null)
        {
            IReadOnlyList<string> prevErrors = obs?.CleanupErrors ?? [];
            IReadOnlyList<string> prevObligations = obs?.RemainingObligations ?? [];
            obs = (obs ?? new BrowserCloseObservation
            {
                Succeeded = false,
                Refusal = BrowserCloseRefusal.None,
            }) with
            {
                Succeeded = false,
                CleanupErrors = [.. prevErrors, $"{closeCommitFailure.Code}: {closeCommitFailure.Message}"],
                RemainingObligations = [.. prevObligations, "Close-commit publication did not complete cleanly (II-14 §8)."],
            };
        }

        return obs;
    }

    private BrowserCloseObservation? FinalizeTransportClose(
        bool detachSharedCacheSession,
        string? currentCallbackOwner,
        IReadOnlySet<string>? suspendedAncestorOwners,
        bool uiReplyDiscarded)
    {
        BrowserCloseObservation? obs = null;
        if (detachSharedCacheSession)
        {
            Interlocked.Exchange(ref _brokerLossSubscription, null)?.Dispose();
            Reader.Dispose();
        }
        else
        {
            Func<BrowserPrimitiveResult>? closeBackend = _routeLease.CloseHandleAction ??
                (_routeLease.OwnsCacheSession
                    ? () => Reader.CacheSession.File.CloseActiveHandleExplicit()
                    : null);
            obs = Reader.Close(
                drainOpenCursors: true,
                currentCallbackOwner: currentCallbackOwner,
                suspendedAncestorOwners: suspendedAncestorOwners,
                closeBackendHandle: closeBackend,
                uiReplyDiscarded: uiReplyDiscarded);

            if (obs.Refusal is BrowserCloseRefusal.AncestorSelfWaitRefused or BrowserCloseRefusal.ReloadSourcesStillActive)
            {
                lock (_gate)
                {
                    if (Volatile.Read(ref _brokerLossFailure) is null)
                    {
                        Volatile.Write(ref _closed, 0);
                    }
                }
                return obs;
            }

            Interlocked.Exchange(ref _brokerLossSubscription, null)?.Dispose();
        }

        if (_exclusiveRouteBinding is { } binding)
        {
            Runtime.FileRoutes.ReleaseRoute(
                binding.CanonicalFileKey,
                binding.RouteKind,
                binding.HostBinding,
                binding.ProgramGeneration);
        }

        if (_cooperatingRouteRegistered)
        {
            Runtime.ReleaseCooperatingRouteKind(_routeLease.CanonicalFileKey, _routeLease.RouteKind);
        }

        _extraAdmissionLease?.Dispose();
        _routeLease.Dispose();
        Engine.UntrackDatabase(this);

        if (detachSharedCacheSession)
        {
            obs = new BrowserCloseObservation
            {
                Succeeded = true,
                Refusal = BrowserCloseRefusal.None,
                NewAdmissionStopped = true,
                AcceptedRequestsDrained = true,
                LateAcquisitionsSettled = true,
                ReloadSourcesEnded = true,
                HandleCloseObserved = false,
                LeaseReleaseObserved = ActiveAdmissionLease is null || !ActiveAdmissionLease.IsHeld,
                DiscardedUiReplyObserved = uiReplyDiscarded,
            };
        }

        return obs;
    }

    private bool IsSavedQuery(string sourceName)
    {
        if (_queryWriteSession is not null)
        {
            return _queryWriteSession.IsSavedQuery(sourceName);
        }
        if (Reader.Catalog.Snapshot.TablesContainer is int container)
        {
            foreach (CatalogEntry candidate in Reader.Catalog.Snapshot.Entries)
            {
                if (candidate.ParentId == container &&
                    candidate.Type == 5 &&
                    string.Equals(candidate.Name, sourceName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool LooksLikeSqlStatement(string sourceName)
    {
        ReadOnlySpan<char> trimmed = sourceName.AsSpan().Trim();
        while (trimmed.Length > 0 && trimmed[0] == '(')
        {
            trimmed = trimmed[1..].TrimStart();
        }

        if (StartsWithSqlKeyword(trimmed, "SELECT"))
        {
            // Require structural SQL clause/punctuation/expression token so missing user tables like "Select Info" stay DAO 3078,
            // while still admitting tableless SELECT expressions such as SELECT Now(), SELECT (1+2), SELECT True, SELECT Null.
            ReadOnlySpan<char> tail = trimmed[6..].TrimStart();
            return tail.Length > 0 && (
                tail[0] == '*' ||
                tail[0] == '(' ||
                tail[0] == '-' ||
                tail[0] == '+' ||
                tail[0] == '#' ||
                char.IsAsciiDigit(tail[0]) ||
                tail[0] == '\'' ||
                tail[0] == '"' ||
                tail.IndexOf('(') >= 0 ||
                tail.IndexOf(',') >= 0 ||
                tail.IndexOf(';') >= 0 ||
                ContainsWord(tail, "FROM") ||
                ContainsWord(tail, "DISTINCT") ||
                ContainsWord(tail, "TOP") ||
                ContainsWord(tail, "AS") ||
                ContainsWord(tail, "NULL") ||
                ContainsWord(tail, "TRUE") ||
                ContainsWord(tail, "FALSE"));
        }

        if (StartsWithSqlKeyword(trimmed, "TRANSFORM"))
        {
            return ContainsWord(trimmed, "SELECT") || ContainsWord(trimmed, "PIVOT");
        }

        if (StartsWithSqlKeyword(trimmed, "PARAMETERS"))
        {
            return trimmed.IndexOf(';') >= 0;
        }

        if (StartsWithSqlKeyword(trimmed, "INSERT"))
        {
            return StartsWithSqlKeyword(trimmed[6..].TrimStart(), "INTO");
        }

        if (StartsWithSqlKeyword(trimmed, "UPDATE"))
        {
            return ContainsWord(trimmed, "SET");
        }

        if (StartsWithSqlKeyword(trimmed, "DELETE"))
        {
            ReadOnlySpan<char> tail = trimmed[6..].TrimStart();
            return tail.StartsWith('*') || ContainsWord(tail, "FROM");
        }

        if (StartsWithSqlKeyword(trimmed, "CREATE") ||
            StartsWithSqlKeyword(trimmed, "ALTER") ||
            StartsWithSqlKeyword(trimmed, "DROP"))
        {
            int kwLen = trimmed[0] is 'D' or 'd' ? 4 : (trimmed[0] is 'A' or 'a' ? 5 : 6);
            ReadOnlySpan<char> tail = trimmed[kwLen..].TrimStart();
            return StartsWithSqlKeyword(tail, "TABLE") ||
                   StartsWithSqlKeyword(tail, "INDEX") ||
                   StartsWithSqlKeyword(tail, "VIEW") ||
                   StartsWithSqlKeyword(tail, "PROCEDURE") ||
                   StartsWithSqlKeyword(tail, "UNIQUE") ||
                   StartsWithSqlKeyword(tail, "DATABASE");
        }

        return false;
    }

    private static bool ContainsWord(ReadOnlySpan<char> text, string word)
    {
        int idx = 0;
        while (idx <= text.Length - word.Length)
        {
            int found = text[idx..].IndexOf(word.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }
            int pos = idx + found;
            bool leftOk = pos == 0 || !char.IsLetterOrDigit(text[pos - 1]);
            int after = pos + word.Length;
            bool rightOk = after == text.Length || !char.IsLetterOrDigit(text[after]);
            if (leftOk && rightOk)
            {
                return true;
            }
            idx = pos + 1;
        }
        return false;
    }

    private static bool StartsWithSqlKeyword(ReadOnlySpan<char> text, string keyword)
    {
        if (text.Length <= keyword.Length || !text.StartsWith(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        char boundary = text[keyword.Length];
        return char.IsWhiteSpace(boundary) || boundary == '(' || boundary == '*';
    }

    protected override void OnFinalReleaseCore()
    {
        Close();
        base.OnFinalReleaseCore();
        Engine.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (frame.Member.DispId == PortableDaoTypeCatalog.DispIdDatabaseClose)
        {
            Close();
            return OkVoid();
        }

        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (IsClosed)
        {
            return FailDao(Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdDatabaseName:
                return OkValue(OwnedVariant.FromText(Name));

            case PortableDaoTypeCatalog.DispIdDatabaseConnect:
                return OkValue(OwnedVariant.FromText(string.Empty));

            case PortableDaoTypeCatalog.DispIdDatabaseCollatingOrder:
                return OkValue(OwnedVariant.FromInt32(Reader.Header.SortOrder.Identifier));

            case PortableDaoTypeCatalog.DispIdDatabaseTransactions:
                // ACE reports Database.Transactions = True even on read-only Jet/ACE opens (Database.cs:71).
                return OkValue(OwnedVariant.FromBoolean(true));

            case PortableDaoTypeCatalog.DispIdDatabaseUpdatable:
                return OkValue(OwnedVariant.FromBoolean(IsWritable));

            case PortableDaoTypeCatalog.DispIdDatabaseVersion:
                return Reader.Profile.Format switch
                {
                    FileFormat.Jet4 => OkValue(OwnedVariant.FromText("4.0")),
                    FileFormat.Ace2007 => OkValue(OwnedVariant.FromText("12.0")),
                    FileFormat.Ace2010 => OkValue(OwnedVariant.FromText("14.0")),
                    FileFormat.Ace2016 => OkValue(OwnedVariant.FromText("16.7")),
                    FileFormat.Ace2019 => OkValue(OwnedVariant.FromText("32.0")),
                    var other => FailRefusal("NotModelled.DatabaseVersionFormat", $"Database.Version of format '{other}' is not observed."),
                };

            case PortableDaoTypeCatalog.DispIdDatabaseTableDefs:
                return OkHandle(GetOrCreateTableDefs().Handle);

            case PortableDaoTypeCatalog.DispIdDatabaseOpenRecordset:
            {
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string sourceName))
                {
                    return FailDao(Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                if (!TryParseOpenRecordsetArgs(
                    frame,
                    typeArgIndex: 1,
                    optionsArgIndex: 2,
                    lockEditArgIndex: 3,
                    Engine.ErrorBridge,
                    DaoSourceName,
                    out short rsType,
                    out bool typeOmitted,
                    out bool readOnlyOption,
                    out PortableServiceResult<OwnedVariant?>? argErr))
                {
                    return argErr!.Value;
                }

                PortableServiceResult<PortableDaoRecordset> rs = OpenRecordset(sourceName, rsType, typeOmitted, fromTableDef: false, readOnlyOption: readOnlyOption);
                return rs.Succeeded && rs.Value is not null
                    ? OkHandle(rs.Value.Handle)
                    : PortableServiceResult.Fail<OwnedVariant?>(rs.Failure!);
            }

            case PortableDaoTypeCatalog.DispIdDatabaseExecute:
            {
                if (_queryWriteSession is null)
                {
                    return FailRefusal(
                        "NotImplemented.BrowserSqlExecute",
                        "Database.Execute requires W-08/browser-query-write.");
                }
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string sqlText))
                {
                    return FailDao(Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }
                int execOpts = 0;
                if (frame.Arguments.Count > 1 &&
                    !frame.Arguments[1].WasOmitted &&
                    !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[1].Value))
                {
                    if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[1].Value, out execOpts))
                    {
                        return FailDao(Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                    }
                }
                BrowserSqlExecuteResult execRes = Execute(sqlText, execOpts);
                return execRes.Succeeded
                    ? OkVoid()
                    : PortableServiceResult.Fail<OwnedVariant?>(execRes.Failure!);
            }

            default:
                return FailRefusal("NotImplemented.DatabaseMember", $"Database.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>Portable <c>DAO.TableDefs</c> collection supporting indexed/named lookup and <see cref="PortableEnumVariant"/>.</summary>
public sealed class PortableDaoTableDefs : PortableDaoObjectBase
{
    private readonly Lock _gate = new();
    private readonly PortableDaoDatabase _database;
    private readonly Dictionary<string, PortableDaoTableDef> _cache = new(StringComparer.OrdinalIgnoreCase); // Non-owning cache.
    private IReadOnlyList<CatalogEntry> _entries;
    private long _version = 1;

    internal PortableDaoTableDefs(PortableDaoDatabase database)
        : base(
            database.Runtime,
            PortableDaoTypeCatalog.IidTableDefs,
            [PortableDaoTypeCatalog.IidDynaCollection, PortableDaoTypeCatalog.IidCollection],
            "DAO.TableDefs")
    {
        _database = database;
        _entries = database.VisibleTableEntries();
        database.AddRef();
    }

    public int Count => _entries.Count;

    internal PortableDaoTableDef GetOrCreateTableDef(CatalogEntry entry)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(entry.Name, out PortableDaoTableDef? existing) && existing.RefCount > 0)
            {
                existing.AddRef();
                return existing;
            }
            PortableDaoTableDef created = new(_database, this, entry);
            _cache[entry.Name] = created;
            return created;
        }
    }

    internal void ClearTableDefCache(string name, PortableDaoTableDef td)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(name, out PortableDaoTableDef? current) && ReferenceEquals(current, td))
            {
                _cache.Remove(name);
            }
        }
    }

    protected override void OnFinalReleaseCore()
    {
        _database.ClearTableDefsCache(this);
        base.OnFinalReleaseCore();
        _database.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (_database.IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdCollectionCount:
                return OkValue(OwnedVariant.FromInt16(checked((short)_entries.Count)));

            case PortableDaoTypeCatalog.DispIdCollectionRefresh:
                _entries = _database.VisibleTableEntries();
                _version++;
                return OkVoid();

            case PortableDaoTypeCatalog.DispIdItem:
            {
                OwnedVariant key = frame.Arguments[0].Value;
                CatalogEntry? found = null;
                if (PortableNativeValueCodec.TryReadString(key, out string name))
                {
                    foreach (CatalogEntry e in _entries)
                    {
                        if (string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            found = e;
                            break;
                        }
                    }
                }
                else if (PortableNativeValueCodec.TryReadInt32(key, out int idx))
                {
                    if (idx >= 0 && idx < _entries.Count)
                    {
                        found = _entries[idx];
                    }
                }
                else
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                if (found is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3265, PortableDaoErrorBridge.ItemNotFound);
                }

                return OkHandle(GetOrCreateTableDef(found).Handle);
            }

            case PortableDaoTypeCatalog.DispIdCollectionNewEnum:
            {
                IReadOnlyList<CatalogEntry> entriesSnapshot = _entries;
                PortableEnumVariant enumerator = PortableEnumVariant.CreateFromProducer(
                    entriesSnapshot.Count,
                    (index, _) =>
                    {
                        if (_database.CreateBrokerLossFailure(DaoSourceName) is { } enumBrokerFault)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(enumBrokerFault);
                        }
                        if (_database.IsClosed)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(
                                PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid));
                        }
                        PortableDaoTableDef td = GetOrCreateTableDef(entriesSnapshot[index]);
                        return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(unchecked((int)td.Handle.Address)));
                    },
                    Runtime.TypeLibrary.Provenance,
                    PortableEnumerationPolicy.LiveVersioned,
                    liveVersionProvider: () => _database.IsFaulted ? _version : (_database.IsClosed ? -1 : _version));
                PortableDaoEnumeratorObject wrapper = new(Runtime, this, enumerator, () => _database.CreateBrokerLossFailure(DaoSourceName));
                return OkHandle(wrapper.Handle);
            }

            case PortableDaoTypeCatalog.DispIdDynaAppend:
            case PortableDaoTypeCatalog.DispIdDynaDelete:
                return FailRefusal("NotImplemented.BrowserReadOnlyMutation", $"TableDefs.{frame.Member.Name} is not admitted on read-only browser sessions.");

            default:
                return FailRefusal("NotImplemented.TableDefsMember", $"TableDefs.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>Portable <c>DAO.TableDef</c> decoding <see cref="TableDefinition"/> lazily on demand (<c>T-PLAT-04</c>).</summary>
public sealed class PortableDaoTableDef : PortableDaoObjectBase
{
    private readonly Lock _gate = new();
    private readonly PortableDaoDatabase _database;
    private readonly PortableDaoTableDefs _owner;
    private readonly CatalogEntry _entry;
    private PortableDaoFields? _fieldsCache;
    private PortableDaoIndexes? _indexesCache;

    internal PortableDaoTableDef(PortableDaoDatabase database, PortableDaoTableDefs owner, CatalogEntry entry)
        : base(database.Runtime, PortableDaoTypeCatalog.IidTableDef, [PortableDaoTypeCatalog.IidDao], "DAO.TableDef")
    {
        _database = database;
        _owner = owner;
        _entry = entry;
        owner.AddRef();
    }

    public string Name => _entry.Name;
    public bool IsSystemTable => (_entry.Flags & PortableDaoDatabase.SystemObjectFlag) != 0;

    private bool TryLoadDefinition(out TableDefinition? table, out PortableServiceResult<OwnedVariant?>? errorResult)
    {
        if (_database.TryGetOrDecodeTableDef(_entry, out table, out BrowserReaderFailure? failure) && table is not null)
        {
            errorResult = null;
            return true;
        }
        errorResult = FailBrowser(_database.Engine.ErrorBridge, failure!);
        return false;
    }

    internal void ClearFieldsCache(PortableDaoFields fields)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_fieldsCache, fields))
            {
                _fieldsCache = null;
            }
        }
    }

    internal void ClearIndexesCache(PortableDaoIndexes indexes)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_indexesCache, indexes))
            {
                _indexesCache = null;
            }
        }
    }

    protected override void OnFinalReleaseCore()
    {
        _owner.ClearTableDefCache(_entry.Name, this);
        base.OnFinalReleaseCore();
        _owner.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (_database.IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdTableDefName:
                return OkValue(OwnedVariant.FromText(_entry.Name));

            case PortableDaoTypeCatalog.DispIdTableDefAttributes:
                // Mask internal Jet/ACE catalog bits (TableDefs.cs:432, 441).
                return OkValue(OwnedVariant.FromInt32(_entry.Flags & ~PortableDaoDatabase.MaskedTableDefFlags));

            case PortableDaoTypeCatalog.DispIdTableDefConnect:
                return OkValue(OwnedVariant.FromText(_entry.Connect ?? string.Empty));

            case PortableDaoTypeCatalog.DispIdTableDefSourceTableName:
                return OkValue(OwnedVariant.FromText(_entry.ForeignName ?? string.Empty));

            case PortableDaoTypeCatalog.DispIdTableDefUpdatable:
                return OkValue(OwnedVariant.FromBoolean(_database.IsWritable && !IsSystemTable));

            case PortableDaoTypeCatalog.DispIdTableDefRecordCount:
            {
                if (!TryLoadDefinition(out TableDefinition? def, out PortableServiceResult<OwnedVariant?>? err))
                {
                    return err!.Value;
                }
                return OkValue(OwnedVariant.FromInt32(unchecked((int)def!.RowCount)));
            }

            case PortableDaoTypeCatalog.DispIdTableDefFields:
            {
                // System tables report Fields.Count == 0 under default Admin (TableDefs.cs:1001).
                IReadOnlyList<ColumnDescriptor> columns;
                if (IsSystemTable)
                {
                    columns = [];
                }
                else
                {
                    if (!TryLoadDefinition(out TableDefinition? def, out PortableServiceResult<OwnedVariant?>? err))
                    {
                        return err!.Value;
                    }
                    columns = def!.Columns;
                }

                lock (_gate)
                {
                    if (_fieldsCache is { RefCount: > 0 } existing)
                    {
                        existing.AddRef();
                        return OkHandle(existing.Handle);
                    }
                    PortableDaoFields created = new(
                        _database,
                        this,
                        _entry,
                        columns,
                        recordset: null,
                        indexColumns: null,
                        onFinalRelease: ClearFieldsCache);
                    _fieldsCache = created;
                    return OkHandle(created.Handle);
                }
            }

            case PortableDaoTypeCatalog.DispIdTableDefIndexes:
            {
                if (IsSystemTable)
                {
                    // System table Indexes fail DAO 3110 under default Admin (r-cat-1b/tabledef-members-ddl, TableDefs.cs:1065).
                    return FailDao(_database.Engine.ErrorBridge, 3110, PortableDaoErrorBridge.NoReadDefinitions(_entry.Name));
                }

                if (!TryLoadDefinition(out TableDefinition? def, out PortableServiceResult<OwnedVariant?>? err))
                {
                    return err!.Value;
                }

                lock (_gate)
                {
                    if (_indexesCache is { RefCount: > 0 } existing)
                    {
                        existing.AddRef();
                        return OkHandle(existing.Handle);
                    }
                    PortableDaoIndexes created = new(_database, this, _entry, def!, ClearIndexesCache);
                    _indexesCache = created;
                    return OkHandle(created.Handle);
                }
            }

            case PortableDaoTypeCatalog.DispIdTableDefOpenRecordset:
            {
                if (!PortableDaoDatabase.TryParseOpenRecordsetArgs(
                    frame,
                    typeArgIndex: 0,
                    optionsArgIndex: 1,
                    lockEditArgIndex: null,
                    _database.Engine.ErrorBridge,
                    DaoSourceName,
                    out short rsType,
                    out _,
                    out bool readOnlyOption,
                    out PortableServiceResult<OwnedVariant?>? argErr))
                {
                    return argErr!.Value;
                }

                if (IsSystemTable)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3112, PortableDaoErrorBridge.NoReadPermission(_entry.Name), "DAO.Database");
                }

                if (!TryLoadDefinition(out TableDefinition? def, out PortableServiceResult<OwnedVariant?>? err))
                {
                    return err!.Value;
                }

                PortableServiceResult<PortableDaoRecordset> rs = _database.OpenRecordsetForTable(_entry, def!, rsType, readOnlyOption);
                return rs.Succeeded && rs.Value is not null
                    ? OkHandle(rs.Value.Handle)
                    : PortableServiceResult.Fail<OwnedVariant?>(rs.Failure!);
            }

            default:
                return FailRefusal("NotImplemented.TableDefMember", $"TableDef.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>
/// Portable <c>DAO.Fields</c> collection caching live retained <see cref="PortableDaoField"/> wrappers so held Field
/// identities survive across <c>MoveNext</c>, <c>Seek</c>, and <c>Close</c> (<c>T-INT-59</c>, <c>II-13 §29</c>).
/// </summary>
public sealed class PortableDaoFields : PortableDaoObjectBase
{
    private readonly Lock _gate = new();
    private readonly PortableDaoDatabase _database;
    private readonly PortableDaoObjectBase _owner;
    private readonly CatalogEntry? _entry;
    private readonly IReadOnlyList<ColumnDescriptor>? _columns;
    private readonly IReadOnlyList<BrowserRecordsetFieldInfo>? _dynamicFields;
    private readonly IReadOnlyList<IndexColumn>? _indexColumns;
    private readonly PortableDaoRecordset? _recordset;
    private readonly PortableDaoField?[] _cache; // Non-owning cache: live Field holds AddRef on this Fields.
    private readonly Action<PortableDaoFields> _onReleaseCache;
    private long _version = 1;

    internal PortableDaoFields(
        PortableDaoDatabase database,
        PortableDaoObjectBase owner,
        CatalogEntry entry,
        IReadOnlyList<ColumnDescriptor> columns,
        PortableDaoRecordset? recordset,
        IReadOnlyList<IndexColumn>? indexColumns,
        Action<PortableDaoFields> onFinalRelease)
        : base(
            database.Runtime,
            PortableDaoTypeCatalog.IidFields,
            [PortableDaoTypeCatalog.IidDynaCollection, PortableDaoTypeCatalog.IidCollection],
            "DAO.Fields")
    {
        _database = database;
        _owner = owner;
        _entry = entry;
        _columns = columns;
        _recordset = recordset;
        _indexColumns = indexColumns;
        _cache = new PortableDaoField?[columns.Count];
        _onReleaseCache = onFinalRelease;
        owner.AddRef();
    }

    internal PortableDaoFields(
        PortableDaoDatabase database,
        PortableDaoRecordset recordset,
        IReadOnlyList<BrowserRecordsetFieldInfo> dynamicFields,
        Action<PortableDaoFields> onFinalRelease)
        : base(
            database.Runtime,
            PortableDaoTypeCatalog.IidFields,
            [PortableDaoTypeCatalog.IidDynaCollection, PortableDaoTypeCatalog.IidCollection],
            "DAO.Fields")
    {
        _database = database;
        _owner = recordset;
        _entry = null;
        _columns = null;
        _dynamicFields = dynamicFields;
        _recordset = recordset;
        _indexColumns = null;
        _cache = new PortableDaoField?[dynamicFields.Count];
        _onReleaseCache = onFinalRelease;
        recordset.AddRef();
    }

    public int Count => _dynamicFields?.Count ?? _columns!.Count;

    private string FieldNameAt(int index) =>
        _dynamicFields is not null ? _dynamicFields[index].Name : _columns![index].Name;

    private bool IsInvalid => _database.IsClosed || (_recordset is not null && _recordset.IsClosed);

    internal PortableDaoField GetOrCreateField(int ordinal)
    {
        lock (_gate)
        {
            if (_cache[ordinal] is { RefCount: > 0 } existing)
            {
                existing.AddRef();
                return existing;
            }
            PortableDaoField created;
            if (_dynamicFields is not null)
            {
                created = new PortableDaoField(_database, this, _dynamicFields[ordinal], ordinal, _recordset!);
            }
            else
            {
                IndexColumn? idxCol = _indexColumns is not null && ordinal < _indexColumns.Count
                    ? _indexColumns[ordinal]
                    : null;
                created = new PortableDaoField(_database, this, _entry!, _columns![ordinal], ordinal, _recordset, idxCol);
            }
            _cache[ordinal] = created;
            return created;
        }
    }

    internal void ClearFieldCache(int ordinal, PortableDaoField field)
    {
        lock (_gate)
        {
            if (ordinal >= 0 && ordinal < _cache.Length && ReferenceEquals(_cache[ordinal], field))
            {
                _cache[ordinal] = null;
            }
        }
    }

    protected override void OnFinalReleaseCore()
    {
        _onReleaseCache(this);
        base.OnFinalReleaseCore();
        _owner.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (IsInvalid)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdCollectionCount:
                return OkValue(OwnedVariant.FromInt16(checked((short)Count)));

            case PortableDaoTypeCatalog.DispIdCollectionRefresh:
                _version++;
                return OkVoid();

            case PortableDaoTypeCatalog.DispIdItem:
            {
                OwnedVariant key = frame.Arguments[0].Value;
                int foundIndex = -1;
                if (PortableNativeValueCodec.TryReadString(key, out string name))
                {
                    for (int i = 0; i < Count; i++)
                    {
                        if (string.Equals(FieldNameAt(i), name, StringComparison.OrdinalIgnoreCase))
                        {
                            foundIndex = i;
                            break;
                        }
                    }
                }
                else if (PortableNativeValueCodec.TryReadInt32(key, out int idx))
                {
                    if (idx >= 0 && idx < Count)
                    {
                        foundIndex = idx;
                    }
                }
                else
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                if (foundIndex < 0)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3265, PortableDaoErrorBridge.ItemNotFound);
                }

                return OkHandle(GetOrCreateField(foundIndex).Handle);
            }

            case PortableDaoTypeCatalog.DispIdCollectionNewEnum:
            {
                PortableEnumVariant enumerator = PortableEnumVariant.CreateFromProducer(
                    Count,
                    (index, _) =>
                    {
                        if ((_recordset?.CreateBrokerLossFailure(DaoSourceName) ?? _database.CreateBrokerLossFailure(DaoSourceName)) is { } enumBrokerFault)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(enumBrokerFault);
                        }
                        if (IsInvalid)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(
                                PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid));
                        }
                        PortableDaoField f = GetOrCreateField(index);
                        return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(unchecked((int)f.Handle.Address)));
                    },
                    Runtime.TypeLibrary.Provenance,
                    PortableEnumerationPolicy.LiveVersioned,
                    liveVersionProvider: () => (_recordset?.IsFaulted ?? false) || _database.IsFaulted ? _version : (IsInvalid ? -1 : _version));
                PortableDaoEnumeratorObject wrapper = new(Runtime, this, enumerator, () => _recordset?.CreateBrokerLossFailure(DaoSourceName) ?? _database.CreateBrokerLossFailure(DaoSourceName));
                return OkHandle(wrapper.Handle);
            }

            case PortableDaoTypeCatalog.DispIdDynaAppend:
            case PortableDaoTypeCatalog.DispIdDynaDelete:
                return FailRefusal("NotImplemented.BrowserReadOnlyMutation", $"Fields.{frame.Member.Name} is not admitted on read-only browser sessions.");

            default:
                return FailRefusal("NotImplemented.FieldsMember", $"Fields.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>
/// Portable <c>DAO.Field</c> (<c>_Field</c>): supports <c>TableDef</c> fields, <c>Index</c> fields
/// (<c>r-dao-1b/indexfield-members-each</c>), and <c>Recordset</c> fields reading independently owned
/// <see cref="OwnedVariant"/> values through <c>W-04/browser-reader-cursor</c> (<c>T-INT-59</c>, <c>T-PLAT-01/04</c>).
/// </summary>
public sealed class PortableDaoField : PortableDaoObjectBase
{
    private readonly PortableDaoDatabase _database;
    private readonly PortableDaoFields _owner;
    private readonly CatalogEntry? _entry;
    private readonly ColumnDescriptor? _column;
    private readonly BrowserRecordsetFieldInfo? _dynamicField;
    private readonly int _collectionIndex;
    private readonly PortableDaoRecordset? _recordset;
    private readonly IndexColumn? _indexColumn;

    internal PortableDaoField(
        PortableDaoDatabase database,
        PortableDaoFields owner,
        CatalogEntry entry,
        ColumnDescriptor column,
        int collectionIndex,
        PortableDaoRecordset? recordset,
        IndexColumn? indexColumn)
        : base(database.Runtime, PortableDaoTypeCatalog.IidField, [PortableDaoTypeCatalog.IidDao], "DAO.Field")
    {
        _database = database;
        _owner = owner;
        _entry = entry;
        _column = column;
        _dynamicField = null;
        _collectionIndex = collectionIndex;
        _recordset = recordset;
        _indexColumn = indexColumn;
        owner.AddRef();
    }

    internal PortableDaoField(
        PortableDaoDatabase database,
        PortableDaoFields owner,
        BrowserRecordsetFieldInfo dynamicField,
        int collectionIndex,
        PortableDaoRecordset recordset)
        : base(database.Runtime, PortableDaoTypeCatalog.IidField, [PortableDaoTypeCatalog.IidDao], "DAO.Field")
    {
        _database = database;
        _owner = owner;
        _entry = null;
        _column = dynamicField.UnderlyingColumn;
        _dynamicField = dynamicField;
        _collectionIndex = collectionIndex;
        _recordset = recordset;
        _indexColumn = null;
        owner.AddRef();
    }

    public string Name => _dynamicField?.Name ?? _column!.Name;
    public ColumnDescriptor? Column => _column;

    private bool IsInvalid => _database.IsClosed || (_recordset is not null && _recordset.IsClosed);

    /// <summary>Reads a stored boolean column property (<c>Required</c> / <c>AllowZeroLength</c>) from MR2 <see cref="PropertyBlob"/> (<c>CAT-P</c>, <c>TableDefs.cs:1520-1522</c>).</summary>
    private bool ReadStoredBoolProperty(string propertyName)
    {
        if (_dynamicField is not null)
        {
            return propertyName switch
            {
                "Required" => _dynamicField.Required,
                "AllowZeroLength" => _dynamicField.AllowZeroLength,
                _ => false,
            };
        }
        PropertyBlob? blob = _database.GetOrDecodePropertyBlob(_entry!);
        StoredProperty? prop = blob?.Map(PropertySectionKind.ColumnValues, _column!.Name)?.Properties
            .FirstOrDefault(p => string.Equals(p.Name, propertyName, StringComparison.OrdinalIgnoreCase));
        return prop is not null && prop.Payload.Length > 0 && prop.Payload[0] != 0;
    }

    /// <summary>Reads the current row value into a freshly owned <see cref="OwnedVariant"/> (charging <see cref="BrowserMemoryBudget"/> transiently).</summary>
    internal PortableServiceResult<OwnedVariant?> ReadCurrentValue()
    {
        if ((_recordset?.CreateBrokerLossFailure(DaoSourceName) ?? _database.CreateBrokerLossFailure(DaoSourceName)) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (IsInvalid)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        if (_recordset is null)
        {
            // TableDef.Fields(i).Value and Index.Fields(i).Value fail DAO 3219 (Invalid operation.; TableDefs.cs:1546).
            return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
        }

        if (_dynamicField is not null)
        {
            PortableServiceResult<OwnedVariant?> res = _recordset.ReadDynamicField(_collectionIndex);
            if (!res.Succeeded && res.Failure is not null)
            {
                _database.Engine.ErrorBridge.RecordFailure(res.Failure, DaoSourceName);
            }
            return res;
        }

        BrowserOwnedValueReadResult read = _recordset.ReadOwnedColumn(_column!);
        if (!read.Succeeded || read.Lease is null)
        {
            return FailBrowser(_database.Engine.ErrorBridge, read.Failure!);
        }

        using (read.Lease)
        {
            PortableServiceResult<OwnedVariant> projected = PortableNativeValueCodec.ProjectToOwnedVariant(read.Lease.Value, _column!.Name);
            if (!projected.Succeeded || projected.Value is null)
            {
                _database.Engine.ErrorBridge.RecordFailure(projected.Failure!, DaoSourceName);
                return PortableServiceResult.Fail<OwnedVariant?>(projected.Failure!);
            }

            return OkValue(projected.Value);
        }
    }

    internal PortableServiceResult<OwnedVariant?> WriteCurrentValue(OwnedVariant value)
    {
        if ((_recordset?.CreateBrokerLossFailure(DaoSourceName) ?? _database.CreateBrokerLossFailure(DaoSourceName)) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (IsInvalid)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        if (_recordset is null)
        {
            return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
        }

        if (_recordset.QueryWriteCursor is not null)
        {
            PortableServiceFailure? writeFail = _recordset.WriteField(_collectionIndex, value);
            if (writeFail is not null)
            {
                _database.Engine.ErrorBridge.RecordFailure(writeFail, DaoSourceName);
                return PortableServiceResult.Fail<OwnedVariant?>(writeFail);
            }
            return OkVoid();
        }

        return FailDao(_database.Engine.ErrorBridge, 3027, PortableDaoErrorBridge.ReadOnlyObject);
    }

    protected override void OnFinalReleaseCore()
    {
        _owner.ClearFieldCache(_collectionIndex, this);
        base.OnFinalReleaseCore();
        _owner.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if ((_recordset?.CreateBrokerLossFailure(DaoSourceName) ?? _database.CreateBrokerLossFailure(DaoSourceName)) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        // Closed Recordset Field.FieldSize: Dynaset/Snapshot/ForwardOnly returns 3267, TableType returns 3420 (Recordset.cs:3294-3298).
        if (frame.Member.DispId == PortableDaoTypeCatalog.DispIdFieldFieldSize && _recordset is not null && _recordset.IsClosed)
        {
            return _recordset.RecordsetType is PortableDaoTypeCatalog.DbOpenDynaset or PortableDaoTypeCatalog.DbOpenSnapshot or PortableDaoTypeCatalog.DbOpenForwardOnly
                ? FailDao(_database.Engine.ErrorBridge, 3267, PortableDaoErrorBridge.RecordsetFieldOnly)
                : FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        if (IsInvalid)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        // Index fields answer only Name, Attributes (dbDescending=1 else 0), CollectionIndex (0), FieldSize (3267),
        // and fail 3219 on all other members (r-dao-1b/indexfield-members-each, TableDefs.cs:1484-1509).
        if (_indexColumn is { } ic)
        {
            return frame.Member.DispId switch
            {
                PortableDaoTypeCatalog.DispIdFieldName => OkValue(OwnedVariant.FromText(_column!.Name)),
                PortableDaoTypeCatalog.DispIdFieldAttributes => OkValue(OwnedVariant.FromInt32(ic.Ascending ? 0 : 1)),
                PortableDaoTypeCatalog.DispIdFieldCollectionIndex => OkValue(OwnedVariant.FromInt16(0)),
                PortableDaoTypeCatalog.DispIdFieldFieldSize => FailDao(_database.Engine.ErrorBridge, 3267, PortableDaoErrorBridge.RecordsetFieldOnly),
                _ => FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation),
            };
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdFieldName:
                return OkValue(OwnedVariant.FromText(Name));

            case PortableDaoTypeCatalog.DispIdFieldType:
            {
                if (_dynamicField is not null)
                {
                    return OkValue(OwnedVariant.FromInt16(_dynamicField.DaoType));
                }
                int? daoType = ColumnFacts.DaoType(_column!);
                if (daoType is null)
                {
                    return FailRefusal("NotModelled.FieldDataType", $"Column '{_column!.Name}' native type {_column.TypeCode} has no mapped DAO DataTypeEnum.");
                }
                return OkValue(OwnedVariant.FromInt16(checked((short)daoType.Value)));
            }

            case PortableDaoTypeCatalog.DispIdFieldSize:
            {
                if (_dynamicField is not null)
                {
                    return OkValue(OwnedVariant.FromInt32(_dynamicField.Size));
                }
                int? size = PortableNativeValueCodec.ComputeFieldSize(_column!);
                if (size is null)
                {
                    return FailRefusal("NotModelled.FieldSize", $"Column '{_column!.Name}' native type {_column.TypeCode} has no mapped DAO Field.Size.");
                }
                return OkValue(OwnedVariant.FromInt32(size.Value));
            }

            case PortableDaoTypeCatalog.DispIdFieldAttributes:
            {
                if (_dynamicField is not null)
                {
                    return OkValue(OwnedVariant.FromInt32(_dynamicField.Attributes));
                }
                int? attr = PortableNativeValueCodec.ComputeReadOnlyFieldAttributes(_column!);
                if (attr is null)
                {
                    return FailRefusal("NotModelled.FieldAttributes", $"Field.Attributes of column '{_column!.Name}' is not recorded.");
                }
                return OkValue(OwnedVariant.FromInt32(attr.Value));
            }

            case PortableDaoTypeCatalog.DispIdFieldCollatingOrder:
                return OkValue(OwnedVariant.FromInt32(_dynamicField?.CollatingOrder ?? PortableNativeValueCodec.ComputeFieldCollatingOrder(_column!)));

            case PortableDaoTypeCatalog.DispIdFieldOrdinalPosition:
                if (_dynamicField is not null)
                {
                    return OkValue(OwnedVariant.FromInt16(checked((short)_dynamicField.Ordinal)));
                }
                // TableDef Field.OrdinalPosition is ColumnId; Recordset Field.OrdinalPosition is Ordinal (TableDefs.cs:1502).
                return OkValue(OwnedVariant.FromInt16(checked((short)(_recordset is null ? _column!.ColumnId : _column!.Ordinal))));

            case PortableDaoTypeCatalog.DispIdFieldCollectionIndex:
                // TableDef Field.CollectionIndex is always 0; Recordset Field.CollectionIndex is ordinal (TableDefs.cs:1506).
                return OkValue(OwnedVariant.FromInt16(checked((short)(_recordset is null ? 0 : _collectionIndex))));

            case PortableDaoTypeCatalog.DispIdFieldRequired:
                return OkValue(OwnedVariant.FromBoolean(ReadStoredBoolProperty("Required")));

            case PortableDaoTypeCatalog.DispIdFieldAllowZeroLength:
                return OkValue(OwnedVariant.FromBoolean(ReadStoredBoolProperty("AllowZeroLength")));

            case PortableDaoTypeCatalog.DispIdFieldSourceField:
                return OkValue(OwnedVariant.FromText(_dynamicField?.SourceField ?? _column!.Name));

            case PortableDaoTypeCatalog.DispIdFieldSourceTable:
                return OkValue(OwnedVariant.FromText(_dynamicField?.SourceTable ?? _entry!.Name));

            case PortableDaoTypeCatalog.DispIdFieldDataUpdatable:
                return OkValue(OwnedVariant.FromBoolean(_dynamicField?.DataUpdatable ?? false));

            case PortableDaoTypeCatalog.DispIdFieldValue when frame.InvokeKind == PortableInvokeKind.PropertyGet:
                return ReadCurrentValue();

            case PortableDaoTypeCatalog.DispIdFieldValue when frame.InvokeKind == PortableInvokeKind.PropertyPut:
                return WriteCurrentValue(frame.Arguments[0].Value);

            case PortableDaoTypeCatalog.DispIdFieldFieldSize:
            {
                if (_recordset is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3267, PortableDaoErrorBridge.RecordsetFieldOnly);
                }
                if (_dynamicField is not null)
                {
                    PortableServiceResult<int> dynSize = _recordset.GetDynamicFieldSize(_collectionIndex);
                    if (!dynSize.Succeeded)
                    {
                        _database.Engine.ErrorBridge.RecordFailure(dynSize.Failure!, DaoSourceName);
                        return PortableServiceResult.Fail<OwnedVariant?>(dynSize.Failure!);
                    }
                    return OkValue(OwnedVariant.FromInt32(dynSize.Value));
                }
                if (_column!.TypeCode is not (NativeTypes.Memo or NativeTypes.Ole))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3259, PortableDaoErrorBridge.InvalidFieldType);
                }
                BrowserOwnedValueReadResult read = _recordset.ReadOwnedColumn(_column);
                if (!read.Succeeded || read.Lease is null)
                {
                    return FailBrowser(_database.Engine.ErrorBridge, read.Failure!);
                }
                using (read.Lease)
                {
                    NativeValue val = read.Lease.Value;
                    int byteCount = val.Kind switch
                    {
                        NativeKind.Null => 0,
                        NativeKind.Text => (val.Text?.Length ?? 0) * 2,
                        NativeKind.LongBinary => val.Bytes?.Length ?? 0,
                        _ => 0,
                    };
                    return OkValue(OwnedVariant.FromInt32(byteCount));
                }
            }

            default:
                return FailRefusal("NotImplemented.FieldMember", $"Field.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>
/// Portable <c>DAO.Indexes</c> collection filtering hidden internal indexes (primary-side FK <c>RelatedTableType == 1</c>
/// and <c>ExtendedFlags &amp; 0x02</c>) and sorting deterministically (<c>FMT1-INDEX-ENUM</c>, <c>TableDefs.cs:1216-1300</c>).
/// </summary>
public sealed class PortableDaoIndexes : PortableDaoObjectBase
{
    private readonly Lock _gate = new();
    private readonly PortableDaoDatabase _database;
    private readonly PortableDaoObjectBase _owner;
    private readonly CatalogEntry _entry;
    private readonly TableDefinition _tableDef;
    private readonly LogicalIndex[] _visibleIndexes;
    private readonly PortableDaoIndex?[] _cache;
    private readonly Action<PortableDaoIndexes> _onReleaseCache;
    private long _version = 1;

    internal PortableDaoIndexes(
        PortableDaoDatabase database,
        PortableDaoObjectBase owner,
        CatalogEntry entry,
        TableDefinition tableDef,
        Action<PortableDaoIndexes> onFinalRelease)
        : base(
            database.Runtime,
            PortableDaoTypeCatalog.IidIndexes,
            [PortableDaoTypeCatalog.IidDynaCollection, PortableDaoTypeCatalog.IidCollection],
            "DAO.Indexes")
    {
        _database = database;
        _owner = owner;
        _entry = entry;
        _tableDef = tableDef;
        _visibleIndexes = FilterAndSortVisibleIndexes(tableDef, database.Reader.Descriptor.IndexDescriptor);
        _cache = new PortableDaoIndex?[_visibleIndexes.Length];
        _onReleaseCache = onFinalRelease;
        owner.AddRef();
    }

    private static LogicalIndex[] FilterAndSortVisibleIndexes(TableDefinition tableDef, IndexDescriptorRules rules)
    {
        List<LogicalIndex> visible = [];
        foreach (LogicalIndex li in tableDef.LogicalIndexes)
        {
            // Hide primary-side FK shadow indexes (RelatedTableType == 1) and hidden physical trees (ExtendedFlags & 0x02).
            if (li.IndexType == rules.ForeignKeyType && li.RelatedTableType == 1)
            {
                continue;
            }
            PhysicalIndex? phys = tableDef.PhysicalOf(li);
            if (phys is not null && (phys.ExtendedFlags & 0x02) != 0)
            {
                continue;
            }
            visible.Add(li);
        }
        visible.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return [.. visible];
    }

    private PortableDaoIndex GetOrCreateIndex(int ordinal)
    {
        lock (_gate)
        {
            if (_cache[ordinal] is { RefCount: > 0 } existing)
            {
                existing.AddRef();
                return existing;
            }
            PortableDaoIndex created = new(_database, this, _entry, _tableDef, _visibleIndexes[ordinal], ordinal);
            _cache[ordinal] = created;
            return created;
        }
    }

    internal void ClearIndexCache(int ordinal, PortableDaoIndex index)
    {
        lock (_gate)
        {
            if (ordinal >= 0 && ordinal < _cache.Length && ReferenceEquals(_cache[ordinal], index))
            {
                _cache[ordinal] = null;
            }
        }
    }

    protected override void OnFinalReleaseCore()
    {
        _onReleaseCache(this);
        base.OnFinalReleaseCore();
        _owner.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (_database.IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdCollectionCount:
                return OkValue(OwnedVariant.FromInt16(checked((short)_visibleIndexes.Length)));

            case PortableDaoTypeCatalog.DispIdCollectionRefresh:
                _version++;
                return OkVoid();

            case PortableDaoTypeCatalog.DispIdItem:
            {
                OwnedVariant key = frame.Arguments[0].Value;
                int foundIndex = -1;
                if (PortableNativeValueCodec.TryReadString(key, out string name))
                {
                    for (int i = 0; i < _visibleIndexes.Length; i++)
                    {
                        if (string.Equals(_visibleIndexes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            foundIndex = i;
                            break;
                        }
                    }
                }
                else if (PortableNativeValueCodec.TryReadInt32(key, out int idx))
                {
                    if (idx >= 0 && idx < _visibleIndexes.Length)
                    {
                        foundIndex = idx;
                    }
                }
                else
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                if (foundIndex < 0)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3265, PortableDaoErrorBridge.ItemNotFound);
                }

                return OkHandle(GetOrCreateIndex(foundIndex).Handle);
            }

            case PortableDaoTypeCatalog.DispIdCollectionNewEnum:
            {
                PortableEnumVariant enumerator = PortableEnumVariant.CreateFromProducer(
                    _visibleIndexes.Length,
                    (index, _) =>
                    {
                        if (_database.CreateBrokerLossFailure(DaoSourceName) is { } enumBrokerFault)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(enumBrokerFault);
                        }
                        if (_database.IsClosed)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(
                                PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid));
                        }
                        PortableDaoIndex ix = GetOrCreateIndex(index);
                        return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(unchecked((int)ix.Handle.Address)));
                    },
                    Runtime.TypeLibrary.Provenance,
                    PortableEnumerationPolicy.LiveVersioned,
                    liveVersionProvider: () => _database.IsFaulted ? _version : (_database.IsClosed ? -1 : _version));
                PortableDaoEnumeratorObject wrapper = new(Runtime, this, enumerator, () => _database.CreateBrokerLossFailure(DaoSourceName));
                return OkHandle(wrapper.Handle);
            }

            case PortableDaoTypeCatalog.DispIdDynaAppend:
            case PortableDaoTypeCatalog.DispIdDynaDelete:
                return FailRefusal("NotImplemented.BrowserReadOnlyMutation", $"Indexes.{frame.Member.Name} is not admitted on read-only browser sessions.");

            default:
                return FailRefusal("NotImplemented.IndexesMember", $"Indexes.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>Portable <c>DAO.Index</c> (<c>_Index</c>) exposing real <see cref="LogicalIndex"/> and <see cref="PhysicalIndex"/> metadata.</summary>
public sealed class PortableDaoIndex : PortableDaoObjectBase
{
    private readonly Lock _gate = new();
    private readonly PortableDaoDatabase _database;
    private readonly PortableDaoIndexes _owner;
    private readonly CatalogEntry _entry;
    private readonly TableDefinition _tableDef;
    private readonly LogicalIndex _logical;
    private readonly PhysicalIndex? _physical;
    private readonly int _ordinal;
    private PortableDaoFields? _indexFieldsCache;

    internal PortableDaoIndex(
        PortableDaoDatabase database,
        PortableDaoIndexes owner,
        CatalogEntry entry,
        TableDefinition tableDef,
        LogicalIndex logical,
        int ordinal)
        : base(database.Runtime, PortableDaoTypeCatalog.IidIndex, [PortableDaoTypeCatalog.IidDao], "DAO.Index")
    {
        _database = database;
        _owner = owner;
        _entry = entry;
        _tableDef = tableDef;
        _logical = logical;
        _physical = tableDef.PhysicalOf(logical);
        _ordinal = ordinal;
        owner.AddRef();
    }

    public string Name => _logical.Name;

    private void ClearIndexFieldsCache(PortableDaoFields fields)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_indexFieldsCache, fields))
            {
                _indexFieldsCache = null;
            }
        }
    }

    protected override void OnFinalReleaseCore()
    {
        _owner.ClearIndexCache(_ordinal, this);
        base.OnFinalReleaseCore();
        _owner.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (_database.IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        IndexDescriptorRules rules = _database.Reader.Descriptor.IndexDescriptor;
        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdIndexName:
                return OkValue(OwnedVariant.FromText(_logical.Name));

            case PortableDaoTypeCatalog.DispIdIndexPrimary:
                return OkValue(OwnedVariant.FromBoolean(_logical.IndexType == rules.PrimaryKeyType));

            case PortableDaoTypeCatalog.DispIdIndexForeign:
                return OkValue(OwnedVariant.FromBoolean(_logical.IndexType == rules.ForeignKeyType));

            case PortableDaoTypeCatalog.DispIdIndexUnique:
                return OkValue(OwnedVariant.FromBoolean(_physical?.Unique(rules) ?? false));

            case PortableDaoTypeCatalog.DispIdIndexRequired:
                return OkValue(OwnedVariant.FromBoolean(_physical?.Required(rules) ?? false));

            case PortableDaoTypeCatalog.DispIdIndexIgnoreNulls:
                return OkValue(OwnedVariant.FromBoolean(_physical?.IgnoreNulls(rules) ?? false));

            case PortableDaoTypeCatalog.DispIdIndexClustered:
                return OkValue(OwnedVariant.FromBoolean(false));

            case PortableDaoTypeCatalog.DispIdIndexDistinctCount:
                return OkValue(OwnedVariant.FromInt32(unchecked((int)(_physical?.UniqueEntryCount ?? 0u))));

            case PortableDaoTypeCatalog.DispIdIndexFields:
            {
                lock (_gate)
                {
                    if (_indexFieldsCache is { RefCount: > 0 } existing)
                    {
                        existing.AddRef();
                        return OkHandle(existing.Handle);
                    }
                    List<ColumnDescriptor> cols = [];
                    List<IndexColumn> idxCols = [];
                    if (_physical is not null)
                    {
                        foreach (IndexColumn ic in _physical.Columns)
                        {
                            ColumnDescriptor? col = _tableDef.Columns.FirstOrDefault(c => c.PhysicalNumber == ic.PhysicalNumber);
                            if (col is not null)
                            {
                                cols.Add(col);
                                idxCols.Add(ic);
                            }
                        }
                    }
                    PortableDaoFields created = new(
                        _database,
                        this,
                        _entry,
                        cols,
                        recordset: null,
                        indexColumns: idxCols,
                        onFinalRelease: ClearIndexFieldsCache);
                    _indexFieldsCache = created;
                    return OkHandle(created.Handle);
                }
            }

            default:
                return FailRefusal("NotImplemented.IndexMember", $"Index.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>
/// Portable read-only <c>DAO.Recordset</c> wrapping <see cref="BrowserTableCursor"/> (table-type) or
/// <see cref="BrowserPopulationCursor"/> (dynaset/snapshot/forward-only) over <c>W-04/browser-reader-cursor</c>
/// (<c>W-08/portable-caller</c>, <c>WASM-DIRECT</c>, <c>T-INT-59</c>, <c>T-PLAT-04</c>).
/// </summary>
public sealed class PortableDaoRecordset : PortableDaoObjectBase
{
    private readonly Lock _gate = new();
    private readonly PortableDaoDatabase _database;
    private readonly CatalogEntry? _entry;
    private readonly short _recordsetType;
    private readonly BrowserTableCursor? _tableCursor;
    private readonly BrowserPopulationCursor? _populationCursor;
    private readonly IBrowserQueryWriteCursor? _queryWriteCursor;
    private PortableDaoFields? _fieldsCache;
    private PortableDaoIndexes? _indexesCache;
    private SupervisorFailureRecord? _brokerLossFailure;
    private int _closed;

    internal PortableDaoRecordset(
        PortableDaoDatabase database,
        CatalogEntry entry,
        short recordsetType,
        BrowserTableCursor? tableCursor,
        BrowserPopulationCursor? populationCursor)
        : base(database.Runtime, PortableDaoTypeCatalog.IidRecordset, [PortableDaoTypeCatalog.IidDao], "DAO.Recordset")
    {
        _database = database;
        _entry = entry;
        _recordsetType = recordsetType;
        _tableCursor = tableCursor;
        _populationCursor = populationCursor;
        _queryWriteCursor = null;
        database.AddRef();
    }

    internal PortableDaoRecordset(
        PortableDaoDatabase database,
        IBrowserQueryWriteCursor queryWriteCursor)
        : base(database.Runtime, PortableDaoTypeCatalog.IidRecordset, [PortableDaoTypeCatalog.IidDao], "DAO.Recordset")
    {
        _database = database;
        _entry = null;
        _recordsetType = queryWriteCursor.RecordsetType;
        _tableCursor = null;
        _populationCursor = null;
        _queryWriteCursor = queryWriteCursor;
        database.AddRef();
    }

    public string Name => _queryWriteCursor?.SourceName ?? _entry!.Name;
    public short RecordsetType => _recordsetType;
    public TableDefinition? Table => _tableCursor?.Table ?? _populationCursor?.Table ?? _queryWriteCursor?.UnderlyingTable;
    public IBrowserQueryWriteCursor? QueryWriteCursor => _queryWriteCursor;
    public bool Updatable => _queryWriteCursor?.Updatable ?? false;
    public short EditMode => _queryWriteCursor?.EditMode ?? 0;
    public bool Bof => _queryWriteCursor?.Bof ?? _tableCursor?.Bof ?? _populationCursor!.Bof;
    public bool Eof => _queryWriteCursor?.Eof ?? _tableCursor?.Eof ?? _populationCursor!.Eof;
    public long RecordCount => _queryWriteCursor?.RecordCount ?? _tableCursor?.RecordCount ?? _populationCursor!.RecordCount;
    public int SpillBackingsUsed => _queryWriteCursor?.SpillBackingsUsed ?? 0;
    public long SpillBytesWritten => _queryWriteCursor?.SpillBytesWritten ?? 0;
    public bool IsFaulted => Volatile.Read(ref _brokerLossFailure) is not null || _database.IsFaulted;
    public SupervisorFailureRecord? BrokerLossFailure => Volatile.Read(ref _brokerLossFailure) ?? _database.BrokerLossFailure;
    public bool IsClosed => Volatile.Read(ref _closed) != 0 || _database.IsClosed || (_queryWriteCursor?.IsClosed ?? false);

    public int FieldCount => _queryWriteCursor is not null ? _queryWriteCursor.Fields.Count : Table!.Columns.Count;

    public PortableServiceFailure? MoveFirst() => RunCursorAction(() => _queryWriteCursor is not null ? _queryWriteCursor.MoveFirst() : MapMoveToFailure(_tableCursor is not null ? _tableCursor.MoveFirst() : _populationCursor!.MoveFirst()));
    public PortableServiceFailure? MoveLast() => RunCursorAction(() => _queryWriteCursor is not null ? _queryWriteCursor.MoveLast() : MapMoveToFailure(_tableCursor is not null ? _tableCursor.MoveLast() : _populationCursor!.MoveLast()));
    public PortableServiceFailure? MoveNext() => RunCursorAction(() => _queryWriteCursor is not null ? _queryWriteCursor.MoveNext() : MapMoveToFailure(_tableCursor is not null ? _tableCursor.MoveNext() : _populationCursor!.MoveNext()));
    public PortableServiceFailure? MovePrevious() => RunCursorAction(() => _queryWriteCursor is not null ? _queryWriteCursor.MovePrevious() : MapMoveToFailure(_tableCursor is not null ? _tableCursor.MovePrevious() : _populationCursor!.MovePrevious()));

    public PortableServiceFailure? AddNew() => RunCursorAction(() => _queryWriteCursor is not null
        ? _queryWriteCursor.AddNew()
        : PortableDaoErrorBridge.MakeDaoFailure(3027, DaoSourceName, PortableDaoErrorBridge.ReadOnlyObject));

    public PortableServiceFailure? Edit() => RunCursorAction(() => _queryWriteCursor is not null
        ? _queryWriteCursor.Edit()
        : PortableDaoErrorBridge.MakeDaoFailure(3027, DaoSourceName, PortableDaoErrorBridge.ReadOnlyObject));

    public PortableServiceFailure? Update(int updateType = 1, bool force = false) => RunCursorAction(() => _queryWriteCursor is not null
        ? _queryWriteCursor.Update(updateType, force)
        : PortableDaoErrorBridge.MakeDaoFailure(3020, DaoSourceName, PortableDaoErrorBridge.UpdateWithoutAddNewOrEdit));

    public PortableServiceFailure? CancelUpdate() => RunCursorAction(() => _queryWriteCursor is not null
        ? _queryWriteCursor.CancelUpdate()
        : PortableDaoErrorBridge.MakeDaoFailure(3020, DaoSourceName, PortableDaoErrorBridge.UpdateWithoutAddNewOrEdit));

    public PortableServiceFailure? Delete() => RunCursorAction(() => _queryWriteCursor is not null
        ? _queryWriteCursor.Delete()
        : PortableDaoErrorBridge.MakeDaoFailure(3027, DaoSourceName, PortableDaoErrorBridge.ReadOnlyObject));

    public PortableServiceResult<OwnedVariant?> ReadFieldValue(int ordinal)
    {
        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }
        if (IsClosed)
        {
            PortableServiceFailure closed = PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid);
            _database.Engine.ErrorBridge.RecordFailure(closed, DaoSourceName);
            return PortableServiceResult.Fail<OwnedVariant?>(closed);
        }
        if (ordinal < 0 || ordinal >= FieldCount)
        {
            PortableServiceFailure nf = PortableDaoErrorBridge.MakeDaoFailure(3265, DaoSourceName, PortableDaoErrorBridge.ItemNotFound);
            _database.Engine.ErrorBridge.RecordFailure(nf, DaoSourceName);
            return PortableServiceResult.Fail<OwnedVariant?>(nf);
        }
        if (_queryWriteCursor is not null)
        {
            PortableServiceResult<OwnedVariant?> res = _queryWriteCursor.ReadField(ordinal);
            if (!res.Succeeded && res.Failure is not null)
            {
                _database.Engine.ErrorBridge.RecordFailure(res.Failure, DaoSourceName);
            }
            return res;
        }
        PortableDaoFields fields = GetOrCreateFields();
        try
        {
            PortableDaoField f = fields.GetOrCreateField(ordinal);
            try
            {
                return f.ReadCurrentValue();
            }
            finally
            {
                f.Release();
            }
        }
        finally
        {
            fields.Release();
        }
    }

    public PortableServiceResult<OwnedVariant?> ReadFieldValue(string fieldName)
    {
        int idx = FindFieldIndex(fieldName);
        if (idx < 0)
        {
            PortableServiceFailure nf = PortableDaoErrorBridge.MakeDaoFailure(3265, DaoSourceName, PortableDaoErrorBridge.ItemNotFound);
            _database.Engine.ErrorBridge.RecordFailure(nf, DaoSourceName);
            return PortableServiceResult.Fail<OwnedVariant?>(nf);
        }
        return ReadFieldValue(idx);
    }

    public PortableServiceFailure? WriteFieldValue(int ordinal, OwnedVariant value)
    {
        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return brokerFault;
        }
        if (IsClosed)
        {
            PortableServiceFailure closed = PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid);
            _database.Engine.ErrorBridge.RecordFailure(closed, DaoSourceName);
            return closed;
        }
        if (ordinal < 0 || ordinal >= FieldCount)
        {
            PortableServiceFailure nf = PortableDaoErrorBridge.MakeDaoFailure(3265, DaoSourceName, PortableDaoErrorBridge.ItemNotFound);
            _database.Engine.ErrorBridge.RecordFailure(nf, DaoSourceName);
            return nf;
        }
        PortableServiceFailure? fail = WriteField(ordinal, value);
        if (fail is not null)
        {
            _database.Engine.ErrorBridge.RecordFailure(fail, "DAO.Field");
        }
        return fail;
    }

    public PortableServiceFailure? WriteFieldValue(string fieldName, OwnedVariant value)
    {
        int idx = FindFieldIndex(fieldName);
        if (idx < 0)
        {
            PortableServiceFailure nf = PortableDaoErrorBridge.MakeDaoFailure(3265, DaoSourceName, PortableDaoErrorBridge.ItemNotFound);
            _database.Engine.ErrorBridge.RecordFailure(nf, DaoSourceName);
            return nf;
        }
        return WriteFieldValue(idx, value);
    }

    private int FindFieldIndex(string fieldName)
    {
        if (_queryWriteCursor is not null)
        {
            IReadOnlyList<BrowserRecordsetFieldInfo> fields = _queryWriteCursor.Fields;
            for (int i = 0; i < fields.Count; i++)
            {
                if (string.Equals(fields[i].Name, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }
        TableDefinition t = Table!;
        for (int i = 0; i < t.Columns.Count; i++)
        {
            if (string.Equals(t.Columns[i].Name, fieldName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private PortableServiceFailure? RunCursorAction(Func<PortableServiceFailure?> action)
    {
        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return brokerFault;
        }
        if (IsClosed)
        {
            PortableServiceFailure closed = PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid);
            _database.Engine.ErrorBridge.RecordFailure(closed, DaoSourceName);
            return closed;
        }
        PortableServiceFailure? fail = action();
        if (fail is not null)
        {
            _database.Engine.ErrorBridge.RecordFailure(fail, DaoSourceName);
        }
        return fail;
    }

    private PortableServiceFailure? MapMoveToFailure(BrowserMoveResult move)
    {
        if (!move.Succeeded)
        {
            return PortableDaoErrorBridge.FromBrowserReaderFailure(move.Failure!, DaoSourceName);
        }
        return move.Outcome switch
        {
            MoveOutcome.Moved or MoveOutcome.ReachedBoundary => null,
            MoveOutcome.NoCurrentRecord => PortableDaoErrorBridge.MakeDaoFailure(3021, DaoSourceName, PortableDaoErrorBridge.NoCurrentRecord),
            MoveOutcome.NotSupported => PortableDaoErrorBridge.MakeDaoFailure(3219, DaoSourceName, PortableDaoErrorBridge.InvalidOperation),
            _ => PortableDaoErrorBridge.MakeRefusal("NotModelled.MoveOutcome", $"MoveOutcome '{move.Outcome}' is not modelled.", DaoSourceName),
        };
    }

    internal PortableServiceResult<OwnedVariant?> ReadDynamicField(int ordinal) =>
        _queryWriteCursor!.ReadField(ordinal);

    internal PortableServiceResult<int> GetDynamicFieldSize(int ordinal) =>
        _queryWriteCursor!.GetFieldSize(ordinal);

    internal PortableServiceFailure? WriteField(int ordinal, OwnedVariant value) =>
        _queryWriteCursor is not null
            ? _queryWriteCursor.WriteField(ordinal, value)
            : PortableDaoErrorBridge.MakeDaoFailure(3027, "DAO.Field", PortableDaoErrorBridge.ReadOnlyObject);

    internal PortableServiceFailure? CreateBrokerLossFailure(string source)
    {
        SupervisorFailureRecord? record = BrokerLossFailure;
        if (record is null)
        {
            return null;
        }
        string code = record.SelectedExit == BrowserFailureExitKind.ReturnError
            ? "BrowserRead.BrokerLossReturnError"
            : "BrowserRead.BrokerCohortAbandoned";
        return new PortableServiceFailure(PortableHResults.E_FAIL, code, record.Detail, Source: source);
    }

    internal BrowserOwnedValueReadResult ReadOwnedColumn(ColumnDescriptor column) =>
        _tableCursor is not null
            ? _tableCursor.ReadOwnedValue(column)
            : _populationCursor!.ReadOwnedValue(column);

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _tableCursor?.Close();
            _populationCursor?.Close();
            _queryWriteCursor?.Close();
            _database.UntrackRecordset(this);
        }
    }

    internal void CloseFromDatabase()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _tableCursor?.Close();
            _populationCursor?.Close();
            _queryWriteCursor?.Close();
        }
    }

    internal void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        Interlocked.CompareExchange(ref _brokerLossFailure, failureRecord, null);
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _tableCursor?.Close();
            _populationCursor?.Close();
            _queryWriteCursor?.FaultFromBrokerLoss(failureRecord);
        }
    }

    private PortableDaoFields GetOrCreateFields()
    {
        lock (_gate)
        {
            if (_fieldsCache is { RefCount: > 0 } existing)
            {
                existing.AddRef();
                return existing;
            }
            PortableDaoFields created = _queryWriteCursor is not null
                ? new PortableDaoFields(_database, this, _queryWriteCursor.Fields, ClearFieldsCache)
                : new PortableDaoFields(
                    _database,
                    this,
                    _entry!,
                    Table!.Columns,
                    recordset: this,
                    indexColumns: null,
                    onFinalRelease: ClearFieldsCache);
            _fieldsCache = created;
            return created;
        }
    }

    private void ClearFieldsCache(PortableDaoFields fields)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_fieldsCache, fields))
            {
                _fieldsCache = null;
            }
        }
    }

    private void ClearIndexesCache(PortableDaoIndexes indexes)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_indexesCache, indexes))
            {
                _indexesCache = null;
            }
        }
    }

    protected override void OnFinalReleaseCore()
    {
        Close();
        base.OnFinalReleaseCore();
        _database.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (frame.Member.DispId == PortableDaoTypeCatalog.DispIdRecordsetClose)
        {
            Close();
            return OkVoid();
        }

        if (CreateBrokerLossFailure(DaoSourceName) is { } brokerFault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(brokerFault);
        }

        if (IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        if (_queryWriteCursor is { } qwc)
        {
            return InvokeQueryWriteMemberCore(frame, qwc);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdRecordsetName:
                return OkValue(OwnedVariant.FromText(_entry!.Name));

            case PortableDaoTypeCatalog.DispIdRecordsetType:
                return OkValue(OwnedVariant.FromInt16(_recordsetType));

            case PortableDaoTypeCatalog.DispIdRecordsetBof:
                return OkValue(OwnedVariant.FromBoolean(_tableCursor?.Bof ?? _populationCursor!.Bof));

            case PortableDaoTypeCatalog.DispIdRecordsetEof:
                return OkValue(OwnedVariant.FromBoolean(_tableCursor?.Eof ?? _populationCursor!.Eof));

            case PortableDaoTypeCatalog.DispIdRecordsetNoMatch:
                return OkValue(OwnedVariant.FromBoolean(_tableCursor?.NoMatch ?? _populationCursor!.NoMatch));

            case PortableDaoTypeCatalog.DispIdRecordsetRecordCount:
            {
                // r-cursor-1/pos-empty-singleton (Recordset.cs:30): non-empty ForwardOnly at EOF reports -1.
                if (_populationCursor is { ForwardOnly: true } fwd && fwd.Eof && fwd.RecordCount > 0)
                {
                    return OkValue(OwnedVariant.FromInt32(-1));
                }
                return OkValue(OwnedVariant.FromInt32(checked((int)(_tableCursor?.RecordCount ?? _populationCursor!.RecordCount))));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetBookmarkable:
                return OkValue(OwnedVariant.FromBoolean(_recordsetType != PortableDaoTypeCatalog.DbOpenForwardOnly));

            case PortableDaoTypeCatalog.DispIdRecordsetUpdatable:
                return OkValue(OwnedVariant.FromBoolean(false));

            case PortableDaoTypeCatalog.DispIdRecordsetEditMode:
                return OkValue(OwnedVariant.FromInt16(0));

            case PortableDaoTypeCatalog.DispIdRecordsetFields:
                return OkHandle(GetOrCreateFields().Handle);

            case PortableDaoTypeCatalog.DispIdRecordsetIndexes:
                if (_tableCursor is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                lock (_gate)
                {
                    if (_indexesCache is { RefCount: > 0 } existing)
                    {
                        existing.AddRef();
                        return OkHandle(existing.Handle);
                    }
                    PortableDaoIndexes created = new(_database, this, _entry!, Table!, ClearIndexesCache);
                    _indexesCache = created;
                    return OkHandle(created.Handle);
                }

            case PortableDaoTypeCatalog.DispIdRecordsetIndex when frame.InvokeKind == PortableInvokeKind.PropertyGet:
                if (_tableCursor is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                return OkValue(OwnedVariant.FromText(_tableCursor.Index?.Name ?? string.Empty));

            case PortableDaoTypeCatalog.DispIdRecordsetIndex when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (_tableCursor is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string indexName))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }
                BrowserIndexResult setRes = _tableCursor.SetIndex(string.IsNullOrEmpty(indexName) ? null : indexName);
                if (!setRes.Succeeded)
                {
                    return setRes.Refusal == IndexRefusal.UnknownIndex
                        ? FailDao(_database.Engine.ErrorBridge, 3800, PortableDaoErrorBridge.NotAnIndex(indexName))
                        : FailBrowser(_database.Engine.ErrorBridge, setRes.Failure!);
                }
                return OkVoid();
            }

            case PortableDaoTypeCatalog.DispIdRecordsetBookmark when frame.InvokeKind == PortableInvokeKind.PropertyGet:
            {
                if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                BrowserBookmarkResult bm = _tableCursor is not null ? _tableCursor.GetBookmark() : _populationCursor!.GetBookmark();
                if (!bm.Succeeded || bm.Bookmark is null)
                {
                    return FailBrowser(_database.Engine.ErrorBridge, bm.Failure!);
                }
                return OkValue(ByteSafeArrayProjection.FromBytes(bm.Bookmark).ToOwnedVariant());
            }

            case PortableDaoTypeCatalog.DispIdRecordsetBookmark when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                OwnedVariant bmArg = frame.Arguments[0].Value;
                // r-cursor-1/id-bookmark-shape (Recordset.cs:2800-2811): empty BSTR "" is a no-op; non-array fails 3421.
                if (bmArg.Type == VarType.Bstr && PortableNativeValueCodec.TryReadString(bmArg, out string s) && s.Length == 0)
                {
                    return OkVoid();
                }
                if (!PortableNativeValueCodec.TryReadByteArray(bmArg, out byte[] bmBytes))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3421, PortableDaoErrorBridge.ConversionError);
                }
                BrowserOperationOutcome setBm = _tableCursor is not null ? _tableCursor.SetBookmark(bmBytes) : _populationCursor!.SetBookmark(bmBytes);
                if (!setBm.Succeeded)
                {
                    return FailBrowser(_database.Engine.ErrorBridge, setBm.Failure!);
                }
                return OkVoid();
            }

            case PortableDaoTypeCatalog.DispIdRecordsetPercentPosition when frame.InvokeKind == PortableInvokeKind.PropertyGet:
            {
                if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                BrowserPercentResult pct = _tableCursor is not null ? _tableCursor.GetPercentPosition() : _populationCursor!.GetPercentPosition();
                if (!pct.Succeeded || pct.Percent is null)
                {
                    return FailBrowser(_database.Engine.ErrorBridge, pct.Failure!);
                }
                return OkValue(OwnedVariant.FromSingle(pct.Percent.Value));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetPercentPosition when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                if (!PortableNativeValueCodec.TryReadSingle(frame.Arguments[0].Value, out float pct))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3421, PortableDaoErrorBridge.ConversionError);
                }
                BrowserOperationOutcome setPct = _tableCursor is not null ? _tableCursor.SetPercentPosition(pct) : _populationCursor!.SetPercentPosition(pct);
                if (!setPct.Succeeded)
                {
                    return FailBrowser(_database.Engine.ErrorBridge, setPct.Failure!);
                }
                return OkVoid();
            }

            case PortableDaoTypeCatalog.DispIdRecordsetAbsolutePosition when frame.InvokeKind == PortableInvokeKind.PropertyGet:
            {
                if (_tableCursor is not null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                return OkValue(OwnedVariant.FromInt32(_populationCursor!.AbsolutePosition ?? -1));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetAbsolutePosition when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (_tableCursor is not null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[0].Value, out int target))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3421, PortableDaoErrorBridge.ConversionError);
                }
                BrowserOperationOutcome setAbs = _populationCursor!.SetAbsolutePosition(target);
                if (!setAbs.Succeeded)
                {
                    return FailBrowser(_database.Engine.ErrorBridge, setAbs.Failure!);
                }
                return OkVoid();
            }

            case PortableDaoTypeCatalog.DispIdRecordsetMoveFirst:
                return HandleMove(_tableCursor is not null ? _tableCursor.MoveFirst() : _populationCursor!.MoveFirst());

            case PortableDaoTypeCatalog.DispIdRecordsetMoveLast:
                return HandleMove(_tableCursor is not null ? _tableCursor.MoveLast() : _populationCursor!.MoveLast());

            case PortableDaoTypeCatalog.DispIdRecordsetMoveNext:
                return HandleMove(_tableCursor is not null ? _tableCursor.MoveNext() : _populationCursor!.MoveNext());

            case PortableDaoTypeCatalog.DispIdRecordsetMovePrevious:
                return HandleMove(_tableCursor is not null ? _tableCursor.MovePrevious() : _populationCursor!.MovePrevious());

            case PortableDaoTypeCatalog.DispIdRecordsetMove:
            {
                if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[0].Value, out int rows))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }
                if (!frame.Arguments[1].WasOmitted && !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[1].Value))
                {
                    OwnedVariant startArg = frame.Arguments[1].Value;
                    // r-cursor-1b/move-start-bookmark (Recordset.cs:2647): Null, "" and empty byte[0] are treated as omitted.
                    bool treatAsOmitted = startArg.Type == VarType.Null ||
                        (startArg.Type == VarType.Bstr && PortableNativeValueCodec.TryReadString(startArg, out string sb) && sb.Length == 0) ||
                        (PortableNativeValueCodec.TryReadByteArray(startArg, out byte[] emptyCheck) && emptyCheck.Length == 0);
                    if (!treatAsOmitted)
                    {
                        if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                        {
                            return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                        }
                        if (!PortableNativeValueCodec.TryReadByteArray(startArg, out byte[] startBm))
                        {
                            return FailDao(_database.Engine.ErrorBridge, 3159, PortableDaoErrorBridge.InvalidBookmark);
                        }
                        BrowserOperationOutcome bmRes = _tableCursor is not null ? _tableCursor.SetBookmark(startBm) : _populationCursor!.SetBookmark(startBm);
                        if (!bmRes.Succeeded)
                        {
                            return FailBrowser(_database.Engine.ErrorBridge, bmRes.Failure!);
                        }
                    }
                }
                return HandleMove(_tableCursor is not null ? _tableCursor.Move(rows) : _populationCursor!.Move(rows));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetSeek:
                return HandleSeek(frame);

            case PortableDaoTypeCatalog.DispIdRecordsetCollect:
            {
                OwnedVariant key = frame.Arguments[0].Value;
                int foundIndex = -1;
                if (PortableNativeValueCodec.TryReadString(key, out string fieldName))
                {
                    for (int i = 0; i < Table!.Columns.Count; i++)
                    {
                        if (string.Equals(Table.Columns[i].Name, fieldName, StringComparison.OrdinalIgnoreCase))
                        {
                            foundIndex = i;
                            break;
                        }
                    }
                }
                else if (PortableNativeValueCodec.TryReadInt32(key, out int idx))
                {
                    // r-def-cursor-dao/recordset-collect-member (Recordset.cs:1586): out-of-range int fails 3265, not 3001.
                    if (idx >= 0 && idx < Table!.Columns.Count)
                    {
                        foundIndex = idx;
                    }
                }
                else
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                if (foundIndex < 0)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3265, PortableDaoErrorBridge.ItemNotFound);
                }

                PortableDaoFields fields = GetOrCreateFields();
                try
                {
                    PortableDaoField field = fields.GetOrCreateField(foundIndex);
                    try
                    {
                        return field.ReadCurrentValue();
                    }
                    finally
                    {
                        field.Release();
                    }
                }
                finally
                {
                    fields.Release();
                }
            }

            case PortableDaoTypeCatalog.DispIdRecordsetClone:
            {
                if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                if (_tableCursor is not null)
                {
                    BrowserTableCursorOpenResult cloned = _tableCursor.Clone();
                    if (!cloned.Succeeded || cloned.Cursor is null)
                    {
                        return FailBrowser(_database.Engine.ErrorBridge, cloned.Failure!);
                    }
                    PortableDaoRecordset cloneRs = new(_database, _entry!, _recordsetType, cloned.Cursor, populationCursor: null);
                    _database.TrackClonedRecordset(cloneRs);
                    return OkHandle(cloneRs.Handle);
                }
                else
                {
                    BrowserPopulationCursorOpenResult cloned = _populationCursor!.Clone();
                    if (!cloned.Succeeded || cloned.Cursor is null)
                    {
                        return FailBrowser(_database.Engine.ErrorBridge, cloned.Failure!);
                    }
                    PortableDaoRecordset cloneRs = new(_database, _entry!, _recordsetType, tableCursor: null, cloned.Cursor);
                    _database.TrackClonedRecordset(cloneRs);
                    return OkHandle(cloneRs.Handle);
                }
            }

            case PortableDaoTypeCatalog.DispIdRecordsetUpdate:
                // Recordset.cs:401 (r-cursor-1b/option-readonly-write): Update without AddNew or Edit fails DAO 3020.
                return FailDao(_database.Engine.ErrorBridge, 3020, PortableDaoErrorBridge.UpdateWithoutAddNewOrEdit);

            case PortableDaoTypeCatalog.DispIdRecordsetEdit:
            case PortableDaoTypeCatalog.DispIdRecordsetAddNew:
            case PortableDaoTypeCatalog.DispIdRecordsetDelete:
                return FailDao(_database.Engine.ErrorBridge, 3027, PortableDaoErrorBridge.ReadOnlyObject);

            default:
                return FailRefusal("NotImplemented.RecordsetMember", $"Recordset.{frame.Member.Name} is not implemented.");
        }
    }

    private PortableServiceResult<OwnedVariant?> HandleMove(BrowserMoveResult move)
    {
        if (!move.Succeeded)
        {
            return FailBrowser(_database.Engine.ErrorBridge, move.Failure!);
        }
        return move.Outcome switch
        {
            MoveOutcome.Moved or MoveOutcome.ReachedBoundary => OkVoid(),
            MoveOutcome.NoCurrentRecord => FailDao(_database.Engine.ErrorBridge, 3021, PortableDaoErrorBridge.NoCurrentRecord),
            MoveOutcome.NotSupported => FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation),
            _ => FailRefusal("NotModelled.MoveOutcome", $"MoveOutcome '{move.Outcome}' is not modelled."),
        };
    }

    private PortableServiceResult<OwnedVariant?> HandleSeek(PortableCallFrame frame)
    {
        if (_tableCursor is null)
        {
            return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
        }

        // ACE validates comparison operator (3001) BEFORE NoCurrentIndex (3019) (Recordset.cs:672-688).
        if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string opText) ||
            !PortableNativeValueCodec.TryParseSeekOperator(opText, out SeekOperator op))
        {
            return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
        }

        if (_tableCursor.Index is not { } currentIndex)
        {
            return FailDao(_database.Engine.ErrorBridge, 3019, PortableDaoErrorBridge.NoCurrentIndex);
        }

        PhysicalIndex? phys = Table!.PhysicalOf(currentIndex);
        if (phys is null)
        {
            return FailDao(_database.Engine.ErrorBridge, 3019, PortableDaoErrorBridge.NoCurrentIndex);
        }

        // Only WasOmitted / DISP_E_PARAMNOTFOUND terminates the key list (VT_EMPTY is a supplied Null key; Recordset.cs:690).
        List<OwnedVariant> suppliedKeys = [];
        for (int i = 1; i < frame.Arguments.Count; i++)
        {
            if (frame.Arguments[i].WasOmitted || PortableNativeValueCodec.IsMissingParam(frame.Arguments[i].Value))
            {
                break;
            }
            suppliedKeys.Add(frame.Arguments[i].Value);
        }

        if (suppliedKeys.Count == 0)
        {
            return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
        }

        // Convert keys 0..Min(given, cols)-1 BEFORE checking TooManyKeys (3250) (r-cursor-1-seek-keys/yes-no-null-key).
        int convertCount = Math.Min(suppliedKeys.Count, phys.Columns.Count);
        SeekKey[] seekKeys = new SeekKey[convertCount];
        for (int k = 0; k < convertCount; k++)
        {
            int colNum = phys.Columns[k].PhysicalNumber;
            ColumnDescriptor? col = Table!.Columns.FirstOrDefault(c => c.PhysicalNumber == colNum);
            if (col is null)
            {
                return FailDao(_database.Engine.ErrorBridge, 3250, PortableDaoErrorBridge.CouldNotBuildKey);
            }
            PortableServiceResult<SeekKey> converted = PortableNativeValueCodec.TryConvertSeekKey(suppliedKeys[k], col, frame.Lcid);
            if (!converted.Succeeded)
            {
                _database.Engine.ErrorBridge.RecordFailure(converted.Failure!, DaoSourceName);
                return PortableServiceResult.Fail<OwnedVariant?>(converted.Failure!);
            }
            seekKeys[k] = converted.Value;
        }

        if (suppliedKeys.Count > phys.Columns.Count)
        {
            return FailDao(_database.Engine.ErrorBridge, 3250, PortableDaoErrorBridge.CouldNotBuildKey);
        }

        BrowserSeekResult seekRes = _tableCursor.Seek(op, seekKeys);
        if (!seekRes.Succeeded)
        {
            return FailBrowser(_database.Engine.ErrorBridge, seekRes.Failure!);
        }

        return OkVoid();
    }

    private PortableServiceResult<OwnedVariant?> InvokeQueryWriteMemberCore(PortableCallFrame frame, IBrowserQueryWriteCursor qwc)
    {
        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdRecordsetName:
                return OkValue(OwnedVariant.FromText(qwc.SourceName));

            case PortableDaoTypeCatalog.DispIdRecordsetType:
                return OkValue(OwnedVariant.FromInt16(qwc.RecordsetType));

            case PortableDaoTypeCatalog.DispIdRecordsetBof:
                return OkValue(OwnedVariant.FromBoolean(qwc.Bof));

            case PortableDaoTypeCatalog.DispIdRecordsetEof:
                return OkValue(OwnedVariant.FromBoolean(qwc.Eof));

            case PortableDaoTypeCatalog.DispIdRecordsetNoMatch:
                return OkValue(OwnedVariant.FromBoolean(qwc.NoMatch));

            case PortableDaoTypeCatalog.DispIdRecordsetRecordCount:
                return OkValue(OwnedVariant.FromInt32(checked((int)qwc.RecordCount)));

            case PortableDaoTypeCatalog.DispIdRecordsetBookmarkable:
                return OkValue(OwnedVariant.FromBoolean(qwc.Bookmarkable));

            case PortableDaoTypeCatalog.DispIdRecordsetUpdatable:
                return OkValue(OwnedVariant.FromBoolean(qwc.Updatable));

            case PortableDaoTypeCatalog.DispIdRecordsetEditMode:
                return OkValue(OwnedVariant.FromInt16(qwc.EditMode));

            case PortableDaoTypeCatalog.DispIdRecordsetFields:
                return OkHandle(GetOrCreateFields().Handle);

            case PortableDaoTypeCatalog.DispIdRecordsetIndex when frame.InvokeKind == PortableInvokeKind.PropertyGet:
                if (qwc.IsSqlCursor || qwc.RecordsetType != PortableDaoTypeCatalog.DbOpenTable)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                return OkValue(OwnedVariant.FromText(qwc.CurrentIndexName));

            case PortableDaoTypeCatalog.DispIdRecordsetIndex when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (qwc.IsSqlCursor || qwc.RecordsetType != PortableDaoTypeCatalog.DbOpenTable)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string idxName))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }
                return ReturnOrRecord(qwc.SetIndex(string.IsNullOrEmpty(idxName) ? null : idxName));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetBookmark when frame.InvokeKind == PortableInvokeKind.PropertyGet:
            {
                if (!qwc.Bookmarkable)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                PortableServiceResult<byte[]> bm = qwc.GetBookmark();
                if (!bm.Succeeded || bm.Value is null)
                {
                    _database.Engine.ErrorBridge.RecordFailure(bm.Failure!, DaoSourceName);
                    return PortableServiceResult.Fail<OwnedVariant?>(bm.Failure!);
                }
                return OkValue(ByteSafeArrayProjection.FromBytes(bm.Value).ToOwnedVariant());
            }

            case PortableDaoTypeCatalog.DispIdRecordsetBookmark when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (!qwc.Bookmarkable)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                OwnedVariant bmArg = frame.Arguments[0].Value;
                if (bmArg.Type == VarType.Bstr && PortableNativeValueCodec.TryReadString(bmArg, out string s) && s.Length == 0)
                {
                    return OkVoid();
                }
                if (!PortableNativeValueCodec.TryReadByteArray(bmArg, out byte[] bmBytes))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3421, PortableDaoErrorBridge.ConversionError);
                }
                return ReturnOrRecord(qwc.SetBookmark(bmBytes));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetPercentPosition when frame.InvokeKind == PortableInvokeKind.PropertyGet:
            {
                PortableServiceResult<float> pct = qwc.GetPercentPosition();
                if (!pct.Succeeded)
                {
                    _database.Engine.ErrorBridge.RecordFailure(pct.Failure!, DaoSourceName);
                    return PortableServiceResult.Fail<OwnedVariant?>(pct.Failure!);
                }
                return OkValue(OwnedVariant.FromSingle(pct.Value));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetPercentPosition when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (!PortableNativeValueCodec.TryReadSingle(frame.Arguments[0].Value, out float pct))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3421, PortableDaoErrorBridge.ConversionError);
                }
                return ReturnOrRecord(qwc.SetPercentPosition(pct));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetAbsolutePosition when frame.InvokeKind == PortableInvokeKind.PropertyGet:
                if (qwc.RecordsetType == PortableDaoTypeCatalog.DbOpenTable)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                if (qwc.RecordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                return OkValue(OwnedVariant.FromInt32(qwc.AbsolutePosition ?? -1));

            case PortableDaoTypeCatalog.DispIdRecordsetAbsolutePosition when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (qwc.RecordsetType == PortableDaoTypeCatalog.DbOpenTable)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                if (qwc.RecordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[0].Value, out int pos))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3421, PortableDaoErrorBridge.ConversionError);
                }
                return ReturnOrRecord(qwc.SetAbsolutePosition(pos));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetMoveFirst:
                return ReturnOrRecord(qwc.MoveFirst());

            case PortableDaoTypeCatalog.DispIdRecordsetMoveLast:
                return ReturnOrRecord(qwc.MoveLast());

            case PortableDaoTypeCatalog.DispIdRecordsetMoveNext:
                return ReturnOrRecord(qwc.MoveNext());

            case PortableDaoTypeCatalog.DispIdRecordsetMovePrevious:
                return ReturnOrRecord(qwc.MovePrevious());

            case PortableDaoTypeCatalog.DispIdRecordsetMove:
            {
                if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[0].Value, out int rows))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }
                byte[]? startBm = null;
                if (!frame.Arguments[1].WasOmitted && !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[1].Value))
                {
                    OwnedVariant startArg = frame.Arguments[1].Value;
                    bool treatAsOmitted = startArg.Type == VarType.Null ||
                        (startArg.Type == VarType.Bstr && PortableNativeValueCodec.TryReadString(startArg, out string sb) && sb.Length == 0) ||
                        (PortableNativeValueCodec.TryReadByteArray(startArg, out byte[] emptyCheck) && emptyCheck.Length == 0);
                    if (!treatAsOmitted)
                    {
                        if (!qwc.Bookmarkable)
                        {
                            return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                        }
                        if (!PortableNativeValueCodec.TryReadByteArray(startArg, out startBm))
                        {
                            return FailDao(_database.Engine.ErrorBridge, 3159, PortableDaoErrorBridge.InvalidBookmark);
                        }
                    }
                }
                return ReturnOrRecord(qwc.Move(rows, startBm));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetSeek:
            {
                if (qwc.IsSqlCursor || qwc.RecordsetType != PortableDaoTypeCatalog.DbOpenTable)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string opText) ||
                    !PortableNativeValueCodec.TryParseSeekOperator(opText, out SeekOperator op))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }
                List<OwnedVariant> keys = [];
                for (int i = 1; i < frame.Arguments.Count; i++)
                {
                    if (frame.Arguments[i].WasOmitted || PortableNativeValueCodec.IsMissingParam(frame.Arguments[i].Value))
                    {
                        break;
                    }
                    keys.Add(frame.Arguments[i].Value);
                }
                if (keys.Count == 0)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }
                return ReturnOrRecord(qwc.Seek(op, keys, frame.Lcid));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetCollect:
            {
                OwnedVariant key = frame.Arguments[0].Value;
                int foundIndex = -1;
                if (PortableNativeValueCodec.TryReadString(key, out string fieldName))
                {
                    foundIndex = FindFieldIndex(fieldName);
                }
                else if (PortableNativeValueCodec.TryReadInt32(key, out int idx))
                {
                    if (idx >= 0 && idx < qwc.Fields.Count)
                    {
                        foundIndex = idx;
                    }
                }
                else
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                if (foundIndex < 0)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3265, PortableDaoErrorBridge.ItemNotFound);
                }

                PortableServiceResult<OwnedVariant?> val = qwc.ReadField(foundIndex);
                if (!val.Succeeded && val.Failure is not null)
                {
                    _database.Engine.ErrorBridge.RecordFailure(val.Failure, DaoSourceName);
                }
                return val;
            }

            case PortableDaoTypeCatalog.DispIdRecordsetClone:
            {
                PortableServiceResult<IBrowserQueryWriteCursor> cloned = qwc.Clone();
                if (!cloned.Succeeded || cloned.Value is null)
                {
                    _database.Engine.ErrorBridge.RecordFailure(cloned.Failure!, DaoSourceName);
                    return PortableServiceResult.Fail<OwnedVariant?>(cloned.Failure!);
                }
                PortableDaoRecordset cloneRs = new(_database, cloned.Value);
                _database.TrackClonedRecordset(cloneRs);
                return OkHandle(cloneRs.Handle);
            }

            case PortableDaoTypeCatalog.DispIdRecordsetAddNew:
                return ReturnOrRecord(qwc.AddNew());

            case PortableDaoTypeCatalog.DispIdRecordsetEdit:
                return ReturnOrRecord(qwc.Edit());

            case PortableDaoTypeCatalog.DispIdRecordsetUpdate:
            {
                int updateType = 1;
                bool force = false;
                if (frame.Arguments.Count > 0 && !frame.Arguments[0].WasOmitted && !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[0].Value))
                {
                    if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[0].Value, out updateType))
                    {
                        return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                    }
                }
                if (frame.Arguments.Count > 1 && !frame.Arguments[1].WasOmitted && !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[1].Value))
                {
                    if (!PortableNativeValueCodec.TryReadBoolean(frame.Arguments[1].Value, out force))
                    {
                        return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                    }
                }
                return ReturnOrRecord(qwc.Update(updateType, force));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetIndexes:
                if (qwc.RecordsetType != PortableDaoTypeCatalog.DbOpenTable || qwc.UnderlyingTable is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                lock (_gate)
                {
                    if (_indexesCache is { RefCount: > 0 } existing)
                    {
                        existing.AddRef();
                        return OkHandle(existing.Handle);
                    }
                    CatalogEntry? entry = _entry ?? _database.VisibleTableEntries().FirstOrDefault(e =>
                        string.Equals(e.Name, qwc.SourceName, StringComparison.OrdinalIgnoreCase));
                    if (entry is null)
                    {
                        return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
                    }
                    PortableDaoIndexes created = new(_database, this, entry, qwc.UnderlyingTable, ClearIndexesCache);
                    _indexesCache = created;
                    return OkHandle(created.Handle);
                }

            case PortableDaoTypeCatalog.DispIdRecordsetDelete:
                return ReturnOrRecord(qwc.Delete());

            default:
                return FailRefusal("NotImplemented.RecordsetMember", $"Recordset.{frame.Member.Name} is not implemented.");
        }
    }

    private PortableServiceResult<OwnedVariant?> ReturnOrRecord(PortableServiceFailure? failure)
    {
        if (failure is null)
        {
            return OkVoid();
        }
        _database.Engine.ErrorBridge.RecordFailure(failure, DaoSourceName);
        return PortableServiceResult.Fail<OwnedVariant?>(failure);
    }
}

/// <summary>Portable live <c>DAO.Errors</c> collection backed by <see cref="PortableDaoErrorBridge"/> (<c>T-INT-46</c>).</summary>
public sealed class PortableDaoErrors : PortableDaoObjectBase
{
    private readonly PortableDaoDbEngine _engine;

    internal PortableDaoErrors(PortableDaoDbEngine engine)
        : base(engine.Runtime, PortableDaoTypeCatalog.IidErrors, [PortableDaoTypeCatalog.IidCollection], "DAO.Errors")
    {
        _engine = engine;
        engine.AddRef();
    }

    protected override void OnFinalReleaseCore()
    {
        _engine.ClearErrorsCache(this);
        base.OnFinalReleaseCore();
        _engine.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdCollectionCount:
                return OkValue(OwnedVariant.FromInt16(checked((short)_engine.ErrorBridge.Count)));

            case PortableDaoTypeCatalog.DispIdCollectionRefresh:
                return OkVoid();

            case PortableDaoTypeCatalog.DispIdItem:
            {
                IReadOnlyList<PortableDaoErrorEntry> snap = _engine.ErrorBridge.Snapshot();
                if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[0].Value, out int idx))
                {
                    return PortableServiceResult.Fail<OwnedVariant?>(
                        PortableDaoErrorBridge.MakeDaoFailure(3001, DaoSourceName, PortableDaoErrorBridge.InvalidArgument));
                }
                if (idx < 0 || idx >= snap.Count)
                {
                    return PortableServiceResult.Fail<OwnedVariant?>(
                        PortableDaoErrorBridge.MakeDaoFailure(3265, DaoSourceName, PortableDaoErrorBridge.ItemNotFound));
                }
                PortableDaoError errObj = new(_engine, snap[idx]);
                return OkHandle(errObj.Handle);
            }

            case PortableDaoTypeCatalog.DispIdCollectionNewEnum:
            {
                IReadOnlyList<PortableDaoErrorEntry> snap = _engine.ErrorBridge.Snapshot();
                PortableEnumVariant enumerator = PortableEnumVariant.CreateFromProducer(
                    snap.Count,
                    (index, _) =>
                    {
                        PortableDaoError errObj = new(_engine, snap[index]);
                        return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(unchecked((int)errObj.Handle.Address)));
                    },
                    Runtime.TypeLibrary.Provenance,
                    PortableEnumerationPolicy.Snapshot);
                PortableDaoEnumeratorObject wrapper = new(Runtime, this, enumerator);
                return OkHandle(wrapper.Handle);
            }

            default:
                return FailRefusal("NotImplemented.ErrorsMember", $"Errors.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>Portable <c>DAO.Error</c> item representing one snapshot entry in <c>DBEngine.Errors</c> (<c>T-INT-46</c>).</summary>
public sealed class PortableDaoError : PortableDaoObjectBase
{
    private readonly PortableDaoDbEngine _engine;
    private readonly PortableDaoErrorEntry _entry;

    internal PortableDaoError(PortableDaoDbEngine engine, PortableDaoErrorEntry entry)
        : base(engine.Runtime, PortableDaoTypeCatalog.IidError, [], "DAO.Error")
    {
        _engine = engine;
        _entry = entry;
        engine.AddRef();
    }

    protected override void OnFinalReleaseCore()
    {
        base.OnFinalReleaseCore();
        _engine.Release();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame) =>
        frame.Member.DispId switch
        {
            PortableDaoTypeCatalog.DispIdErrorNumber => OkValue(OwnedVariant.FromInt32(_entry.Number)),
            PortableDaoTypeCatalog.DispIdErrorSource => OkValue(OwnedVariant.FromText(_entry.Source)),
            PortableDaoTypeCatalog.DispIdErrorDescription => OkValue(OwnedVariant.FromText(_entry.Description)),
            PortableDaoTypeCatalog.DispIdErrorHelpFile => OkValue(OwnedVariant.FromText(_entry.HelpFile)),
            PortableDaoTypeCatalog.DispIdErrorHelpContext => OkValue(OwnedVariant.FromInt32(_entry.HelpContext)),
            _ => FailRefusal("NotImplemented.ErrorMember", $"Error.{frame.Member.Name} is not implemented."),
        };
}
