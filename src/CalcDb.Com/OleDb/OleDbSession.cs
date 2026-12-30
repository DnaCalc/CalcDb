using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Sql;
using CalcDb.Sql.Planning;

namespace CalcDb.Com.OleDb;

/// <summary>
/// <see cref="ISqlSessionHost"/> adapter over <see cref="OleDbOpenDatabase"/> and an OLE DB session's
/// <see cref="TransactionCoordinator"/> so <see cref="ComSqlDatabase"/> executes Access SQL directly over shared
/// <c>CalcDb.Sql</c> / <c>CalcDb.Isam</c> / <c>CalcDb.Catalog</c> without touching DAO or ADO (II-14 §27).
/// </summary>
internal sealed class OleDbSqlSessionHost : ISqlSessionHost
{
    private readonly OleDbOpenDatabase _database;
    private readonly TransactionCoordinator _transactions;
    private readonly Func<string, bool> _isTableInUse;
    private readonly Action _onLocalSchemaInvalidated;
    private readonly Action _onCommittedSchemaPublished;

    public OleDbSqlSessionHost(
        OleDbOpenDatabase database,
        TransactionCoordinator transactions,
        Func<string, bool> isTableInUse,
        Action onLocalSchemaInvalidated,
        Action onCommittedSchemaPublished)
    {
        _database = database;
        _transactions = transactions;
        _isTableInUse = isTableInUse;
        _onLocalSchemaInvalidated = onLocalSchemaInvalidated;
        _onCommittedSchemaPublished = onCommittedSchemaPublished;
    }

    public CatalogSnapshot Catalog => _database.Session.Catalog;
    public FormatDescriptor Format => _database.Session.Format;
    public PageCache Cache => _database.Session.Cache;
    public ulong PageCount =>
        _transactions.OverlayOf(_database.Session.Cache) is { } overlay
            ? PageAllocator.ExtentOf(_database.Session.Cache, _database.Session.PageCount, overlay)
            : _database.Session.PageCount;
    public bool ReadOnly => _database.IsReadOnly;
    public TransactionCoordinator Transactions => _transactions;
    public QueryCatalog? Queries => _database.Session.ReadQueries(out _, _transactions.OverlayOf(Cache));
    public TextSortOrder? SortOrder => _database.Header.SortOrder;

    public ExpressionContext CreateExpressionContext(ExpressionUse use) =>
        _database.Session.CreateExpressionContext(use);

    public TableDefinition? Definition(CatalogEntry entry, out string? failure) =>
        _database.Session.Definition(entry, out failure);

    public TableEditContext? EditContext(CatalogEntry entry, out string? failure) =>
        _database.Session.EditContext(entry, out failure);

    public SchemaWriter? OpenSchemaWriter(out string? failure) =>
        _database.Session.OpenSchemaWriter(out failure, _transactions.OverlayOf(Cache));

    public void SqlSchemaPublished(ulong extentPages) =>
        _database.Session.SqlSchemaPublished(
            extentPages,
            _isTableInUse,
            _transactions.Depth > 0 ? _onLocalSchemaInvalidated : _onCommittedSchemaPublished);

    public IReadOnlyList<Relationship>? Relationships(out string? failure) =>
        _database.Session.Relationships(out failure);

    public bool IsTableInUse(string tableName) => _isTableInUse(tableName);
}

/// <summary>
/// <see cref="ComSqlDatabase"/> subclass exposing <see cref="OleDbSessionObject.ActivePlanCache"/> and
/// <see cref="ISqlDatabase.SchemaGeneration"/> without modifying unowned <c>CalcDb.Com.Core</c> (Perf-7, W-L5, W-14).
/// </summary>
internal sealed class OleDbSqlDatabase(OleDbSqlSessionHost host, OleDbSessionObject session) : ComSqlDatabase(host), ISqlDatabase
{
    public override PreparedPlanCache? PlanCache => session.ActivePlanCache;

    public override long SchemaGeneration => session.Transactions.Depth == 0 ? session.PlanCache.CurrentSchemaGeneration : 0;
}

/// <summary>
/// OLE DB Session object (W-L5/factory-rowset &amp; W-L5/commands-updates-consumers <c>wqqp</c>; II-14 §§27, 29–30;
/// R-OLEDB-1 <c>OLE-ACT</c>, <c>OLE-PROP</c>, <c>OLE-TXN</c>, <c>OLE-MANAGED</c>; <c>T-PLAT-51/55/56</c>).
/// Implements <c>IOpenRowset</c>, <c>ISessionProperties</c>, <c>IGetDataSource</c>, <c>IDBCreateCommand</c>,
/// <c>ITransactionLocal</c>/<c>ITransaction</c>, <c>IDBSchemaRowset</c>, and <c>ISupportErrorInfo</c>.
/// Honestly refuses distributed <c>ITransactionJoin</c> (<c>E_NOINTERFACE</c>).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "A COM object: its TransactionCoordinator and ComSqlDatabase end at final Release (OnFinalRelease).")]
internal sealed unsafe class OleDbSessionObject : ComObject
{
    private static readonly nint OpenRowsetVtable = BuildOpenRowsetVtable();
    private static readonly nint SessionPropertiesVtable = BuildSessionPropertiesVtable();
    private static readonly nint GetDataSourceVtable = BuildGetDataSourceVtable();
    private static readonly nint CreateCommandVtable = BuildCreateCommandVtable();
    private static readonly nint TransactionLocalVtable = BuildTransactionLocalVtable();
    private static readonly nint SchemaRowsetVtable = BuildSchemaRowsetVtable();
    private static readonly nint SupportErrorInfoVtable = OleDbErrorPublisher.BuildSupportErrorInfoVtable(&InterfaceSupportsErrorInfoEntry);

