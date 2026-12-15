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

    protected PortableServiceResult<OwnedVariant?> FailRefusal(
        PortableDaoErrorBridge errors,
        string refusalCode,
        string detail)
    {
        PortableServiceFailure refusal = PortableDaoErrorBridge.MakeRefusal(refusalCode, detail, DaoSourceName);
        errors.RecordFailure(refusal, DaoSourceName);
        return PortableServiceResult.Fail<OwnedVariant?>(refusal);
    }

    protected PortableServiceResult<OwnedVariant?> FailBrowser(
        PortableDaoErrorBridge errors,
        BrowserReaderFailure failure)
    {
        PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(failure, DaoSourceName);
        errors.RecordFailure(mapped, DaoSourceName);
        return PortableServiceResult.Fail<OwnedVariant?>(mapped);
    }

    protected override void OnFinalReleaseCore()
    {
        Runtime.Handles.Revoke(this);
    }
}

/// <summary>
/// Portable <c>IEnumVARIANT</c> object handle wrapper returned by collection <c>_NewEnum</c> (<c>DISPID_NEWENUM = -4</c>,
/// <c>FND-ENUM</c>, <c>T-INT-44</c>) so enumerators participate in 32-bit <c>WASM-ABI</c> handle &amp; lifetime tracking.
/// </summary>
public sealed class PortableDaoEnumeratorObject : PortableObjectBase, IDisposable
{
    private static readonly Guid IidEnumVariant = new("00020404-0000-0000-C000-000000000046");
    private readonly BrowserPortableCallerRuntime _runtime;
    private int _disposed;

    internal PortableDaoEnumeratorObject(BrowserPortableCallerRuntime runtime, PortableEnumVariant enumerator)
        : base(
            Guid.NewGuid(),
            runtime.ActiveBinding.HostBinding,
            runtime.ActiveBinding.ProgramGeneration,
            [IidEnumVariant])
    {
        _runtime = runtime;
        Enumerator = enumerator;

        PortableServiceResult<PortableObjectHandle> reg = runtime.Handles.Register(this, IidEnumVariant);
        if (!reg.Succeeded)
        {
            enumerator.Dispose();
            throw new InvalidOperationException(reg.Failure?.Message ?? "Unable to register enumerator handle.");
        }
        Handle = reg.Value;
    }

    public PortableObjectHandle Handle { get; }
    public PortableEnumVariant Enumerator { get; }

    public PortableEnumNextResult Next(int requestedCount, AllocationBudget? budget = null) =>
        Enumerator.Next(requestedCount, budget);

    public int Skip(int count) => Enumerator.Skip(count);

    public int Reset() => Enumerator.Reset();

    public PortableServiceResult<PortableDaoEnumeratorObject> Clone()
    {
        PortableServiceResult<PortableEnumVariant> cloned = Enumerator.Clone();
        if (!cloned.Succeeded || cloned.Value is null)
        {
            return PortableServiceResult.Fail<PortableDaoEnumeratorObject>(cloned.Failure!);
        }
        return PortableServiceResult.Ok<PortableDaoEnumeratorObject>(new PortableDaoEnumeratorObject(_runtime, cloned.Value));
    }

    protected override void OnFinalReleaseCore()
    {
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _runtime.Handles.Revoke(this);
            Enumerator.Dispose();
        }
    }
}

/// <summary>
/// Browser portable <c>DAO.DBEngine</c> (<c>_DBEngine</c>, <c>W-08/portable-caller</c>, <c>69q3</c>):
/// opens read-only <see cref="PortableDaoDatabase"/> instances through <see cref="IBrowserDatabaseRouteProvider"/>,
/// <see cref="BrowserFileRouteRegistry"/>, optional <see cref="IBrowserReaderAdmissionPolicy"/>, and
/// <see cref="BrowserDatabaseReader.TryOpen"/>, maintaining the live <see cref="PortableDaoErrorBridge"/> collection.
/// </summary>
public sealed class PortableDaoDbEngine : PortableDaoObjectBase
{
    private readonly Lock _gate = new();
    private readonly List<PortableDaoDatabase> _openDatabases = [];
    private PortableDaoErrors? _errorsObject;

    internal PortableDaoDbEngine(
        BrowserPortableCallerRuntime runtime,
        ActiveDeploymentBinding binding,
        Action onFinalRelease)
        : base(
            runtime,
            PortableDaoTypeCatalog.IidDbEngine,
            [PortableDaoTypeCatalog.IidDao],
            "DAO.DBEngine",
            onFinalRelease)
    {
        _ = binding;
        ErrorBridge = new PortableDaoErrorBridge();
    }

    public PortableDaoErrorBridge ErrorBridge { get; }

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
    /// <see cref="BrowserFileRouteRegistry"/> single-route exclusivity and optional <see cref="IBrowserReaderAdmissionPolicy"/>.
    /// </summary>
    public PortableServiceResult<PortableDaoDatabase> OpenDatabase(
        string name,
        bool exclusive = false,
        bool readOnly = true,
        string connect = "",
        CallDomainId? callDomain = null)
    {
        ErrorBridge.Clear();

        if (string.IsNullOrWhiteSpace(name))
        {
            PortableServiceFailure badArg = PortableDaoErrorBridge.MakeDaoFailure(3001, DaoSourceName, PortableDaoErrorBridge.InvalidArgument);
            ErrorBridge.RecordFailure(badArg, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoDatabase>(badArg);
        }

        if (!readOnly)
        {
            PortableServiceFailure refusal = PortableDaoErrorBridge.MakeRefusal(
                "NotImplemented.BrowserWritableOpen",
                "W-08/portable-caller browser direct-read slice admits ReadOnly=true opens only; writable browser mutation belongs to W-08/browser-query-write.",
                DaoSourceName);
            ErrorBridge.RecordFailure(refusal, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoDatabase>(refusal);
        }

        if (!string.IsNullOrWhiteSpace(connect) &&
            !connect.Trim().Equals(";", StringComparison.Ordinal))
        {
            PortableServiceFailure refusal = PortableDaoErrorBridge.MakeRefusal(
                "NotModelled.BrowserOpenConnectOption",
                $"Connect string '{connect}' (database password / external ODBC / workgroup) is not modelled in browser direct-read W-08/portable-caller.",
                DaoSourceName);
            ErrorBridge.RecordFailure(refusal, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoDatabase>(refusal);
        }

        CallDomainId effectiveCallDomain = callDomain is { IsValid: true } cd ? cd : Runtime.RuntimeDomain.CallDomain;
        BrowserOpenRouteRequest request = new(name, readOnly, exclusive, connect, Runtime.ActiveBinding, effectiveCallDomain);
        BrowserRouteAcquireResult acquired = Runtime.RouteProvider.TryAcquire(request);
        if (!acquired.Succeeded || acquired.Lease is null)
        {
            PortableServiceFailure fail = acquired.Failure ??
                PortableDaoErrorBridge.MakeDaoFailure(3024, DaoSourceName, PortableDaoErrorBridge.FileNotFound(name));
            ErrorBridge.RecordFailure(fail, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoDatabase>(fail);
        }

        BrowserOpenRouteLease lease = acquired.Lease;
        IBrowserReaderAdmissionLease? admissionLease = null;
        bool routeRegistered = false;
        FileSessionRouteBinding routeBinding = new(
            lease.CanonicalFileKey,
            lease.RouteKind,
            Runtime.ActiveBinding.HostBinding,
            Runtime.ActiveBinding.ProgramGeneration);

        try
        {
            // Enforce F-160 / II-14 §4 single-route-per-file-session exclusivity unless a cooperating multi-reader policy admits shared readers.
            if (Runtime.ReaderAdmissionPolicy is { } admissionPolicy)
            {
                BrowserReaderAdmissionResult adm = admissionPolicy.TryAcquireReader(lease.CanonicalFileKey, request, lease.CacheSession);
                if (!adm.IsAdmitted)
                {
                    lease.Dispose();
                    PortableServiceFailure admFail = adm.Failure ??
                        PortableDaoErrorBridge.MakeRefusal("BrowserReaderAdmission.Refused", $"Reader admission refused for '{name}'.", DaoSourceName);
                    ErrorBridge.RecordFailure(admFail, DaoSourceName);
                    return PortableServiceResult.Fail<PortableDaoDatabase>(admFail);
                }
                admissionLease = adm.Lease;
            }
            else
            {
                ExecutionPolicyValidationResult routeRes = Runtime.FileRoutes.TryAcquireRoute(routeBinding);
                if (!routeRes.IsAdmitted)
                {
                    lease.Dispose();
                    PortableServiceFailure routeFail = new(
                        PortableHResults.E_FAIL,
                        routeRes.RefusalCode ?? "FileRoute.CompetingRouteActive",
                        routeRes.Detail,
                        Source: DaoSourceName);
                    ErrorBridge.RecordFailure(routeFail, DaoSourceName);
                    return PortableServiceResult.Fail<PortableDaoDatabase>(routeFail);
                }
                routeRegistered = true;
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
                if (routeRegistered)
                {
                    Runtime.FileRoutes.ReleaseRoute(
                        routeBinding.CanonicalFileKey,
                        routeBinding.RouteKind,
                        routeBinding.HostBinding,
                        routeBinding.ProgramGeneration);
                }
                admissionLease?.Dispose();
                lease.Dispose();

                PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(openResult.Failure!, DaoSourceName);
                ErrorBridge.RecordFailure(mapped, DaoSourceName);
                return PortableServiceResult.Fail<PortableDaoDatabase>(mapped);
            }

            PortableDaoDatabase db = new(
                this,
                name,
                openResult.Reader,
                lease,
                routeRegistered ? routeBinding : null,
                admissionLease);

            lock (_gate)
            {
                _openDatabases.Add(db);
            }

            return PortableServiceResult.Ok<PortableDaoDatabase>(db);
        }
        catch
        {
            if (routeRegistered)
            {
                Runtime.FileRoutes.ReleaseRoute(
                    routeBinding.CanonicalFileKey,
                    routeBinding.RouteKind,
                    routeBinding.HostBinding,
                    routeBinding.ProgramGeneration);
            }
            admissionLease?.Dispose();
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

    protected override void OnFinalReleaseCore()
    {
        CloseAllDatabases();
        _errorsObject?.Release();
        _errorsObject = null;
        Runtime.UntrackEngine(this);
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdDbEngineVersion:
                ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText("12.0"));

            case PortableDaoTypeCatalog.DispIdDbEngineErrors:
                _errorsObject ??= new PortableDaoErrors(this);
                _errorsObject.AddRef();
                return OkHandle(_errorsObject.Handle);

            case PortableDaoTypeCatalog.DispIdDbEngineOpenDatabase:
            {
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string dbName))
                {
                    return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                bool exclusive = false;
                if (!frame.Arguments[1].WasOmitted && !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[1].Value))
                {
                    if (!PortableNativeValueCodec.TryReadBoolean(frame.Arguments[1].Value, out exclusive))
                    {
                        return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                    }
                }

                bool readOnly = true;
                if (!frame.Arguments[2].WasOmitted && !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[2].Value))
                {
                    if (!PortableNativeValueCodec.TryReadBoolean(frame.Arguments[2].Value, out readOnly))
                    {
                        return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                    }
                }

                string connect = string.Empty;
                if (!frame.Arguments[3].WasOmitted && !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[3].Value))
                {
                    if (!PortableNativeValueCodec.TryReadString(frame.Arguments[3].Value, out connect))
                    {
                        return FailDao(ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                    }
                }

                PortableServiceResult<PortableDaoDatabase> opened = OpenDatabase(dbName, exclusive, readOnly, connect, frame.CalleeDomain.CallDomain);
                return opened.Succeeded && opened.Value is not null
                    ? OkHandle(opened.Value.Handle)
                    : PortableServiceResult.Fail<OwnedVariant?>(opened.Failure!);
            }

            case PortableDaoTypeCatalog.DispIdDbEngineCreateDatabase:
                return FailRefusal(
                    ErrorBridge,
                    "NotImplemented.BrowserCreateDatabase",
                    "DBEngine.CreateDatabase requires W-08/browser-query-write + W-07/new-database-image (WASM-CREATE).");

            case PortableDaoTypeCatalog.DispIdDbEngineCompactDatabase:
                return FailRefusal(
                    ErrorBridge,
                    "NotModelled.BrowserCompactDatabase",
                    "DBEngine.CompactDatabase is not modelled in W-08/portable-caller direct-read slice.");

            default:
                return FailRefusal(ErrorBridge, "NotImplemented.DbEngineMember", $"DBEngine.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>
/// Browser portable <c>DAO.Database</c> wrapping <see cref="BrowserDatabaseReader"/> (<c>W-04/browser-reader-cursor</c>)
/// for read-only catalog inspection (<c>TableDefs</c>, <c>TableDef</c>, <c>Fields</c>, <c>Indexes</c>) and
/// <c>OpenRecordset</c> (<c>WASM-DIRECT</c>, <c>T-PLAT-04</c>, <c>T-INT-59</c>).
/// </summary>
public sealed class PortableDaoDatabase : PortableDaoObjectBase
{
    private const int HiddenFromTableDefs = 0x0003_0000;

    private readonly Lock _gate = new();
    private readonly List<PortableDaoRecordset> _openRecordsets = [];
    private readonly Dictionary<string, TableDefinition> _decodedTableDefs = new(StringComparer.OrdinalIgnoreCase);
    private readonly BrowserOpenRouteLease _routeLease;
    private readonly FileSessionRouteBinding? _routeBinding;
    private readonly IBrowserReaderAdmissionLease? _admissionLease;
    private PortableDaoTableDefs? _tableDefs;
    private int _closed;

    internal PortableDaoDatabase(
        PortableDaoDbEngine engine,
        string name,
        BrowserDatabaseReader reader,
        BrowserOpenRouteLease routeLease,
        FileSessionRouteBinding? routeBinding,
        IBrowserReaderAdmissionLease? admissionLease)
        : base(engine.Runtime, PortableDaoTypeCatalog.IidDatabase, [PortableDaoTypeCatalog.IidDao], "DAO.Database")
    {
        Engine = engine;
        Name = name;
        Reader = reader;
        _routeLease = routeLease;
        _routeBinding = routeBinding;
        _admissionLease = admissionLease;
    }

    public PortableDaoDbEngine Engine { get; }
    public string Name { get; }
    public BrowserDatabaseReader Reader { get; }
    public bool IsClosed => Volatile.Read(ref _closed) != 0 || Reader.IsClosed;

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
        List<CatalogEntry> result = [];
        foreach (CatalogEntry entry in Reader.Catalog.LocalTables)
        {
            if ((entry.Flags & HiddenFromTableDefs) == HiddenFromTableDefs)
            {
                continue;
            }
            result.Add(entry);
        }
        return result;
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

    /// <summary>Opens a read-only <see cref="PortableDaoRecordset"/> over <paramref name="tableName"/>.</summary>
    public PortableServiceResult<PortableDaoRecordset> OpenRecordset(
        string tableName,
        short recordsetType = PortableDaoTypeCatalog.DbOpenTable,
        bool typeOmitted = false)
    {
        Engine.ErrorBridge.Clear();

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

        CatalogEntry? entry = Reader.Catalog.FindLocalTable(tableName, ignoreCase: true);
        if (entry is null)
        {
            // Explicit Table-type (1) reports 3011 (r-oracle-1/failed-call-t1); omitted Type or non-table-type reports 3078 (r-dao-1-err-1/err-bind-types call 35).
            PortableServiceFailure notFound = !typeOmitted && recordsetType == PortableDaoTypeCatalog.DbOpenTable
                ? PortableDaoErrorBridge.MakeDaoFailure(3011, DaoSourceName, PortableDaoErrorBridge.ObjectNotFound(tableName))
                : PortableDaoErrorBridge.MakeDaoFailure(3078, DaoSourceName, PortableDaoErrorBridge.NoInputTable(tableName));
            Engine.ErrorBridge.RecordFailure(notFound, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(notFound);
        }

        if (!TryGetOrDecodeTableDef(entry, out TableDefinition? tableDef, out BrowserReaderFailure? defFail) || tableDef is null)
        {
            PortableServiceFailure mapped = PortableDaoErrorBridge.FromBrowserReaderFailure(defFail!, DaoSourceName);
            Engine.ErrorBridge.RecordFailure(mapped, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(mapped);
        }

        return OpenRecordsetForTable(entry.Name, tableDef, recordsetType);
    }

    internal PortableServiceResult<PortableDaoRecordset> OpenRecordsetForTable(
        string tableName,
        TableDefinition tableDef,
        short recordsetType)
    {
        if (IsClosed)
        {
            PortableServiceFailure closedFail = PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid);
            Engine.ErrorBridge.RecordFailure(closedFail, DaoSourceName);
            return PortableServiceResult.Fail<PortableDaoRecordset>(closedFail);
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
                rs = new PortableDaoRecordset(this, tableName, recordsetType, open.Cursor, populationCursor: null);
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
                rs = new PortableDaoRecordset(this, tableName, recordsetType, tableCursor: null, open.Cursor);
                break;
            }

            default:
            {
                PortableServiceFailure badType = PortableDaoErrorBridge.MakeDaoFailure(3001, DaoSourceName, PortableDaoErrorBridge.InvalidArgument);
                Engine.ErrorBridge.RecordFailure(badType, DaoSourceName);
                return PortableServiceResult.Fail<PortableDaoRecordset>(badType);
            }
        }

        lock (_gate)
        {
            _openRecordsets.Add(rs);
        }
        return PortableServiceResult.Ok<PortableDaoRecordset>(rs);
    }

    internal void TrackClonedRecordset(PortableDaoRecordset clone)
    {
        lock (_gate)
        {
            _openRecordsets.Add(clone);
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
    /// Deterministic close ordering: closes all child <see cref="PortableDaoRecordset"/>s first, runs
    /// <see cref="BrowserDatabaseReader.Close"/> (draining reload sources and memory reservations), releases the
    /// <see cref="BrowserFileRouteRegistry"/> binding and optional reader admission lease, and disposes the route lease.
    /// </summary>
    public BrowserCloseObservation? Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return null;
        }

        PortableDaoRecordset[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _openRecordsets];
            _openRecordsets.Clear();
        }

        foreach (PortableDaoRecordset rs in snapshot)
        {
            rs.CloseFromDatabase();
        }

        BrowserCloseObservation obs = Reader.Close(drainOpenCursors: true);

        if (_routeBinding is { } binding)
        {
            Runtime.FileRoutes.ReleaseRoute(
                binding.CanonicalFileKey,
                binding.RouteKind,
                binding.HostBinding,
                binding.ProgramGeneration);
        }

        _admissionLease?.Dispose();
        _routeLease.Dispose();
        Engine.UntrackDatabase(this);
        return obs;
    }

    protected override void OnFinalReleaseCore()
    {
        Close();
        _tableDefs?.Release();
        _tableDefs = null;
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (frame.Member.DispId == PortableDaoTypeCatalog.DispIdDatabaseClose)
        {
            Engine.ErrorBridge.Clear();
            Close();
            return OkVoid();
        }

        if (IsClosed)
        {
            return FailDao(Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdDatabaseName:
                Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(Name));

            case PortableDaoTypeCatalog.DispIdDatabaseConnect:
                Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(string.Empty));

            case PortableDaoTypeCatalog.DispIdDatabaseCollatingOrder:
                Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt32(Reader.Header.SortOrder.Identifier));

            case PortableDaoTypeCatalog.DispIdDatabaseTransactions:
                Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(false));

            case PortableDaoTypeCatalog.DispIdDatabaseUpdatable:
                Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(false));

            case PortableDaoTypeCatalog.DispIdDatabaseVersion:
                Engine.ErrorBridge.Clear();
                return Reader.Profile.Format switch
                {
                    FileFormat.Jet4 => OkValue(OwnedVariant.FromText("4.0")),
                    FileFormat.Ace2007 => OkValue(OwnedVariant.FromText("12.0")),
                    FileFormat.Ace2010 => OkValue(OwnedVariant.FromText("14.0")),
                    FileFormat.Ace2016 => OkValue(OwnedVariant.FromText("16.7")),
                    FileFormat.Ace2019 => OkValue(OwnedVariant.FromText("32.0")),
                    var other => FailRefusal(Engine.ErrorBridge, "NotModelled.DatabaseVersionFormat", $"Database.Version of format '{other}' is not observed."),
                };

            case PortableDaoTypeCatalog.DispIdDatabaseTableDefs:
                Engine.ErrorBridge.Clear();
                _tableDefs ??= new PortableDaoTableDefs(this);
                _tableDefs.AddRef();
                return OkHandle(_tableDefs.Handle);

            case PortableDaoTypeCatalog.DispIdDatabaseOpenRecordset:
            {
                if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string sourceName))
                {
                    return FailDao(Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                bool typeOmitted = frame.Arguments[1].WasOmitted || PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[1].Value);
                short rsType = PortableDaoTypeCatalog.DbOpenTable;
                if (!typeOmitted)
                {
                    if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[1].Value, out int parsedType))
                    {
                        return FailDao(Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                    }
                    rsType = checked((short)parsedType);
                }

                PortableServiceResult<PortableDaoRecordset> rs = OpenRecordset(sourceName, rsType, typeOmitted);
                return rs.Succeeded && rs.Value is not null
                    ? OkHandle(rs.Value.Handle)
                    : PortableServiceResult.Fail<OwnedVariant?>(rs.Failure!);
            }