    private readonly OleDbDataSourceObject _dataSource;
    private readonly TransactionCoordinator _transactions;
    private readonly PreparedPlanCache _planCache = new();
    private readonly ComSqlDatabase _sql;
    private readonly List<WeakReference<OleDbRowsetObject>> _rowsets = [];
    private readonly Lock _txnLockGate = new();
    private List<ulong>? _txnExternalDdlLocks;
    private List<ulong>? _txnExternalPageLocks;

    private readonly Stack<int> _isolationLevels = new();
    private int _autoCommitIsolationLevel = OleDbConstants.ISOLATIONLEVEL_READCOMMITTED;
    private int _activeTransactionLevel;
    private int _activeIsolationLevel = OleDbConstants.ISOLATIONLEVEL_READCOMMITTED;
    private Guid _activeUow;
    private bool _hasUnresolvedOutcome;
    private bool _disposed;

    private OleDbSessionObject(OleDbDataSourceObject dataSource)
        : base(
            OpenRowsetVtable,
            SessionPropertiesVtable,
            GetDataSourceVtable,
            CreateCommandVtable,
            TransactionLocalVtable,
            SchemaRowsetVtable,
            SupportErrorInfoVtable)
    {
        bool addedRef = false;
        bool registered = false;
        TransactionCoordinator? tx = null;
        ComSqlDatabase? sql = null;
        try
        {
            _dataSource = dataSource;
            _dataSource.AddRef();
            addedRef = true;
            _dataSource.RegisterSession(this);
            registered = true;

            OleDbOpenDatabase db = _dataSource.Database ?? throw new InvalidOperationException("Data source is not initialized.");
            LockerId locker = ComDatabaseSession.NextLocker();
            tx = new TransactionCoordinator(locker)
            {
                Publisher = db.IsReadOnly ? null : new PoolCoordinatedPublicationTarget(db.FullPath, new LockerAttributedPublicationTarget(db.Session, locker), "OLE DB"),
                WaitPolicy = LockWaitPolicy.Default,
            };
            var host = new OleDbSqlSessionHost(db, tx, _ => false, InvalidateSqlCache, _dataSource.InvalidateAllSessionsSqlCache);
            sql = new OleDbSqlDatabase(host, this);
            _transactions = tx;
            _sql = sql;
        }
        catch
        {
            sql?.Dispose();
            tx?.Dispose();
            if (registered)
            {
                _dataSource!.UnregisterSession(this);
            }
            if (addedRef)
            {
                _dataSource!.Release();
            }
            AbortConstruction();
            throw;
        }
    }

    public OleDbDataSourceObject DataSource => _dataSource;
    public bool IsReadOnly => _dataSource.Database?.IsReadOnly ?? true;
    internal TransactionCoordinator Transactions => _transactions;
    internal ComSqlDatabase Sql => _sql;
    internal PreparedPlanCache PlanCache => _planCache;
    internal PreparedPlanCache? ActivePlanCache => _transactions.Depth == 0 ? _planCache : null;
    public int ActiveTransactionLevel => _activeTransactionLevel;
    public bool HasUnresolvedOutcome => _hasUnresolvedOutcome;
    public string? LastRefusalReason { get; private set; }

    internal void InvalidateSqlCache()
    {
        _sql?.Forget();
        _planCache.InvalidateSchema();
    }

    /// <summary>
    /// Retain external companion DDL exclusive table locks for the lifetime of an active OLE DB manual transaction
    /// (<c>ITransactionLocal</c>, Gate 4 Finding #1). Released on outermost <c>Commit</c>/<c>Abort</c> or final release.
    /// </summary>
    internal void TrackTxnExternalDdlLocks(List<ulong>? tableDefPages)
    {
        if (tableDefPages is null || tableDefPages.Count == 0)
        {
            return;
        }
        lock (_txnLockGate)
        {
            (_txnExternalDdlLocks ??= []).AddRange(tableDefPages);
        }
    }

    /// <summary>
    /// Retain external companion DML page write locks for the lifetime of an active OLE DB manual transaction
    /// (<c>ITransactionLocal</c>, Gate 4 Finding #1). Released on outermost <c>Commit</c>/<c>Abort</c> or final release.
    /// </summary>
    internal void TrackTxnExternalPageLocks(List<ulong>? dataPages)
    {
        if (dataPages is null || dataPages.Count == 0)
        {
            return;
        }
        lock (_txnLockGate)
        {
            (_txnExternalPageLocks ??= []).AddRange(dataPages);
        }
    }

    internal void ReleaseAllTxnExternalLocks()
    {
        List<ulong>? pageLocks;
        List<ulong>? ddlLocks;
        lock (_txnLockGate)
        {
            pageLocks = _txnExternalPageLocks;
            _txnExternalPageLocks = null;
            ddlLocks = _txnExternalDdlLocks;
            _txnExternalDdlLocks = null;
        }
        if (_dataSource.Database is { } db)
        {
            ExternalSqlLockGuard.ReleasePageLocks(db.Session, pageLocks);
            ExternalSqlLockGuard.ReleaseDdlLocks(db.Session, ddlLocks);
        }
    }

    internal PageSource CurrentPageSource()
    {
        OleDbOpenDatabase db = _dataSource.Database!;
        return new PageSource(db.Cache, _transactions.OverlayOf(db.Cache));
    }