            case PortableDaoTypeCatalog.DispIdDatabaseExecute:
                return FailRefusal(
                    Engine.ErrorBridge,
                    "NotImplemented.BrowserSqlExecute",
                    "Database.Execute requires W-08/browser-query-write.");

            default:
                return FailRefusal(Engine.ErrorBridge, "NotImplemented.DatabaseMember", $"Database.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>Portable <c>DAO.TableDefs</c> collection supporting indexed/named lookup and <see cref="PortableEnumVariant"/>.</summary>
public sealed class PortableDaoTableDefs : PortableDaoObjectBase
{
    private readonly PortableDaoDatabase _database;
    private readonly Dictionary<string, PortableDaoTableDef> _byName = new(StringComparer.OrdinalIgnoreCase);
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
    }

    public int Count => _entries.Count;

    internal PortableDaoTableDef GetOrCreateTableDef(CatalogEntry entry)
    {
        if (!_byName.TryGetValue(entry.Name, out PortableDaoTableDef? existing))
        {
            existing = new PortableDaoTableDef(_database, entry);
            _byName.Add(entry.Name, existing);
        }
        return existing;
    }

    protected override void OnFinalReleaseCore()
    {
        foreach (PortableDaoTableDef td in _byName.Values)
        {
            td.Release();
        }
        _byName.Clear();
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdCollectionCount:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt16(checked((short)_entries.Count)));

            case PortableDaoTypeCatalog.DispIdCollectionRefresh:
                _database.Engine.ErrorBridge.Clear();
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

                _database.Engine.ErrorBridge.Clear();
                PortableDaoTableDef tdItem = GetOrCreateTableDef(found);
                tdItem.AddRef();
                return OkHandle(tdItem.Handle);
            }