    internal ulong CurrentPageCount()
    {
        OleDbOpenDatabase db = _dataSource.Database!;
        PrivateOverlay? overlay = _transactions.OverlayOf(db.Cache);
        return overlay is null ? db.PageCount : PageAllocator.ExtentOf(db.Cache, db.PageCount, overlay);
    }

    internal void RegisterRowset(OleDbRowsetObject rowset)
    {
        PruneRowsets();
        _rowsets.Add(new WeakReference<OleDbRowsetObject>(rowset));
    }

    private void PruneRowsets()
    {
        for (int i = _rowsets.Count - 1; i >= 0; i--)
        {
            if (!_rowsets[i].TryGetTarget(out _))
            {
                _rowsets.RemoveAt(i);
            }
        }
    }

    private void RefreshRowsetsCursors()
    {
        for (int i = _rowsets.Count - 1; i >= 0; i--)
        {
            if (_rowsets[i].TryGetTarget(out OleDbRowsetObject? rs))
            {
                rs.RefreshCursorsForCurrentPageSource();
            }
            else
            {
                _rowsets.RemoveAt(i);
            }
        }
    }

    private void NotifyRowsetsTransactionCompleted(bool committed)
    {
        for (int i = _rowsets.Count - 1; i >= 0; i--)
        {
            if (_rowsets[i].TryGetTarget(out OleDbRowsetObject? rs))
            {
                rs.NotifyTransactionCompleted(committed);
            }
            else
            {
                _rowsets.RemoveAt(i);
            }
        }
    }

    public static int Create(OleDbDataSourceObject dataSource, nint outer, in Guid iid, nint* result)
    {
        if (result is null)
        {
            return HResults.E_POINTER;
        }
        *result = 0;
        if (outer != 0)
        {
            if (iid != ComIids.IUnknown)
            {
                return OleDbHResults.DB_E_NOAGGREGATION;
            }
            return new OleDbSessionObject(dataSource).Aggregate(outer, iid, result);
        }
        return new OleDbSessionObject(dataSource).Publish(iid, result);
    }

    protected override int HeadFor(in Guid iid)
    {
        if (iid == OleDbIids.IOpenRowset) return 0;
        if (iid == OleDbIids.ISessionProperties) return 1;
        if (iid == OleDbIids.IGetDataSource) return 2;
        if (iid == OleDbIids.IDBCreateCommand) return 3;
        if (iid == OleDbIids.ITransaction || iid == OleDbIids.ITransactionLocal) return 4;
        if (iid == OleDbIids.IDBSchemaRowset) return 5;
        if (iid == OleDbIids.ISupportErrorInfo) return 6;
        // Distributed transactions (ITransactionJoin) remain explicitly refused (E_NOINTERFACE; II-14 §29).
        return -1;
    }