            case PortableDaoTypeCatalog.DispIdCollectionNewEnum:
            {
                _database.Engine.ErrorBridge.Clear();
                IReadOnlyList<CatalogEntry> entriesSnapshot = _entries;
                PortableEnumVariant enumerator = PortableEnumVariant.CreateFromProducer(
                    entriesSnapshot.Count,
                    (index, _) =>
                    {
                        if (_database.IsClosed)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(
                                PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid));
                        }
                        PortableDaoTableDef td = GetOrCreateTableDef(entriesSnapshot[index]);
                        td.AddRef();
                        return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(unchecked((int)td.Handle.Address)));
                    },
                    Runtime.TypeLibrary.Provenance,
                    PortableEnumerationPolicy.LiveVersioned,
                    liveVersionProvider: () => _database.IsClosed ? -1 : _version);
                PortableDaoEnumeratorObject wrapper = new(Runtime, enumerator);
                return OkHandle(wrapper.Handle);
            }

            case PortableDaoTypeCatalog.DispIdDynaAppend:
            case PortableDaoTypeCatalog.DispIdDynaDelete:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.BrowserReadOnlyMutation", $"TableDefs.{frame.Member.Name} is not admitted on read-only browser sessions.");

            default:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.TableDefsMember", $"TableDefs.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>Portable <c>DAO.TableDef</c> decoding <see cref="TableDefinition"/> lazily on demand (<c>T-PLAT-04</c>).</summary>
public sealed class PortableDaoTableDef : PortableDaoObjectBase
{
    private readonly PortableDaoDatabase _database;
    private readonly CatalogEntry _entry;
    private PortableDaoFields? _fields;
    private PortableDaoIndexes? _indexes;

    internal PortableDaoTableDef(PortableDaoDatabase database, CatalogEntry entry)
        : base(database.Runtime, PortableDaoTypeCatalog.IidTableDef, [PortableDaoTypeCatalog.IidDao], "DAO.TableDef")
    {
        _database = database;
        _entry = entry;
    }

    public string Name => _entry.Name;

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

    protected override void OnFinalReleaseCore()
    {
        _fields?.Release();
        _fields = null;
        _indexes?.Release();
        _indexes = null;
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdTableDefName:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(_entry.Name));

            case PortableDaoTypeCatalog.DispIdTableDefAttributes:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt32(_entry.Flags));

            case PortableDaoTypeCatalog.DispIdTableDefConnect:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(_entry.Connect ?? string.Empty));

            case PortableDaoTypeCatalog.DispIdTableDefSourceTableName:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(_entry.ForeignName ?? string.Empty));

            case PortableDaoTypeCatalog.DispIdTableDefUpdatable:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(false));

            case PortableDaoTypeCatalog.DispIdTableDefRecordCount:
            {
                if (!TryLoadDefinition(out TableDefinition? def, out PortableServiceResult<OwnedVariant?>? err))
                {
                    return err!.Value;
                }
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt32(unchecked((int)def!.RowCount)));
            }

            case PortableDaoTypeCatalog.DispIdTableDefFields:
            {
                if (!TryLoadDefinition(out TableDefinition? def, out PortableServiceResult<OwnedVariant?>? err))
                {
                    return err!.Value;
                }
                _database.Engine.ErrorBridge.Clear();
                _fields ??= new PortableDaoFields(_database, _entry.Name, def!.Columns, recordset: null);
                _fields.AddRef();
                return OkHandle(_fields.Handle);
            }

            case PortableDaoTypeCatalog.DispIdTableDefIndexes:
            {
                if (!TryLoadDefinition(out TableDefinition? def, out PortableServiceResult<OwnedVariant?>? err))
                {
                    return err!.Value;
                }
                _database.Engine.ErrorBridge.Clear();
                _indexes ??= new PortableDaoIndexes(_database, _entry.Name, def!);
                _indexes.AddRef();
                return OkHandle(_indexes.Handle);
            }

            case PortableDaoTypeCatalog.DispIdTableDefOpenRecordset:
            {
                if (!TryLoadDefinition(out TableDefinition? def, out PortableServiceResult<OwnedVariant?>? err))
                {
                    return err!.Value;
                }
                short rsType = PortableDaoTypeCatalog.DbOpenTable;
                if (!frame.Arguments[0].WasOmitted && !PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[0].Value))
                {
                    if (!PortableNativeValueCodec.TryReadInt32(frame.Arguments[0].Value, out int parsedType))
                    {
                        return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                    }
                    rsType = checked((short)parsedType);
                }

                PortableServiceResult<PortableDaoRecordset> rs = _database.OpenRecordsetForTable(_entry.Name, def!, rsType);
                return rs.Succeeded && rs.Value is not null
                    ? OkHandle(rs.Value.Handle)
                    : PortableServiceResult.Fail<OwnedVariant?>(rs.Failure!);
            }

            default:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.TableDefMember", $"TableDef.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>
/// Portable <c>DAO.Fields</c> collection caching retained <see cref="PortableDaoField"/> wrappers so held Field
/// identities survive across <c>MoveNext</c>, <c>Seek</c>, and <c>Close</c> (<c>T-INT-59</c>, <c>II-13 §29</c>).
/// </summary>
public sealed class PortableDaoFields : PortableDaoObjectBase
{
    private readonly PortableDaoDatabase _database;
    private readonly string _sourceTableName;
    private readonly IReadOnlyList<ColumnDescriptor> _columns;
    private readonly PortableDaoRecordset? _recordset;
    private readonly PortableDaoField?[] _cachedFields;
    private long _version = 1;

    internal PortableDaoFields(
        PortableDaoDatabase database,
        string sourceTableName,
        IReadOnlyList<ColumnDescriptor> columns,
        PortableDaoRecordset? recordset)
        : base(
            database.Runtime,
            PortableDaoTypeCatalog.IidFields,
            [PortableDaoTypeCatalog.IidDynaCollection, PortableDaoTypeCatalog.IidCollection],
            "DAO.Fields")
    {
        _database = database;
        _sourceTableName = sourceTableName;
        _columns = columns;
        _recordset = recordset;
        _cachedFields = new PortableDaoField?[columns.Count];
    }

    private bool IsInvalid => _database.IsClosed || (_recordset is not null && _recordset.IsClosed);

    internal PortableDaoField GetOrCreateField(int ordinal)
    {
        PortableDaoField? existing = _cachedFields[ordinal];
        if (existing is null)
        {
            existing = new PortableDaoField(_database, _sourceTableName, _columns[ordinal], ordinal, _recordset);
            _cachedFields[ordinal] = existing;
        }
        return existing;
    }

    protected override void OnFinalReleaseCore()
    {
        for (int i = 0; i < _cachedFields.Length; i++)
        {
            _cachedFields[i]?.Release();
            _cachedFields[i] = null;
        }
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (IsInvalid)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdCollectionCount:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt16(checked((short)_columns.Count)));

            case PortableDaoTypeCatalog.DispIdCollectionRefresh:
                _database.Engine.ErrorBridge.Clear();
                _version++;
                return OkVoid();

            case PortableDaoTypeCatalog.DispIdItem:
            {
                OwnedVariant key = frame.Arguments[0].Value;
                int foundIndex = -1;
                if (PortableNativeValueCodec.TryReadString(key, out string name))
                {
                    for (int i = 0; i < _columns.Count; i++)
                    {
                        if (string.Equals(_columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            foundIndex = i;
                            break;
                        }
                    }
                }
                else if (PortableNativeValueCodec.TryReadInt32(key, out int idx))
                {
                    if (idx >= 0 && idx < _columns.Count)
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

                _database.Engine.ErrorBridge.Clear();
                PortableDaoField fieldItem = GetOrCreateField(foundIndex);
                fieldItem.AddRef();
                return OkHandle(fieldItem.Handle);
            }

            case PortableDaoTypeCatalog.DispIdCollectionNewEnum:
            {
                _database.Engine.ErrorBridge.Clear();
                PortableEnumVariant enumerator = PortableEnumVariant.CreateFromProducer(
                    _columns.Count,
                    (index, _) =>
                    {
                        if (IsInvalid)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(
                                PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid));
                        }
                        PortableDaoField f = GetOrCreateField(index);
                        f.AddRef();
                        return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(unchecked((int)f.Handle.Address)));
                    },
                    Runtime.TypeLibrary.Provenance,
                    PortableEnumerationPolicy.LiveVersioned,
                    liveVersionProvider: () => IsInvalid ? -1 : _version);
                PortableDaoEnumeratorObject wrapper = new(Runtime, enumerator);
                return OkHandle(wrapper.Handle);
            }

            case PortableDaoTypeCatalog.DispIdDynaAppend:
            case PortableDaoTypeCatalog.DispIdDynaDelete:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.BrowserReadOnlyMutation", $"Fields.{frame.Member.Name} is not admitted on read-only browser sessions.");

            default:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.FieldsMember", $"Fields.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>
/// Portable <c>DAO.Field</c> (<c>_Field</c>): exposes metadata on both <c>TableDef</c> and <c>Recordset</c> fields,
/// and reads independently owned <see cref="OwnedVariant"/> values on <c>Recordset</c> fields through
/// <c>W-04/browser-reader-cursor</c> (<c>T-INT-59</c>, <c>T-PLAT-01/04</c>).
/// </summary>
public sealed class PortableDaoField : PortableDaoObjectBase
{
    private readonly PortableDaoDatabase _database;
    private readonly string _sourceTableName;
    private readonly ColumnDescriptor _column;
    private readonly int _collectionIndex;
    private readonly PortableDaoRecordset? _recordset;

    internal PortableDaoField(
        PortableDaoDatabase database,
        string sourceTableName,
        ColumnDescriptor column,
        int collectionIndex,
        PortableDaoRecordset? recordset)
        : base(database.Runtime, PortableDaoTypeCatalog.IidField, [PortableDaoTypeCatalog.IidDao], "DAO.Field")
    {
        _database = database;
        _sourceTableName = sourceTableName;
        _column = column;
        _collectionIndex = collectionIndex;
        _recordset = recordset;
    }

    public string Name => _column.Name;
    public ColumnDescriptor Column => _column;

    private bool IsInvalid => _database.IsClosed || (_recordset is not null && _recordset.IsClosed);

    /// <summary>Reads the current row value into a freshly owned <see cref="OwnedVariant"/> (charging <see cref="BrowserMemoryBudget"/> transiently).</summary>
    internal PortableServiceResult<OwnedVariant?> ReadCurrentValue()
    {
        if (IsInvalid)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        if (_recordset is null)
        {
            // TableDef.Fields(i).Value fails DAO 3219 (Invalid operation.; TableDefs.cs line 1546).
            return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
        }

        BrowserOwnedValueReadResult read = _recordset.ReadOwnedColumn(_column);
        if (!read.Succeeded || read.Lease is null)
        {
            return FailBrowser(_database.Engine.ErrorBridge, read.Failure!);
        }

        using (read.Lease)
        {
            PortableServiceResult<OwnedVariant> projected = PortableNativeValueCodec.ProjectToOwnedVariant(read.Lease.Value, _column.Name);
            if (!projected.Succeeded || projected.Value is null)
            {
                _database.Engine.ErrorBridge.RecordFailure(projected.Failure!, DaoSourceName);
                return PortableServiceResult.Fail<OwnedVariant?>(projected.Failure!);
            }

            _database.Engine.ErrorBridge.Clear();
            return OkValue(projected.Value);
        }
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (IsInvalid)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdFieldName:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(_column.Name));

            case PortableDaoTypeCatalog.DispIdFieldType:
            {
                int? daoType = ColumnFacts.DaoType(_column);
                if (daoType is null)
                {
                    return FailRefusal(_database.Engine.ErrorBridge, "NotModelled.FieldDataType", $"Column '{_column.Name}' native type {_column.TypeCode} has no mapped DAO DataTypeEnum.");
                }
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt16(checked((short)daoType.Value)));
            }

            case PortableDaoTypeCatalog.DispIdFieldSize:
            {
                int? size = ColumnFacts.Size(_column);
                if (size is null)
                {
                    return FailRefusal(_database.Engine.ErrorBridge, "NotModelled.FieldSize", $"Column '{_column.Name}' native type {_column.TypeCode} has no mapped DAO Field.Size.");
                }
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt32(size.Value));
            }

            case PortableDaoTypeCatalog.DispIdFieldAttributes:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt32(PortableNativeValueCodec.ComputeReadOnlyFieldAttributes(_column)));

            case PortableDaoTypeCatalog.DispIdFieldCollatingOrder:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt32(_column.TextSort?.Identifier ?? _database.Reader.Header.SortOrder.Identifier));

            case PortableDaoTypeCatalog.DispIdFieldOrdinalPosition:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt16(checked((short)_column.Ordinal)));

            case PortableDaoTypeCatalog.DispIdFieldCollectionIndex:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt16(checked((short)_collectionIndex)));

            case PortableDaoTypeCatalog.DispIdFieldRequired:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean((_column.Flags & 0x02) == 0));

            case PortableDaoTypeCatalog.DispIdFieldAllowZeroLength:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean((_column.Flags & 0x04) != 0));

            case PortableDaoTypeCatalog.DispIdFieldSourceField:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(_column.Name));

            case PortableDaoTypeCatalog.DispIdFieldSourceTable:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(_sourceTableName));

            case PortableDaoTypeCatalog.DispIdFieldDataUpdatable:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(false));

            case PortableDaoTypeCatalog.DispIdFieldValue when frame.InvokeKind == PortableInvokeKind.PropertyGet:
                return ReadCurrentValue();

            case PortableDaoTypeCatalog.DispIdFieldValue when frame.InvokeKind == PortableInvokeKind.PropertyPut:
                return FailDao(_database.Engine.ErrorBridge, 3027, PortableDaoErrorBridge.ReadOnlyObject);

            case PortableDaoTypeCatalog.DispIdFieldFieldSize:
            {
                if (_recordset is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3267, PortableDaoErrorBridge.RecordsetFieldOnly);
                }
                if (_column.TypeCode is not (NativeTypes.Memo or NativeTypes.Ole))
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
                    _database.Engine.ErrorBridge.Clear();
                    return OkValue(OwnedVariant.FromInt32(byteCount));
                }
            }

            default:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.FieldMember", $"Field.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>Portable <c>DAO.Indexes</c> collection supporting indexed/named lookup and <see cref="PortableEnumVariant"/>.</summary>