    protected override void OnFinalRelease()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            while (_transactions.Depth > 0)
            {
                _ = _transactions.Rollback();
            }
            _isolationLevels.Clear();
            _activeTransactionLevel = 0;
            if (_dataSource.Database is { IsReadOnly: false } db && !db.Session.Closed)
            {
                _ = db.Session.CloseCommit(_transactions);
            }
        }
        catch (Exception)
        {
            // Never throw out of final COM Release.
        }
        finally
        {
            ReleaseAllTxnExternalLocks();
            _planCache.Clear();
            _sql.Dispose();
            _transactions.Dispose();
            _dataSource.UnregisterSession(this);
            _dataSource.Release();
        }
    }

    // --- IOpenRowset ---

    private int OpenRowsetCore(
        nint outer,
        DbId* tableId,
        DbId* indexId,
        in Guid iid,
        uint propSetCount,
        DbPropSet* propSets,
        nint* rowsetOut)
    {
        if (rowsetOut is not null)
        {
            *rowsetOut = 0;
        }

        if (tableId is null)
        {
            return HResults.E_INVALIDARG;
        }

        if (indexId is not null)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }

        if (outer != 0 && iid != ComIids.IUnknown)
        {
            return OleDbHResults.DB_E_NOAGGREGATION;
        }

        bool isSupportedRowsetIid =
            iid == ComIids.IUnknown
            || iid == OleDbIids.IRowset
            || iid == OleDbIids.IRowsetInfo
            || iid == OleDbIids.IAccessor
            || iid == OleDbIids.IColumnsInfo
            || iid == OleDbIids.IRowsetLocate
            || iid == OleDbIids.IRowsetChange
            || iid == OleDbIids.IRowsetUpdate
            || iid == OleDbIids.IConvertType
            || iid == OleDbIids.ISupportErrorInfo;

        if (!isSupportedRowsetIid)
        {
            return HResults.E_NOINTERFACE;
        }

        string? tableName = tableId->TryReadName();
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return OleDbHResults.DB_E_NOTABLE;
        }

        OleDbOpenDatabase? db = _dataSource.Database;
        if (db is null)
        {
            return HResults.E_UNEXPECTED;
        }

        if (!db.TryResolveTable(tableName, out CatalogEntry? entry, out TableDefinition? definition, out _) || entry is null || definition is null)
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_NOTABLE, OleDbIids.IOpenRowset, $"Table '{tableName}' does not exist.", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.DB_E_NOTABLE;
        }

        bool allowUpdates = !db.IsReadOnly;
        int propHr = OleDbRowsetProperties.Negotiate(iid, propSetCount, propSets, out OleDbRowsetProperties effectiveProps, allowUpdates: allowUpdates);
        if (propHr < 0)
        {
            OleDbErrorPublisher.PublishSingle(propHr, OleDbIids.IOpenRowset, "One or more required rowset properties could not be satisfied.", clsid: _dataSource.IdentityInfo.Clsid);
            return propHr;
        }

        // Verify 100% QueryInterface agreement with negotiated effective properties (OLE-PROP, II-14 §27).
        if ((iid == OleDbIids.IRowsetLocate && !effectiveProps.IRowsetLocate)
            || (iid == OleDbIids.IRowsetChange && !effectiveProps.IRowsetChange)
            || (iid == OleDbIids.IRowsetUpdate && !effectiveProps.IRowsetUpdate))
        {
            return HResults.E_NOINTERFACE;
        }

        PageSource source = CurrentPageSource();
        TableCursor? fetchCursor = TableCursor.Open(source, db.Format, definition, CurrentPageCount(), (ulong)entry.Id, out _);
        if (fetchCursor is null)
        {
            return OleDbHResults.E_FAIL;
        }

        TableCursor? readCursor = fetchCursor.Clone(out _);
        if (readCursor is null)
        {
            fetchCursor.Dispose();
            return OleDbHResults.E_FAIL;
        }

        if (rowsetOut is null)
        {
            readCursor.Dispose();
            fetchCursor.Dispose();
            return propHr;
        }

        int createHr = OleDbRowsetObject.Create(this, db, entry, definition, fetchCursor, readCursor, effectiveProps, outer, iid, rowsetOut);
        if (createHr < 0)
        {
            return createHr;
        }

        return propHr;
    }

    // --- IDBCreateCommand ---

    private int CreateCommandCore(nint outer, in Guid iid, nint* commandOut)
    {
        if (commandOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *commandOut = 0;
        if (_dataSource.Database is null)
        {
            return HResults.E_UNEXPECTED;
        }
        return OleDbCommandObject.Create(this, outer, iid, commandOut);
    }

    // --- ITransactionLocal / ITransaction (W-05/resolution-live-rollback; T-PLAT-56, OLE-TXN) ---

    private int StartTransactionCore(int isoLevel, uint isoFlags, nint pOtherOptions, uint* pulTransactionLevel)
    {
        LastRefusalReason = null;
        if (pulTransactionLevel is not null) *pulTransactionLevel = 0;

        if (_hasUnresolvedOutcome)
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_INDOUBT, OleDbIids.ITransactionLocal, "Previous transaction outcome is unresolved; call Abort to resolve before starting a new transaction.", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_INDOUBT;
        }

        if (pOtherOptions != 0 || isoFlags != 0)
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_NOTSUPPORTED, OleDbIids.ITransactionLocal, "Transaction options/flags are not supported.", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_NOTSUPPORTED;
        }

        // r-oledb-1-native/oledb-params-update-and-txn-accdb: ACEOLEDB admits CHAOS (0x10), READUNCOMMITTED (0x100),
        // and READCOMMITTED (0x1000) and refuses REPEATABLEREAD (0x10000), SERIALIZABLE (0x100000), and
        // UNSPECIFIED (-1 / 0xFFFFFFFF) with XACT_E_ISOLATIONLEVEL (0x8004D008).
        if (isoLevel is not (OleDbConstants.ISOLATIONLEVEL_CHAOS
            or OleDbConstants.ISOLATIONLEVEL_READUNCOMMITTED
            or OleDbConstants.ISOLATIONLEVEL_READCOMMITTED))
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_ISOLATIONLEVEL, OleDbIids.ITransactionLocal, $"Isolation level 0x{isoLevel:X} is not supported.", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_ISOLATIONLEVEL;
        }

        // r-oledb-1-native/oledb-params-update-and-txn-accdb: nested StartTransaction levels 1..N backed by TransactionCoordinator.
        MutationError? beginErr = _transactions.BeginTrans(out MutationOpen beginOpen, out string? beginDetail);
        if (beginErr is { } err)
        {
            int hr = err.Number == MutationError.TooManyTransactions
                ? OleDbHResults.XACT_E_XTIONEXISTS
                : OleDbHResults.XACT_E_NOTSUPPORTED;
            OleDbErrorPublisher.PublishSingle(hr, OleDbIids.ITransactionLocal, $"BeginTrans failed with error {err.Number}.", minor: (uint)err.Number, clsid: _dataSource.IdentityInfo.Clsid);
            return hr;
        }
        if (beginOpen != MutationOpen.None)
        {
            LastRefusalReason = beginDetail ?? $"NotModelled.Edit.{beginOpen}";
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_NOTSUPPORTED, OleDbIids.ITransactionLocal, LastRefusalReason, clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_NOTSUPPORTED;
        }

        _isolationLevels.Push(isoLevel);
        _activeTransactionLevel = _transactions.Depth;
        _activeIsolationLevel = isoLevel;
        _activeUow = Guid.NewGuid();
        _hasUnresolvedOutcome = false;
        RefreshRowsetsCursors();
        if (pulTransactionLevel is not null) *pulTransactionLevel = (uint)_activeTransactionLevel;
        return HResults.S_OK;
    }

    private int CommitCore(int fRetaining, uint grfTC, uint grfRM)
    {
        if (_hasUnresolvedOutcome)
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_INDOUBT, OleDbIids.ITransaction, "Previous transaction outcome is unresolved; call Abort to resolve.", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_INDOUBT;
        }
        if (_activeTransactionLevel == 0)
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_NOTRANSACTION, OleDbIids.ITransaction, "No transaction is currently active on this session.", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_NOTRANSACTION;
        }
        if (grfRM != 0)
        {
            return OleDbHResults.XACT_E_NOTSUPPORTED;
        }
        // r-oledb-1-native/oledb-params-update-and-txn-accdb: ACEOLEDB admits exact values XACTTC_NONE (0),
        // XACTTC_SYNC_PHASEONE (1), XACTTC_SYNC (2), and XACTTC_ASYNC (4) on Commit (refuse contradictory combinations).
        if (grfTC is not (OleDbConstants.XACTTC_NONE
            or OleDbConstants.XACTTC_SYNC_PHASEONE
            or OleDbConstants.XACTTC_SYNC
            or OleDbConstants.XACTTC_ASYNC))
        {
            return OleDbHResults.XACT_E_NOTSUPPORTED;
        }

        int committedIso = _activeIsolationLevel;
        ResolutionOutcome outcome = _transactions.CommitTrans(options: 0);
        if (outcome.Error is { } err)
        {
            _activeTransactionLevel = _transactions.Depth;
            while (_isolationLevels.Count > _activeTransactionLevel)
            {
                _isolationLevels.Pop();
            }
            _activeIsolationLevel = _isolationLevels.Count > 0
                ? _isolationLevels.Peek()
                : OleDbConstants.ISOLATIONLEVEL_READCOMMITTED;
            if (_activeTransactionLevel == 0 && !_hasUnresolvedOutcome)
            {
                ReleaseAllTxnExternalLocks();
            }
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_COMMITFAILED, OleDbIids.ITransaction, $"Transaction commit failed (error {err.Number}).", minor: (uint)err.Number, clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_COMMITFAILED;
        }
        if (outcome.Open != MutationOpen.None)
        {
            // Uncertain / unresolved commit outcome (W-05/resolution-live-rollback): never replay accepted writes!
            _hasUnresolvedOutcome = true;
            _activeTransactionLevel = _transactions.Depth;
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_INDOUBT, OleDbIids.ITransaction, outcome.Detail ?? $"Uncertain transaction commit outcome ({outcome.Open}).", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_INDOUBT;
        }

        _hasUnresolvedOutcome = false;
        if (_isolationLevels.Count > 0)
        {
            _isolationLevels.Pop();
        }
        _activeTransactionLevel = _transactions.Depth;
        _activeIsolationLevel = _isolationLevels.Count > 0
            ? _isolationLevels.Peek()
            : OleDbConstants.ISOLATIONLEVEL_READCOMMITTED;

        // Wave 207 Track 1 2PL: retain external companion page/DDL locks across inner nested commits;
        // release ONLY when the outermost transaction settles (_activeTransactionLevel == 0).
        if (_activeTransactionLevel == 0)
        {
            ReleaseAllTxnExternalLocks();
            _dataSource.InvalidateAllSessionsSqlCache();
            NotifyRowsetsTransactionCompleted(committed: true);
        }
        else
        {
            InvalidateSqlCache();
            RefreshRowsetsCursors();
        }

        if (fRetaining != 0)
        {
            if (_transactions.BeginTrans(out MutationOpen retainOpen, out string? retainDetail) is null && retainOpen == MutationOpen.None)
            {
                _isolationLevels.Push(committedIso);
                _activeTransactionLevel = _transactions.Depth;
                _activeIsolationLevel = committedIso;
                _activeUow = Guid.NewGuid();
                RefreshRowsetsCursors();
            }
            else
            {
                if (retainOpen != MutationOpen.None)
                {
                    LastRefusalReason = retainDetail ?? $"NotModelled.Edit.{retainOpen}";
                }
                return OleDbHResults.XACT_E_CANTRETAIN;
            }
        }

        return HResults.S_OK;
    }

    private int AbortCore(nint pboidReason, int fRetaining, int fAsync)
    {
        _ = pboidReason;
        if (fAsync != 0)
        {
            return OleDbHResults.XACT_E_NOASYNC;
        }
        if (_activeTransactionLevel == 0 && !_hasUnresolvedOutcome)
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_NOTRANSACTION, OleDbIids.ITransaction, "No transaction is currently active on this session.", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_NOTRANSACTION;
        }

        int abortedIso = _activeIsolationLevel;
        if (_hasUnresolvedOutcome)
        {
            // Drive W-05/resolution-live-rollback on unresolved transaction continuation without replaying accepted effects.
            ResolutionReceipt rbReceipt = _transactions.ResolveLiveRollback(cancellation: CancellationToken.None);
            _hasUnresolvedOutcome = rbReceipt.LogicalScopeOutcome != ResolutionLogicalOutcome.RolledBack;
            _activeTransactionLevel = _transactions.Depth;
            while (_isolationLevels.Count > _activeTransactionLevel)
            {
                _isolationLevels.Pop();
            }
            _activeIsolationLevel = _isolationLevels.Count > 0
                ? _isolationLevels.Peek()
                : OleDbConstants.ISOLATIONLEVEL_READCOMMITTED;
            if (!_hasUnresolvedOutcome && _activeTransactionLevel == 0)
            {
                ReleaseAllTxnExternalLocks();
            }
            InvalidateSqlCache();
            if (_activeTransactionLevel == 0)
            {
                NotifyRowsetsTransactionCompleted(committed: false);
            }
            else
            {
                RefreshRowsetsCursors();
            }
            if (_hasUnresolvedOutcome)
            {
                return OleDbHResults.XACT_E_INDOUBT;
            }
            if (fRetaining != 0)
            {
                if (_transactions.BeginTrans(out MutationOpen retainOpen, out string? retainDetail) is null && retainOpen == MutationOpen.None)
                {
                    _isolationLevels.Push(abortedIso);
                    _activeTransactionLevel = _transactions.Depth;
                    _activeIsolationLevel = abortedIso;
                    _activeUow = Guid.NewGuid();
                    RefreshRowsetsCursors();
                }
                else
                {
                    if (retainOpen != MutationOpen.None)
                    {
                        LastRefusalReason = retainDetail ?? $"NotModelled.Edit.{retainOpen}";
                    }
                    return OleDbHResults.XACT_E_CANTRETAIN;
                }
            }
            return HResults.S_OK;
        }

        ResolutionOutcome outcome = _transactions.Rollback();
        if (outcome.Error is { } err)
        {
            _activeTransactionLevel = _transactions.Depth;
            while (_isolationLevels.Count > _activeTransactionLevel)
            {
                _isolationLevels.Pop();
            }
            _activeIsolationLevel = _isolationLevels.Count > 0
                ? _isolationLevels.Peek()
                : OleDbConstants.ISOLATIONLEVEL_READCOMMITTED;
            if (_activeTransactionLevel == 0 && !_hasUnresolvedOutcome)
            {
                ReleaseAllTxnExternalLocks();
            }
            OleDbErrorPublisher.PublishSingle(OleDbHResults.E_FAIL, OleDbIids.ITransaction, $"Transaction abort failed (error {err.Number}).", minor: (uint)err.Number, clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.E_FAIL;
        }
        if (outcome.Open != MutationOpen.None)
        {
            _hasUnresolvedOutcome = true;
            _activeTransactionLevel = _transactions.Depth;
            OleDbErrorPublisher.PublishSingle(OleDbHResults.XACT_E_INDOUBT, OleDbIids.ITransaction, outcome.Detail ?? $"Uncertain rollback outcome ({outcome.Open}).", clsid: _dataSource.IdentityInfo.Clsid);
            return OleDbHResults.XACT_E_INDOUBT;
        }

        if (_isolationLevels.Count > 0)
        {
            _isolationLevels.Pop();
        }
        _activeTransactionLevel = _transactions.Depth;
        _activeIsolationLevel = _isolationLevels.Count > 0
            ? _isolationLevels.Peek()
            : OleDbConstants.ISOLATIONLEVEL_READCOMMITTED;

        // Wave 207 Track 1 2PL: retain external companion page/DDL locks until outermost transaction ends.
        if (_activeTransactionLevel == 0)
        {
            ReleaseAllTxnExternalLocks();
            InvalidateSqlCache();
            NotifyRowsetsTransactionCompleted(committed: false);
        }
        else
        {
            InvalidateSqlCache();
            RefreshRowsetsCursors();
        }

        if (fRetaining != 0)
        {
            if (_transactions.BeginTrans(out MutationOpen retainOpen, out string? retainDetail) is null && retainOpen == MutationOpen.None)
            {
                _isolationLevels.Push(abortedIso);
                _activeTransactionLevel = _transactions.Depth;
                _activeIsolationLevel = abortedIso;
                _activeUow = Guid.NewGuid();
                RefreshRowsetsCursors();
            }
            else
            {
                if (retainOpen != MutationOpen.None)
                {
                    LastRefusalReason = retainDetail ?? $"NotModelled.Edit.{retainOpen}";
                }
                return OleDbHResults.XACT_E_CANTRETAIN;
            }
        }

        return HResults.S_OK;
    }

    private int GetTransactionInfoCore(XactTransInfo* pInfo)
    {
        if (pInfo is null)
        {
            return HResults.E_INVALIDARG;
        }
        if (_activeTransactionLevel == 0)
        {
            return OleDbHResults.XACT_E_NOTRANSACTION;
        }
        *pInfo = new XactTransInfo
        {
            Uow = _activeUow,
            IsoLevel = _activeIsolationLevel,
            IsoFlags = 0,
            GrfTcSupported = OleDbConstants.XACTTC_SYNC,
            GrfRmSupported = 0,
            GrfTcSupportedRetaining = 0,
            GrfRmSupportedRetaining = 0,
        };
        return HResults.S_OK;
    }

    private int GetOptionsObjectCore(nint* ppOptions)
    {
        if (ppOptions is not null) *ppOptions = 0;
        LastRefusalReason = "NotModelled.OleDbTransactionOptions";
        return OleDbHResults.DB_E_NOTSUPPORTED;
    }

    // --- IDBSchemaRowset ---

    private int GetSchemaRowsetCore(
        nint outer,
        in Guid schemaGuid,
        uint restrictionCount,
        NativeVariant* restrictions,
        in Guid iid,
        uint propSetCount,
        DbPropSet* propSets,
        nint* rowsetOut)
    {
        LastRefusalReason = null;
        OleDbOpenDatabase? db = _dataSource.Database;
        if (db is null)
        {
            if (rowsetOut is not null) *rowsetOut = 0;
            return HResults.E_UNEXPECTED;
        }
        int hr = OleDbSchemaRowsets.GetRowset(this, db, outer, schemaGuid, restrictionCount, restrictions, iid, propSetCount, propSets, rowsetOut, out string? refusal);
        LastRefusalReason = refusal;
        return hr;
    }

    // --- ISessionProperties ---

    private int GetSessionPropertiesCore(uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets)
    {
        if (outSetCount is null || outSets is null)
        {
            return HResults.E_INVALIDARG;
        }
        *outSetCount = 0;
        *outSets = null;
        if (idSetCount > 0 && idSets is null)
        {
            return HResults.E_INVALIDARG;
        }

        var requests = new List<(Guid SetGuid, uint[] Ids)>();
        if (idSetCount == 0)
        {
            requests.Add((OleDbPropSetGuids.Session, [OleDbPropIds.SessAutoCommitIsoLevels]));
        }
        else
        {
            for (uint i = 0; i < idSetCount; i++)
            {
                ref DbPropIdSet req = ref idSets[i];
                if (req.PropertyIdCount > 0 && req.PropertyIds is null)
                {
                    return HResults.E_INVALIDARG;
                }
                if (req.PropertySetGuid == OleDbPropSetGuids.SessionAll || (req.PropertySetGuid == OleDbPropSetGuids.Session && req.PropertyIdCount == 0))
                {
                    requests.Add((OleDbPropSetGuids.Session, [OleDbPropIds.SessAutoCommitIsoLevels]));
                }
                else
                {
                    uint[] ids = new uint[req.PropertyIdCount];
                    for (uint j = 0; j < req.PropertyIdCount; j++)
                    {
                        ids[j] = req.PropertyIds[j];
                    }
                    requests.Add((req.PropertySetGuid, ids));
                }
            }
        }

        DbPropSet* resultSets = OleDbTaskMem.AllocZeroed<DbPropSet>((nuint)requests.Count);
        if (requests.Count > 0 && resultSets is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }

        int total = 0;
        int succeeded = 0;
        bool anyUnknownSet = false;
        try
        {
            for (int s = 0; s < requests.Count; s++)
            {
                (Guid setGuid, uint[] ids) = requests[s];
                resultSets[s].PropertySetGuid = setGuid;
                resultSets[s].PropertyCount = (uint)ids.Length;
                if (ids.Length == 0)
                {
                    if (setGuid != OleDbPropSetGuids.Session) anyUnknownSet = true;
                    continue;
                }
                DbProp* props = OleDbTaskMem.AllocZeroed<DbProp>((nuint)ids.Length);
                if (props is null)
                {
                    OleDbTaskMem.FreePropSets((uint)requests.Count, resultSets);
                    return OleDbHResults.E_OUTOFMEMORY;
                }
                resultSets[s].Properties = props;

                for (int p = 0; p < ids.Length; p++)
                {
                    total++;
                    props[p].PropertyId = ids[p];
                    props[p].Options = OleDbConstants.DBPROPOPTIONS_REQUIRED;
                    if (setGuid == OleDbPropSetGuids.Session && ids[p] == OleDbPropIds.SessAutoCommitIsoLevels)
                    {
                        props[p].Value = OleDbVariantHelper.FromI4(_autoCommitIsolationLevel);
                        props[p].Status = OleDbConstants.DBPROPSTATUS_OK;
                        succeeded++;
                    }
                    else
                    {
                        props[p].Status = OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                    }
                }
            }
        }
        catch
        {
            OleDbTaskMem.FreePropSets((uint)requests.Count, resultSets);
            throw;
        }

        *outSetCount = (uint)requests.Count;
        *outSets = resultSets;
        if (!anyUnknownSet && (total == 0 || succeeded == total))
        {
            return HResults.S_OK;
        }
        return succeeded > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private int SetSessionPropertiesCore(uint setCount, DbPropSet* sets)
    {
        if (setCount == 0) return HResults.S_OK;
        if (sets is null) return HResults.E_INVALIDARG;

        int total = 0;
        int succeeded = 0;
        int requiredFailures = 0;
        int optionalFailures = 0;

        for (uint s = 0; s < setCount; s++)
        {
            ref DbPropSet set = ref sets[s];
            if (set.PropertyCount > 0 && set.Properties is null) return HResults.E_INVALIDARG;
            for (uint p = 0; p < set.PropertyCount; p++)
            {
                total++;
                ref DbProp prop = ref set.Properties[p];
                if (prop.Options is not (OleDbConstants.DBPROPOPTIONS_REQUIRED or OleDbConstants.DBPROPOPTIONS_OPTIONAL))
                {
                    prop.Status = OleDbConstants.DBPROPSTATUS_BADOPTION;
                    requiredFailures++;
                    continue;
                }

                uint status;
                if (set.PropertySetGuid == OleDbPropSetGuids.Session && prop.PropertyId == OleDbPropIds.SessAutoCommitIsoLevels)
                {
                    if (!OleDbVariantHelper.TryGetI4(prop.Value, out int iso))
                    {
                        status = OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                    else if (iso == OleDbConstants.ISOLATIONLEVEL_READCOMMITTED)
                    {
                        _autoCommitIsolationLevel = iso;
                        status = OleDbConstants.DBPROPSTATUS_OK;
                    }
                    else
                    {
                        status = OleDbConstants.DBPROPSTATUS_BADVALUE;
                    }
                }
                else
                {
                    status = OleDbConstants.DBPROPSTATUS_NOTSUPPORTED;
                }

                prop.Status = status;
                if (status == OleDbConstants.DBPROPSTATUS_OK) succeeded++;
                else if (prop.Options == OleDbConstants.DBPROPOPTIONS_REQUIRED) requiredFailures++;
                else optionalFailures++;
            }
        }

        if (total == 0 || (requiredFailures == 0 && optionalFailures == 0)) return HResults.S_OK;
        if (requiredFailures > 0 || succeeded == 0) return OleDbHResults.DB_E_ERRORSOCCURRED;
        return OleDbHResults.DB_S_ERRORSOCCURRED;
    }

    // --- Hand-laid-out x64 COM vtables ---

    private static nint BuildOpenRowsetVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nint, DbId*, DbId*, Guid*, uint, DbPropSet*, nint*, int>)&OpenRowsetEntry;
        return (nint)table;
    }

    private static nint BuildSessionPropertiesVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)&GetPropertiesEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint, DbPropSet*, int>)&SetPropertiesEntry;
        return (nint)table;
    }

    private static nint BuildGetDataSourceVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&GetDataSourceEntry;
        return (nint)table;
    }

    private static nint BuildCreateCommandVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nint, Guid*, nint*, int>)&CreateCommandEntry;
        return (nint)table;
    }

    private static nint BuildTransactionLocalVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(8, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, int, uint, uint, int>)&CommitEntry;
        table[4] = (nint)(delegate* unmanaged<nint, nint, int, int, int>)&AbortEntry;
        table[5] = (nint)(delegate* unmanaged<nint, XactTransInfo*, int>)&GetTransactionInfoEntry;
        table[6] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetOptionsObjectEntry;
        table[7] = (nint)(delegate* unmanaged<nint, int, uint, nint, uint*, int>)&StartTransactionEntry;
        return (nint)table;
    }

    private static nint BuildSchemaRowsetVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nint, Guid*, uint, NativeVariant*, Guid*, uint, DbPropSet*, nint*, int>)&GetSchemaRowsetEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint*, Guid**, uint**, int>)&GetSchemasEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int OpenRowsetEntry(nint self, nint outer, DbId* tableId, DbId* indexId, Guid* iid, uint propSetCount, DbPropSet* propSets, nint* rowsetOut)
    {
        if (iid is null) { if (rowsetOut is not null) *rowsetOut = 0; return HResults.E_INVALIDARG; }
        try { return Recover<OleDbSessionObject>(self).OpenRowsetCore(outer, tableId, indexId, *iid, propSetCount, propSets, rowsetOut); }
        catch (Exception) { if (rowsetOut is not null) *rowsetOut = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetPropertiesEntry(nint self, uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets)
    {
        try { return Recover<OleDbSessionObject>(self).GetSessionPropertiesCore(idSetCount, idSets, outSetCount, outSets); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int SetPropertiesEntry(nint self, uint setCount, DbPropSet* sets)
    {
        try { return Recover<OleDbSessionObject>(self).SetSessionPropertiesCore(setCount, sets); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetDataSourceEntry(nint self, Guid* iid, nint* dataSourceOut)
    {
        if (iid is null || dataSourceOut is null) { if (dataSourceOut is not null) *dataSourceOut = 0; return HResults.E_INVALIDARG; }
        try { return Recover<OleDbSessionObject>(self)._dataSource.QueryInterface(*iid, dataSourceOut); }
        catch (Exception) { *dataSourceOut = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int CreateCommandEntry(nint self, nint outer, Guid* iid, nint* commandOut)
    {
        if (iid is null || commandOut is null) { if (commandOut is not null) *commandOut = 0; return HResults.E_INVALIDARG; }
        try { return Recover<OleDbSessionObject>(self).CreateCommandCore(outer, *iid, commandOut); }
        catch (Exception) { *commandOut = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int CommitEntry(nint self, int fRetaining, uint grfTC, uint grfRM)
    {
        try { return Recover<OleDbSessionObject>(self).CommitCore(fRetaining, grfTC, grfRM); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int AbortEntry(nint self, nint pboidReason, int fRetaining, int fAsync)
    {
        try { return Recover<OleDbSessionObject>(self).AbortCore(pboidReason, fRetaining, fAsync); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetTransactionInfoEntry(nint self, XactTransInfo* pInfo)
    {
        try { return Recover<OleDbSessionObject>(self).GetTransactionInfoCore(pInfo); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetOptionsObjectEntry(nint self, nint* ppOptions)
    {
        try { return Recover<OleDbSessionObject>(self).GetOptionsObjectCore(ppOptions); }
        catch (Exception) { if (ppOptions is not null) *ppOptions = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int StartTransactionEntry(nint self, int isoLevel, uint isoFlags, nint pOtherOptions, uint* pulTransactionLevel)
    {
        try { return Recover<OleDbSessionObject>(self).StartTransactionCore(isoLevel, isoFlags, pOtherOptions, pulTransactionLevel); }
        catch (Exception) { if (pulTransactionLevel is not null) *pulTransactionLevel = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetSchemaRowsetEntry(nint self, nint outer, Guid* schemaGuid, uint restrictionCount, NativeVariant* restrictions, Guid* iid, uint propSetCount, DbPropSet* propSets, nint* rowsetOut)
    {
        if (schemaGuid is null || iid is null) { if (rowsetOut is not null) *rowsetOut = 0; return HResults.E_INVALIDARG; }
        try { return Recover<OleDbSessionObject>(self).GetSchemaRowsetCore(outer, *schemaGuid, restrictionCount, restrictions, *iid, propSetCount, propSets, rowsetOut); }
        catch (Exception) { if (rowsetOut is not null) *rowsetOut = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetSchemasEntry(nint self, uint* pcSchemas, Guid** prgSchemas, uint** prgRestrictionSupport)
    {
        try { _ = Recover<OleDbSessionObject>(self); return OleDbSchemaRowsets.GetSchemas(pcSchemas, prgSchemas, prgRestrictionSupport); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int InterfaceSupportsErrorInfoEntry(nint self, Guid* riid)
    {
        if (riid is null) return HResults.E_INVALIDARG;
        try
        {
            OleDbSessionObject sess = Recover<OleDbSessionObject>(self);
            return sess.HeadFor(*riid) >= 0 && *riid != OleDbIids.ISupportErrorInfo ? HResults.S_OK : OleDbHResults.S_FALSE;
        }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }
}