public sealed class PortableDaoIndexes : PortableDaoObjectBase
{
    private readonly PortableDaoDatabase _database;
    private readonly string _tableName;
    private readonly TableDefinition _tableDef;
    private readonly PortableDaoIndex?[] _cachedIndexes;
    private long _version = 1;

    internal PortableDaoIndexes(PortableDaoDatabase database, string tableName, TableDefinition tableDef)
        : base(
            database.Runtime,
            PortableDaoTypeCatalog.IidIndexes,
            [PortableDaoTypeCatalog.IidDynaCollection, PortableDaoTypeCatalog.IidCollection],
            "DAO.Indexes")
    {
        _database = database;
        _tableName = tableName;
        _tableDef = tableDef;
        _cachedIndexes = new PortableDaoIndex?[tableDef.LogicalIndexes.Count];
    }

    private PortableDaoIndex GetOrCreateIndex(int ordinal)
    {
        PortableDaoIndex? existing = _cachedIndexes[ordinal];
        if (existing is null)
        {
            existing = new PortableDaoIndex(_database, _tableName, _tableDef, _tableDef.LogicalIndexes[ordinal]);
            _cachedIndexes[ordinal] = existing;
        }
        return existing;
    }

    protected override void OnFinalReleaseCore()
    {
        for (int i = 0; i < _cachedIndexes.Length; i++)
        {
            _cachedIndexes[i]?.Release();
            _cachedIndexes[i] = null;
        }
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdCollectionCount:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt16(checked((short)_tableDef.LogicalIndexes.Count)));

            case PortableDaoTypeCatalog.DispIdCollectionRefresh:
                _database.Engine.ErrorBridge.Clear();
                _version++;
                return OkVoid();

            case PortableDaoTypeCatalog.DispIdItem:
            {
                OwnedVariant key = frame.Arguments[0].Value;
                int foundIndex = -1;
                if (PortableNativeValueCodec.TryReadString(key, out string name))
                {
                    for (int i = 0; i < _tableDef.LogicalIndexes.Count; i++)
                    {
                        if (string.Equals(_tableDef.LogicalIndexes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            foundIndex = i;
                            break;
                        }
                    }
                }
                else if (PortableNativeValueCodec.TryReadInt32(key, out int idx))
                {
                    if (idx >= 0 && idx < _tableDef.LogicalIndexes.Count)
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

                _database.Engine.ErrorBridge.Clear();
                PortableDaoIndex indexItem = GetOrCreateIndex(foundIndex);
                indexItem.AddRef();
                return OkHandle(indexItem.Handle);
            }

            case PortableDaoTypeCatalog.DispIdCollectionNewEnum:
            {
                _database.Engine.ErrorBridge.Clear();
                PortableEnumVariant enumerator = PortableEnumVariant.CreateFromProducer(
                    _tableDef.LogicalIndexes.Count,
                    (index, _) =>
                    {
                        if (_database.IsClosed)
                        {
                            return PortableServiceResult.Fail<OwnedVariant>(
                                PortableDaoErrorBridge.MakeDaoFailure(3420, DaoSourceName, PortableDaoErrorBridge.ObjectInvalid));
                        }
                        PortableDaoIndex ix = GetOrCreateIndex(index);
                        ix.AddRef();
                        return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(unchecked((int)ix.Handle.Address)));
                    },
                    Runtime.TypeLibrary.Provenance,
                    PortableEnumerationPolicy.LiveVersioned,
                    liveVersionProvider: () => _database.IsClosed ? -1 : _version);
                PortableDaoEnumeratorObject wrapper = new(Runtime, enumerator);
                return OkHandle(wrapper.Handle);
            }

            case PortableDaoTypeCatalog.DispIdDynaAppend:
            case PortableDaoTypeCatalog.DispIdDynaDelete:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.BrowserReadOnlyMutation", $"Indexes.{frame.Member.Name} is not admitted on read-only browser sessions.");

            default:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.IndexesMember", $"Indexes.{frame.Member.Name} is not implemented.");
        }
    }
}

/// <summary>Portable <c>DAO.Index</c> (<c>_Index</c>) exposing real <see cref="LogicalIndex"/> and <see cref="PhysicalIndex"/> metadata.</summary>
public sealed class PortableDaoIndex : PortableDaoObjectBase
{
    private readonly PortableDaoDatabase _database;
    private readonly string _tableName;
    private readonly TableDefinition _tableDef;
    private readonly LogicalIndex _logical;
    private readonly PhysicalIndex? _physical;
    private PortableDaoFields? _indexFields;

    internal PortableDaoIndex(
        PortableDaoDatabase database,
        string tableName,
        TableDefinition tableDef,
        LogicalIndex logical)
        : base(database.Runtime, PortableDaoTypeCatalog.IidIndex, [PortableDaoTypeCatalog.IidDao], "DAO.Index")
    {
        _database = database;
        _tableName = tableName;
        _tableDef = tableDef;
        _logical = logical;
        _physical = tableDef.PhysicalOf(logical);
    }

    public string Name => _logical.Name;

    protected override void OnFinalReleaseCore()
    {
        _indexFields?.Release();
        _indexFields = null;
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (_database.IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        IndexDescriptorRules rules = _database.Reader.Descriptor.IndexDescriptor;
        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdIndexName:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(_logical.Name));

            case PortableDaoTypeCatalog.DispIdIndexPrimary:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_logical.IndexType == rules.PrimaryKeyType));

            case PortableDaoTypeCatalog.DispIdIndexForeign:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_logical.IndexType == rules.ForeignKeyType));

            case PortableDaoTypeCatalog.DispIdIndexUnique:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_physical?.Unique(rules) ?? false));

            case PortableDaoTypeCatalog.DispIdIndexRequired:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_physical?.Required(rules) ?? false));

            case PortableDaoTypeCatalog.DispIdIndexIgnoreNulls:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_physical?.IgnoreNulls(rules) ?? false));

            case PortableDaoTypeCatalog.DispIdIndexClustered:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(false));

            case PortableDaoTypeCatalog.DispIdIndexDistinctCount:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt32(unchecked((int)(_physical?.UniqueEntryCount ?? 0u))));

            case PortableDaoTypeCatalog.DispIdIndexFields:
            {
                _database.Engine.ErrorBridge.Clear();
                if (_indexFields is null)
                {
                    List<ColumnDescriptor> cols = [];
                    if (_physical is not null)
                    {
                        foreach (IndexColumn ic in _physical.Columns)
                        {
                            ColumnDescriptor? col = _tableDef.Columns.FirstOrDefault(c => c.PhysicalNumber == ic.PhysicalNumber);
                            if (col is not null)
                            {
                                cols.Add(col);
                            }
                        }
                    }
                    _indexFields = new PortableDaoFields(_database, _tableName, cols, recordset: null);
                }
                _indexFields.AddRef();
                return OkHandle(_indexFields.Handle);
            }

            default:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.IndexMember", $"Index.{frame.Member.Name} is not implemented.");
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
    private readonly PortableDaoDatabase _database;
    private readonly string _name;
    private readonly short _recordsetType;
    private readonly BrowserTableCursor? _tableCursor;
    private readonly BrowserPopulationCursor? _populationCursor;
    private PortableDaoFields? _fields;
    private PortableDaoIndexes? _indexes;
    private int _closed;

    internal PortableDaoRecordset(
        PortableDaoDatabase database,
        string name,
        short recordsetType,
        BrowserTableCursor? tableCursor,
        BrowserPopulationCursor? populationCursor)
        : base(database.Runtime, PortableDaoTypeCatalog.IidRecordset, [PortableDaoTypeCatalog.IidDao], "DAO.Recordset")
    {
        _database = database;
        _name = name;
        _recordsetType = recordsetType;
        _tableCursor = tableCursor;
        _populationCursor = populationCursor;
    }

    public string Name => _name;
    public short RecordsetType => _recordsetType;
    public TableDefinition Table => _tableCursor?.Table ?? _populationCursor!.Table;
    public bool IsClosed => Volatile.Read(ref _closed) != 0 || _database.IsClosed;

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
            _database.UntrackRecordset(this);
        }
    }

    internal void CloseFromDatabase()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _tableCursor?.Close();
            _populationCursor?.Close();
        }
    }

    protected override void OnFinalReleaseCore()
    {
        Close();
        _fields?.Release();
        _fields = null;
        _indexes?.Release();
        _indexes = null;
        base.OnFinalReleaseCore();
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame)
    {
        if (frame.Member.DispId == PortableDaoTypeCatalog.DispIdRecordsetClose)
        {
            _database.Engine.ErrorBridge.Clear();
            Close();
            return OkVoid();
        }

        if (IsClosed)
        {
            return FailDao(_database.Engine.ErrorBridge, 3420, PortableDaoErrorBridge.ObjectInvalid);
        }

        switch (frame.Member.DispId)
        {
            case PortableDaoTypeCatalog.DispIdRecordsetName:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromText(_name));

            case PortableDaoTypeCatalog.DispIdRecordsetType:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt16(_recordsetType));

            case PortableDaoTypeCatalog.DispIdRecordsetBof:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_tableCursor?.Bof ?? _populationCursor!.Bof));

            case PortableDaoTypeCatalog.DispIdRecordsetEof:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_tableCursor?.Eof ?? _populationCursor!.Eof));

            case PortableDaoTypeCatalog.DispIdRecordsetNoMatch:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_tableCursor?.NoMatch ?? _populationCursor!.NoMatch));

            case PortableDaoTypeCatalog.DispIdRecordsetRecordCount:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt32(checked((int)(_tableCursor?.RecordCount ?? _populationCursor!.RecordCount))));

            case PortableDaoTypeCatalog.DispIdRecordsetBookmarkable:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(_recordsetType != PortableDaoTypeCatalog.DbOpenForwardOnly));

            case PortableDaoTypeCatalog.DispIdRecordsetUpdatable:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromBoolean(false));

            case PortableDaoTypeCatalog.DispIdRecordsetEditMode:
                _database.Engine.ErrorBridge.Clear();
                return OkValue(OwnedVariant.FromInt16(0));

            case PortableDaoTypeCatalog.DispIdRecordsetFields:
                _database.Engine.ErrorBridge.Clear();
                _fields ??= new PortableDaoFields(_database, _name, Table.Columns, recordset: this);
                _fields.AddRef();
                return OkHandle(_fields.Handle);

            case PortableDaoTypeCatalog.DispIdRecordsetIndexes:
                if (_tableCursor is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                _database.Engine.ErrorBridge.Clear();
                _indexes ??= new PortableDaoIndexes(_database, _name, Table);
                _indexes.AddRef();
                return OkHandle(_indexes.Handle);

            case PortableDaoTypeCatalog.DispIdRecordsetIndex when frame.InvokeKind == PortableInvokeKind.PropertyGet:
                if (_tableCursor is null)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
                }
                _database.Engine.ErrorBridge.Clear();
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
                _database.Engine.ErrorBridge.Clear();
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
                _database.Engine.ErrorBridge.Clear();
                return OkValue(ByteSafeArrayProjection.FromBytes(bm.Bookmark).ToOwnedVariant());
            }

            case PortableDaoTypeCatalog.DispIdRecordsetBookmark when frame.InvokeKind == PortableInvokeKind.PropertyPut:
            {
                if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                }
                if (!PortableNativeValueCodec.TryReadByteArray(frame.Arguments[0].Value, out byte[] bmBytes))
                {
                    return FailDao(_database.Engine.ErrorBridge, 3159, PortableDaoErrorBridge.InvalidBookmark);
                }
                BrowserOperationOutcome setBm = _tableCursor is not null ? _tableCursor.SetBookmark(bmBytes) : _populationCursor!.SetBookmark(bmBytes);
                if (!setBm.Succeeded)
                {
                    return FailBrowser(_database.Engine.ErrorBridge, setBm.Failure!);
                }
                _database.Engine.ErrorBridge.Clear();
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
                _database.Engine.ErrorBridge.Clear();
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
                _database.Engine.ErrorBridge.Clear();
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
                _database.Engine.ErrorBridge.Clear();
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
                _database.Engine.ErrorBridge.Clear();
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
                    if (_recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly)
                    {
                        return FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation);
                    }
                    if (!PortableNativeValueCodec.TryReadByteArray(frame.Arguments[1].Value, out byte[] startBm))
                    {
                        return FailDao(_database.Engine.ErrorBridge, 3159, PortableDaoErrorBridge.InvalidBookmark);
                    }
                    BrowserOperationOutcome bmRes = _tableCursor is not null ? _tableCursor.SetBookmark(startBm) : _populationCursor!.SetBookmark(startBm);
                    if (!bmRes.Succeeded)
                    {
                        return FailBrowser(_database.Engine.ErrorBridge, bmRes.Failure!);
                    }
                }
                return HandleMove(_tableCursor is not null ? _tableCursor.Move(rows) : _populationCursor!.Move(rows));
            }

            case PortableDaoTypeCatalog.DispIdRecordsetSeek:
                return HandleSeek(frame);

            case PortableDaoTypeCatalog.DispIdRecordsetCollect:
            {
                _fields ??= new PortableDaoFields(_database, _name, Table.Columns, recordset: this);
                OwnedVariant key = frame.Arguments[0].Value;
                int foundIndex = -1;
                if (PortableNativeValueCodec.TryReadString(key, out string fieldName))
                {
                    for (int i = 0; i < Table.Columns.Count; i++)
                    {
                        if (string.Equals(Table.Columns[i].Name, fieldName, StringComparison.OrdinalIgnoreCase))
                        {
                            foundIndex = i;
                            break;
                        }
                    }
                }
                else if (PortableNativeValueCodec.TryReadInt32(key, out int idx) && idx >= 0 && idx < Table.Columns.Count)
                {
                    foundIndex = idx;
                }
                else
                {
                    return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
                }

                if (foundIndex < 0)
                {
                    return FailDao(_database.Engine.ErrorBridge, 3265, PortableDaoErrorBridge.ItemNotFound);
                }

                return _fields.GetOrCreateField(foundIndex).ReadCurrentValue();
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
                    PortableDaoRecordset cloneRs = new(_database, _name, _recordsetType, cloned.Cursor, populationCursor: null);
                    _database.TrackClonedRecordset(cloneRs);
                    _database.Engine.ErrorBridge.Clear();
                    return OkHandle(cloneRs.Handle);
                }
                else
                {
                    BrowserPopulationCursorOpenResult cloned = _populationCursor!.Clone();
                    if (!cloned.Succeeded || cloned.Cursor is null)
                    {
                        return FailBrowser(_database.Engine.ErrorBridge, cloned.Failure!);
                    }
                    PortableDaoRecordset cloneRs = new(_database, _name, _recordsetType, tableCursor: null, cloned.Cursor);
                    _database.TrackClonedRecordset(cloneRs);
                    _database.Engine.ErrorBridge.Clear();
                    return OkHandle(cloneRs.Handle);
                }
            }

            case PortableDaoTypeCatalog.DispIdRecordsetEdit:
            case PortableDaoTypeCatalog.DispIdRecordsetAddNew:
            case PortableDaoTypeCatalog.DispIdRecordsetUpdate:
            case PortableDaoTypeCatalog.DispIdRecordsetDelete:
                return FailDao(_database.Engine.ErrorBridge, 3027, PortableDaoErrorBridge.ReadOnlyObject);

            default:
                return FailRefusal(_database.Engine.ErrorBridge, "NotImplemented.RecordsetMember", $"Recordset.{frame.Member.Name} is not implemented.");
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
            MoveOutcome.Moved or MoveOutcome.ReachedBoundary => ClearAndVoid(),
            MoveOutcome.NoCurrentRecord => FailDao(_database.Engine.ErrorBridge, 3021, PortableDaoErrorBridge.NoCurrentRecord),
            MoveOutcome.NotSupported => FailDao(_database.Engine.ErrorBridge, 3219, PortableDaoErrorBridge.InvalidOperation),
            _ => FailRefusal(_database.Engine.ErrorBridge, "NotModelled.MoveOutcome", $"MoveOutcome '{move.Outcome}' is not modelled."),
        };

        PortableServiceResult<OwnedVariant?> ClearAndVoid()
        {
            _database.Engine.ErrorBridge.Clear();
            return OkVoid();
        }
    }

    private PortableServiceResult<OwnedVariant?> HandleSeek(PortableCallFrame frame)
    {
        if (_tableCursor is null)
        {
            return FailDao(_database.Engine.ErrorBridge, 3251, PortableDaoErrorBridge.NotSupportedForType);
        }

        if (_tableCursor.Index is not { } currentIndex)
        {
            return FailDao(_database.Engine.ErrorBridge, 3019, PortableDaoErrorBridge.NoCurrentIndex);
        }

        if (!PortableNativeValueCodec.TryReadString(frame.Arguments[0].Value, out string opText) ||
            !PortableNativeValueCodec.TryParseSeekOperator(opText, out SeekOperator op))
        {
            return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
        }

        PhysicalIndex? phys = Table.PhysicalOf(currentIndex);
        if (phys is null)
        {
            return FailDao(_database.Engine.ErrorBridge, 3019, PortableDaoErrorBridge.NoCurrentIndex);
        }

        // Count supplied keys (Key1..Key13).
        List<OwnedVariant> suppliedKeys = [];
        for (int i = 1; i < frame.Arguments.Count; i++)
        {
            if (frame.Arguments[i].WasOmitted || PortableNativeValueCodec.IsMissingOrEmpty(frame.Arguments[i].Value))
            {
                break;
            }
            suppliedKeys.Add(frame.Arguments[i].Value);
        }

        if (suppliedKeys.Count == 0)
        {
            return FailDao(_database.Engine.ErrorBridge, 3001, PortableDaoErrorBridge.InvalidArgument);
        }

        if (suppliedKeys.Count > phys.Columns.Count)
        {
            return FailDao(_database.Engine.ErrorBridge, 3250, PortableDaoErrorBridge.CouldNotBuildKey);
        }

        SeekKey[] seekKeys = new SeekKey[suppliedKeys.Count];
        for (int k = 0; k < suppliedKeys.Count; k++)
        {
            int colNum = phys.Columns[k].PhysicalNumber;
            ColumnDescriptor? col = Table.Columns.FirstOrDefault(c => c.PhysicalNumber == colNum);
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

        BrowserSeekResult seekRes = _tableCursor.Seek(op, seekKeys);
        if (!seekRes.Succeeded)
        {
            return FailBrowser(_database.Engine.ErrorBridge, seekRes.Failure!);
        }

        _database.Engine.ErrorBridge.Clear();
        return OkVoid();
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
                PortableDaoEnumeratorObject wrapper = new(Runtime, enumerator);
                return OkHandle(wrapper.Handle);
            }

            default:
                return PortableServiceResult.Fail<OwnedVariant?>(
                    PortableDaoErrorBridge.MakeRefusal("NotImplemented.ErrorsMember", $"Errors.{frame.Member.Name} is not implemented.", DaoSourceName));
        }
    }
}

/// <summary>Portable <c>DAO.Error</c> item representing one snapshot entry in <c>DBEngine.Errors</c> (<c>T-INT-46</c>).</summary>
public sealed class PortableDaoError : PortableDaoObjectBase
{
    private readonly PortableDaoErrorEntry _entry;

    internal PortableDaoError(PortableDaoDbEngine engine, PortableDaoErrorEntry entry)
        : base(engine.Runtime, PortableDaoTypeCatalog.IidError, [], "DAO.Error")
    {
        _entry = entry;
    }

    protected override PortableServiceResult<OwnedVariant?> InvokeMemberCore(PortableCallFrame frame) =>
        frame.Member.DispId switch
        {
            PortableDaoTypeCatalog.DispIdErrorNumber => OkValue(OwnedVariant.FromInt32(_entry.Number)),
            PortableDaoTypeCatalog.DispIdErrorSource => OkValue(OwnedVariant.FromText(_entry.Source)),
            PortableDaoTypeCatalog.DispIdErrorDescription => OkValue(OwnedVariant.FromText(_entry.Description)),
            PortableDaoTypeCatalog.DispIdErrorHelpFile => OkValue(OwnedVariant.FromText(_entry.HelpFile)),
            PortableDaoTypeCatalog.DispIdErrorHelpContext => OkValue(OwnedVariant.FromInt32(_entry.HelpContext)),
            _ => PortableServiceResult.Fail<OwnedVariant?>(
                PortableDaoErrorBridge.MakeRefusal("NotImplemented.ErrorMember", $"Error.{frame.Member.Name} is not implemented.", DaoSourceName)),
        };
}
