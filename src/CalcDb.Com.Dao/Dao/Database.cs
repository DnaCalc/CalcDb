using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Com.Dao;

/// <summary>
/// A Database (II-12; W-08/native-read): a read session on one file through the native positioned adapter
/// (W-03/read-cache), the file's format profile and its catalog snapshot (W-04/rows-catalog-read). Its recordsets are
/// table cursors (W-04/table-cursor). Close releases the file and invalidates held children (R-ACT-1 ACT-RETAIN: 3420).
/// </summary>
internal sealed unsafe class DatabaseObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Database;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, d => Text(d.Name)))
        .Get("Version", (self, args) => Live(self, d => d.Version()))
        .Get("CollatingOrder", (self, args) => Live(self, d => d.CollatingOrder()))
        .Method("OpenRecordset", (self, args) => ((DatabaseObject)self).OpenRecordset(args))
        .Method("Execute", (self, args) => { nint query = args[0], options = args.Length > 1 ? args[1] : 0; return Live(self, d => d.Execute(query, options)); })
        .Get("TableDefs", (self, args) => Live(self, d => d.TableDefsCollection()))
        .Method("CreateTableDef", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint attributes = args.Length > 1 ? args[1] : 0;
            nint sourceTableName = args.Length > 2 ? args[2] : 0;
            nint connect = args.Length > 3 ? args[3] : 0;
            return Live(self, d => d.CreateTableDef(name, attributes, sourceTableName, connect));
        })
        .Get("QueryDefs", (self, args) => Live(self, d => d.QueryDefsCollection()))
        .Method("CreateQueryDef", (self, args) => { nint name = args.Length > 0 ? args[0] : 0, sql = args.Length > 1 ? args[1] : 0; return Live(self, d => d.CreateQueryDef(name, sql)); })
        .Get("Containers", (self, args) => Live(self, d => Object(d.ContainersCollection())))
        .Get("Recordsets", (self, args) => Live(self, d => Object(d.RecordsetsCollection())))
        .Get("Relations", (self, args) => Live(self, d => d.RelationsCollection()))
        .Method("CreateRelation", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint table = args.Length > 1 ? args[1] : 0;
            nint foreignTable = args.Length > 2 ? args[2] : 0;
            nint attributes = args.Length > 3 ? args[3] : 0;
            return Live(self, d => d.CreateRelation(name, table, foreignTable, attributes));
        })
        .Get("Properties", (self, args) => Live(self, d => d.PropertiesCollection()))
        .Method("CreateProperty", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint type = args.Length > 1 ? args[1] : 0;
            nint value = args.Length > 2 ? args[2] : 0;
            nint ddl = args.Length > 3 ? args[3] : 0;
            return Live(self, d => PropertyObject.CreateDraft(d.Engine, d.Source, name, type, value, ddl));
        })
        .Get("Updatable", (self, args) => Live(self, d => d.UpdatableResult()))
        .Get("Transactions", (self, args) => Live(self, d => Bool(true)))
        .Get("Connect", (self, args) => Live(self, d => Text("")))
        .Get("QueryTimeout", (self, args) => Live(self, d => Int16(60)))
        .Get("RecordsAffected", (self, args) => Live(self, d => Int32(d._ddlRecordsAffectedOverride ?? d._recordsAffected.Current)))
        .Get("ReplicaID", (self, args) => Live(self, d => NullBstr()))
        .Get("DesignMasterID", (self, args) => Live(self, d => NullBstr()))
        .Get("Connection", (self, args) => Live(self, d => d.Fail(3251, DaoErrors.NotSupportedForType)))
        .Method("BeginTrans", (self, args) => Live(self, d => d.Fail(3251, DaoErrors.NotSupportedForType, publishesErrorInfo: true)))
        .Method("CommitTrans", (self, args) => Live(self, d => d.Fail(3251, DaoErrors.NotSupportedForType, publishesErrorInfo: true)))
        .Method("Rollback", (self, args) => Live(self, d => d.Fail(3251, DaoErrors.NotSupportedForType, publishesErrorInfo: true)))
        .Method("NewPassword", (self, args) => ((DatabaseObject)self).NewPassword(args))
        .Method("Close", (self, args) => Live(self, d => d.Close()));

    /// <summary>The databases open on this thread, whose caches' live work the cost counters add (W-01/dao-cost).</summary>
    [ThreadStatic]
    private static List<DatabaseObject>? _openOnThread;

    private readonly WorkspaceObject _workspace;
    private readonly PooledFileSession _pooled;
    private readonly ComDatabaseSession _session;
    private readonly List<IDatabaseRecordset> _recordsets = [];
    private readonly List<ComplexChildRecordsetObject> _complexChildren = [];
    private bool _closed;
    private ExpressionHostContext? _hostContext;
    private List<ComHostExtensionSession>? _hostExtensionSessions;
    private DefinitionCollection? _tableDefs;
    private DefinitionCollection? _queryDefs;
    private DefinitionCollection? _containers;
    private DefinitionCollection? _relations;
    private RecordsetsObject? _recordsetsCollection;
    private PropertiesObject? _properties;
    private DatabaseSql? _sql;
    private QueryCatalog? _queries;
    private string? _queriesFailure;
    private CatalogSnapshot? _queriesCatalog;
    private CatalogSnapshot? _queryIndexCatalog;
    private Dictionary<string, CatalogEntry>? _queryEntryByKey;
    private bool _queryIndexHasSpecialChars;
    private List<string>? _queryOrder;
    private List<PendingTxnQueryDelete>? _pendingTxnQueryDeletes;
    private List<(Isam.Transactions.ExplicitFrame Frame, List<string>? PriorOrder)>? _txnQueryOrderSnapshots;

    private sealed class PendingTxnQueryDelete(
        Isam.Transactions.ExplicitFrame frame,
        string name,
        int objectId,
        int? savedTypeOverride,
        string? savedSqlOverride)
    {
        public Isam.Transactions.ExplicitFrame Frame { get; set; } = frame;
        public string Name { get; } = name;
        public int ObjectId { get; } = objectId;
        public int? SavedTypeOverride { get; } = savedTypeOverride;
        public string? SavedSqlOverride { get; } = savedSqlOverride;
    }
    private readonly Dictionary<int, int> _sessionQueryTypeOverrides = [];
    private readonly Dictionary<int, string> _sessionSavedSqlOverrides = [];
    private readonly List<TableDefObject> _heldTableDefs = [];
    private readonly Dictionary<int, WeakReference<QueryDefObject>> _pendingCreatedQueryDefs = [];
    private List<WeakReference<QueryDefObject>>? _pendingExternallyDeletedQueryDefs;
    private List<QueryDefObject>? _txnTemporaryQueryDefs;
    private HashSet<int>? _peerDropped;
    private Dictionary<int, int>? _sessionTableDefRowCounts;
    private Dictionary<int, Dictionary<string, int>>? _sessionIndexDistinctCounts;
    private Dictionary<int, List<(ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)>>? _sessionTableDefFields;
    private Dictionary<int, HashSet<string>>? _unrefreshedAppendedComplexFields;
    private Dictionary<int, string>? _linkedSessionConnects;

    /// <summary>Monotonically increases whenever tables or saved queries change on this handle so held QueryDefs re-plan against the new schema (r-cat-1/nested-querydef).</summary>
    internal int SqlSchemaGeneration { get; private set; }

    /// <summary>Monotonically increases on external/peer catalog reloads so <c>QueryDefs.Refresh()</c> rebinds stale held QueryDef wrappers while keeping them stale across <c>Idle(8)</c> alone.</summary>
    internal int ExternalCatalogEpoch { get; private set; }

    /// <summary>
    /// Resolve <c>SELECT @@IDENTITY</c> through this Database's owning Workspace
    /// (<c>evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb</c> <c>r-q55-cat-pct-ddl-alter-col-counter-accdb-v2.a1</c> calls 6-42,
    /// <c>evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion</c> <c>b14a7ad016.a1</c> calls 23-100,
    /// <c>evidence/r-q83-ready-gate/select-identity-dao-and-ado-accdb</c> <c>30b822f478.a1</c> calls 12-51,
    /// <c>r-q-fmt-sort/auto-*</c>, <c>r-fix-cat-txn/write-alloc-counter-rollback-readid</c>,
    /// <c>r-q31-sql-check-2/autonum-viol-dao-nofail-identity</c>).
    /// </summary>
    internal bool TryResolveLastIdentity(out int value, out Failure? refusal) =>
        _workspace.TryResolveLastIdentity(this, out value, out refusal);

    internal void RecordLastIdentity(int value) =>
        _workspace.RecordLastIdentity(this, value);

    internal void RecordInsertedIdentity(Isam.Edit.EditFrame frame, Isam.Edit.UpdateOutcome outcome, bool explicitAutoNumberPut)
    {
        if (outcome.Change is { } change
            && frame.Table.Semantics.AutoNumber is { } autoCol
            && change.Values[autoCol.Ordinal].Kind == NativeKind.Long)
        {
            if (explicitAutoNumberPut)
            {
                _workspace.RecordLastIdentityNotModelled(this);
            }
            else
            {
                _workspace.RecordLastIdentity(this, (int)change.Values[autoCol.Ordinal].Integer);
            }
        }
    }

    /// <summary>
    /// The RecordsAffected of this Database's Execute calls (R-SQL-2; r-sql-2-3/act-records-affected;
    /// r-def-expr-sql/ddl-counter-seed-increment; r-sql-2-3/act-ddl-columns-indexes): a successful DDL leaves it at
    /// the last successful DML count, and a failure reads 0 (SQL-ACT-FAIL) without clearing that remembered DML count.
    /// A QueryDef's Execute counts on the QueryDef and leaves this one (r-cat-1b/qd-execute-action-saved: db.RecordsAffected reads 0 after each).
    /// </summary>
    private RecordsAffectedState _recordsAffected;
    private int _lastAnyDmlAffected;
    private bool _hasLocalDmlAffected;
    private int? _ddlRecordsAffectedOverride;

    /// <summary>
    /// Remember a successful QueryDef DML row count so a later <c>Database.Execute</c> DDL reports it
    /// (<c>r-q-cat-txn-lock/cat-i-saved-append-after-rule-change</c> call 111) while leaving
    /// <c>Database.RecordsAffected</c> unchanged immediately after <c>QueryDef.Execute</c>
    /// (<c>r-cat-1b/qd-execute-action-saved</c>).
    /// </summary>
    internal void RememberQueryDefDmlAffected(int recordsAffected)
    {
        _lastAnyDmlAffected = recordsAffected;
        _hasLocalDmlAffected = true;
        _workspace.ClearDmlAffected();
    }

    internal void OnDatabaseExecuteSucceeded(ActionOutcome outcome)
    {
        if (outcome.PreservesRecordsAffected)
        {
            _ddlRecordsAffectedOverride = _hasLocalDmlAffected
                ? _lastAnyDmlAffected
                : _workspace.ResolveInheritedDdlRecordsAffected(this);
        }
        else
        {
            _lastAnyDmlAffected = outcome.RecordsAffected;
            _hasLocalDmlAffected = true;
            _ddlRecordsAffectedOverride = null;
            _workspace.RecordDmlAffected(this, outcome.RecordsAffected);
        }
    }

    internal void ClearDdlRecordsAffectedOverride() => _ddlRecordsAffectedOverride = null;

    internal IReadOnlyList<(ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)>? TryGetCachedTableDefFields(int tableId) =>
        _sessionTableDefFields is not null && _sessionTableDefFields.TryGetValue(tableId, out List<(ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)>? cached)
            ? cached
            : null;

    internal void CacheTableDefFields(int tableId, IReadOnlyList<(ColumnDescriptor Column, int? CachedComplexDaoType)> columns, PropertyBlob? blob)
    {
        _sessionTableDefFields ??= [];
        var list = new List<(ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)>(columns.Count);
        foreach ((ColumnDescriptor col, int? complexDaoType) in columns)
        {
            list.Add((col, blob, complexDaoType));
        }
        _sessionTableDefFields[tableId] = list;
    }

    internal void AppendCachedTableDefField(int tableId, ColumnDescriptor column, PropertyBlob? blob, int? cachedComplexDaoType = null)
    {
        if (_sessionTableDefFields is null || !_sessionTableDefFields.TryGetValue(tableId, out List<(ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)>? cached))
        {
            return;
        }
        for (int i = 0; i < cached.Count; i++)
        {
            if (NamesEqual(cached[i].Column.Name, column.Name))
            {
                cached.RemoveAt(i);
                break;
            }
        }
        cached.Add((column, blob, cachedComplexDaoType));
    }

    internal void SyncLiveCachedTableDefFields(int tableId, TableDefinition? def, PropertyBlob? blob)
    {
        if (def is null || _sessionTableDefFields is null || !_sessionTableDefFields.TryGetValue(tableId, out List<(ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)>? cached))
        {
            return;
        }
        for (int i = 0; i < cached.Count; i++)
        {
            ColumnDescriptor? live = def.Columns.FirstOrDefault(c => NamesEqual(c.Name, cached[i].Column.Name));
            if (live is not null)
            {
                cached[i] = (live, blob, live.TypeCode == NativeTypes.Complex ? cached[i].CachedComplexDaoType : null);
            }
        }
    }

    internal void MarkUnrefreshedAppendedComplexField(int tableId, string columnName)
    {
        _unrefreshedAppendedComplexFields ??= [];
        if (!_unrefreshedAppendedComplexFields.TryGetValue(tableId, out HashSet<string>? names))
        {
            names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _unrefreshedAppendedComplexFields[tableId] = names;
        }
        names.Add(columnName);
    }

    internal bool IsUnrefreshedAppendedComplexField(int tableId, string columnName) =>
        _unrefreshedAppendedComplexFields is not null
        && _unrefreshedAppendedComplexFields.TryGetValue(tableId, out HashSet<string>? names)
        && names.Contains(columnName);

    internal void ClearUnrefreshedAppendedComplexFields(int tableId) =>
        _unrefreshedAppendedComplexFields?.Remove(tableId);

    internal void RemoveCachedTableDefField(int tableId, string fieldName)
    {
        if (_unrefreshedAppendedComplexFields is not null
            && _unrefreshedAppendedComplexFields.TryGetValue(tableId, out HashSet<string>? unrefreshed))
        {
            unrefreshed.Remove(fieldName);
        }
        if (_sessionTableDefFields is null || !_sessionTableDefFields.TryGetValue(tableId, out List<(ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)>? cached))
        {
            return;
        }
        for (int i = 0; i < cached.Count; i++)
        {
            if (NamesEqual(cached[i].Column.Name, fieldName))
            {
                cached.RemoveAt(i);
                break;
            }
        }
    }

    internal void RenameCachedTableDefField(int tableId, string oldName, ColumnDescriptor updatedColumn, PropertyBlob? blob)
    {
        if (_unrefreshedAppendedComplexFields is not null
            && _unrefreshedAppendedComplexFields.TryGetValue(tableId, out HashSet<string>? unrefreshed)
            && unrefreshed.Remove(oldName))
        {
            unrefreshed.Add(updatedColumn.Name);
        }
        if (_sessionTableDefFields is null || !_sessionTableDefFields.TryGetValue(tableId, out List<(ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)>? cached))
        {
            return;
        }
        for (int i = 0; i < cached.Count; i++)
        {
            if (NamesEqual(cached[i].Column.Name, oldName))
            {
                cached[i] = (updatedColumn, blob, cached[i].CachedComplexDaoType);
                break;
            }
        }
    }

    internal void InvalidateTableDefFields(int tableId)
    {
        _sessionTableDefFields?.Remove(tableId);
        _unrefreshedAppendedComplexFields?.Remove(tableId);
    }
    private CatalogSnapshot? _overlayCatalog;
    private CatalogSnapshot? _pendingDeferredCatalog;
    private IReadOnlyList<Relationship>? _overlayRelationships;
    private IReadOnlyList<CheckConstraintCatalogEntry>? _overlayCheckConstraints;
    private Dictionary<int, TableEditContext>? _overlayEditContexts;
    private CatalogRelationshipContext? _overlayRelationshipContext;
    private ExpressionRuleBinder? _overlayRuleBinder;
    private List<MutationSemantics>? _retiredOverlaySemantics;

    private bool HasActiveOverlaySchema =>
        _workspace.Transactions.HasSchemaChanges(Cache) && _workspace.Transactions.OverlayOf(Cache) is not null;

    private ulong OverlayExtentPages =>
        PageAllocator.ExtentOf(Cache, PageCount, _workspace.Transactions.OverlayOf(Cache));

    private PrivateOverlay? BuildPendingDeferredReadOverlay()
    {
        List<PageEdit> edits = [];
        foreach (PageEdit edit in _workspace.Transactions.PeekDeferredCloseEdits(Cache))
        {
            if (edit.Delta is not NoOpPageDelta and not TableDefCounterSnapshotDelta)
            {
                edits.Add(edit);
            }
        }
        if (_workspace.Transactions.TryPeekDeferredCatalogCommit(Cache, out DeferredCatalogCommit? pending)
            && pending is { Kind: DeferredCatalogCommitKind.TableDefAppend, PendingTableDefPage: null })
        {
            foreach (PageEdit edit in pending.Edits)
            {
                if (edit.Delta is not NoOpPageDelta)
                {
                    edits.Add(edit);
                }
            }
        }
        if (edits.Count == 0)
        {
            return null;
        }
        PrivateOverlay overlay = Cache.CreateTransientOverlay(_workspace.Transactions.Locker);
        try
        {
            foreach (PageEdit edit in edits)
            {
                if (!overlay.Edit(edit.Page, edit.Delta).Succeeded)
                {
                    overlay.Dispose();
                    return null;
                }
            }
            return overlay;
        }
        catch
        {
            overlay.Dispose();
            return null;
        }
    }

    private void ClearPendingDeferredCatalogCache()
    {
        _pendingDeferredCatalog = null;
        _sql?.Forget();
        SqlSchemaGeneration++;
    }

    private void ClearSameWorkspacePendingDeferredCatalogCaches()
    {
        _session.ExpressionPrograms.InvalidateSchema();
        _session.PlanCache.InvalidateSchema();
        ClearPendingDeferredCatalogCache();
        foreach (DatabaseObject peer in Engine.Sessions)
        {
            if (!ReferenceEquals(peer, this) && !peer.Closed && ReferenceEquals(peer._pooled, _pooled) && ReferenceEquals(peer._workspace, _workspace))
            {
                peer.ClearPendingDeferredCatalogCache();
            }
        }
    }

    private void ClearOverlaySchemaCache(bool forceDisposeAll = false)
    {
        _overlayCatalog = null;
        _pendingDeferredCatalog = null;
        _overlayRelationships = null;
        _overlayCheckConstraints = null;
        ClearQueryCaches();
        if (_overlayEditContexts is not null)
        {
            foreach (TableEditContext ctx in _overlayEditContexts.Values)
            {
                if (!forceDisposeAll && IsTableHeld(ctx.Semantics.TableName))
                {
                    (_retiredOverlaySemantics ??= []).Add(ctx.Semantics);
                }
                else
                {
                    ctx.Semantics.Dispose();
                }
            }
            _overlayEditContexts = null;
        }
        if (forceDisposeAll && _retiredOverlaySemantics is not null)
        {
            foreach (MutationSemantics semantics in _retiredOverlaySemantics)
            {
                semantics.Dispose();
            }
            _retiredOverlaySemantics = null;
        }
        _overlayRelationshipContext = null;
        _overlayRuleBinder = null;
        _sql?.Forget();
        SqlSchemaGeneration++;
    }

    private void ClearSameWorkspaceOverlaySchemaCaches()
    {
        ClearOverlaySchemaCache();
        foreach (DatabaseObject peer in Engine.Sessions)
        {
            if (!ReferenceEquals(peer, this) && !peer.Closed && ReferenceEquals(peer._pooled, _pooled) && ReferenceEquals(peer._workspace, _workspace))
            {
                peer.ClearOverlaySchemaCache();
            }
        }
    }

    /// <summary>Catalog flags of rows neither TableDefs nor the Tables Documents list (the MSysComplexType_* tables; r-dao-1b/documents-members-each: 17 documents).</summary>
    public const int HiddenFromTableDefs = 0x0003_0000;

    internal ulong OpenSequence { get; }

    internal bool CreatedByCreateDatabase { get; }

    private DatabaseObject(WorkspaceObject workspace, string name, bool readOnly, bool exclusive, ComDatabaseSession session, InProcessFileCoordinator? coordinator = null, bool createdByCreateDatabase = false)
        : base(Decl, Vtable, workspace.Engine, "DAO.Database", ConnectionPointHub.Empty)
    {
        _workspace = workspace;
        OpenSequence = workspace.Engine.NextSequence();
        CreatedByCreateDatabase = createdByCreateDatabase;
        Name = name;
        ReadOnly = readOnly;
        _session = session;
        if (coordinator is not null)
        {
            coordinator.RegisterLocker(workspace.Transactions.Locker, EngineKind.Dao, workspace.UserName, _session);
        }
        _pooled = FileSessionPool.Register(name, workspace.Engine.Binding.Identity, _session, new FileBinding(exclusive, readOnly, workspace.UserName));
        _pooled.AttachCoordinator(workspace.Transactions);
        (_openOnThread ??= []).Add(this);
        workspace.Engine.Sessions.Add(this);
    }

    /// <summary>
    /// A further binding of a file the process already has open (W-05 <c>6xzx</c>; R-LOCK-1 EX-PUBLIC, R-LOCK-2
    /// RO-INPROC): it shares the pooled session — one OS handle, page cache, local lock manager, lock-file slot and catalog —
    /// with every other binding of the file, in this Workspace or another (<c>evidence/r-q46-dao-ddl-multi/mh-rwrw-samews-accdb</c>,
    /// <c>evidence/r-q43-schema-lval-index/ro-ddl-disc-accdb</c> calls 20–29, <c>r-err-1b/lock-readonly-db-insert</c>).
    /// </summary>
    private DatabaseObject(WorkspaceObject workspace, string name, bool readOnly, bool inheritedWritable, PooledFileSession pooled)
        : base(Decl, Vtable, workspace.Engine, "DAO.Database", ConnectionPointHub.Empty)
    {
        _workspace = workspace;
        OpenSequence = workspace.Engine.NextSequence();
        Name = name;
        ReadOnly = readOnly;
        InheritedWritable = inheritedWritable;
        _pooled = pooled;
        _pooled.AttachCoordinator(workspace.Transactions);
        _session = pooled.Session;
        _session.FileCoordinator?.RegisterLocker(workspace.Transactions.Locker, EngineKind.Dao, workspace.UserName, _session);
        (_openOnThread ??= []).Add(this);
        workspace.Engine.Sessions.Add(this);
    }

    /// <summary>True when the first binding of the pooled file session opened read-only and shared (mh-rofirst-dynaset-edit).</summary>
    public bool ReadOnlyFirst => _pooled.ReadOnlyFirst;

    private ReadView? _readOnlyFirstView;

    /// <summary>
    /// Shared <see cref="ReadView"/> captured when a shared ReadOnly-first <c>Database</c> opens its first recordset,
    /// isolating subsequent snapshots opened on that handle from writers' in-session publishes before the handle closes
    /// (<c>r-q52/mh-rofirst-dynaset-edit-*</c>).
    /// </summary>
    internal ReadView? ReadOnlyFirstView => _readOnlyFirstView;

    internal void EnsureReadOnlyFirstView()
    {
        if (ReadOnlyFirst && ReadOnly && _readOnlyFirstView is null && Cache.RegisterView() is { Succeeded: true, View: { } view })
        {
            _readOnlyFirstView = view;
        }
    }

    private static void RegisterEditContextChanges(EngineState engine, string dbName, PageCache cache, TableEditContext context, CatalogEntry entry, TableDefinition table)
    {
        engine.Changes.Register(context.Semantics, dbName);
        if (context.Counter is { } counter)
        {
            engine.Changes.Register(dbName, entry.Name, counter, table.AutoNumber, cache, table.FirstPage);
        }
    }

    private void OnEditContextCreated(TableEditContext context, CatalogEntry entry, TableDefinition table) =>
        RegisterEditContextChanges(Engine, Name, Cache, context, entry, table);

    /// <summary>The cache backing this Database's primary open session, exposed for Workspace transaction settlement.</summary>
    internal ComDatabaseSession Session => _session;

    private readonly Dictionary<string, (PooledFileSession Pooled, bool IsOwnWriter)> _linkedSessions = new(StringComparer.OrdinalIgnoreCase);

    internal ComDatabaseSession? FindLinkedSession(PageCache cache)
    {
        foreach ((PooledFileSession pooled, _) in _linkedSessions.Values)
        {
            if (ReferenceEquals(pooled.Session.Cache, cache))
            {
                return pooled.Session;
            }
        }
        return null;
    }

    internal bool HoldsSessionCache(PageCache cache, WorkspaceObject? workspace = null) =>
        !Closed
        && (workspace is null || ReferenceEquals(_workspace, workspace))
        && (ReferenceEquals(Cache, cache) || FindLinkedSession(cache) is not null);

    internal IEnumerable<ComDatabaseSession> OpenSessions()
    {
        yield return _session;
        foreach ((PooledFileSession pooled, _) in _linkedSessions.Values)
        {
            yield return pooled.Session;
        }
    }

    internal void RefreshAllOverlaysBeforeWrite(TransactionCoordinator transactions)
    {
        foreach (ComDatabaseSession session in OpenSessions())
        {
            if (transactions.OverlayOf(session.Cache) is not null)
            {
                session.RefreshBeforeWrite(allPages: false);
            }
        }
    }

    /// <summary>
    /// The session's writable file for a publication of this Database's cache (W-05/same-width-mutation;
    /// <see cref="SessionFile.TakeWriterLease"/>): a read-only session never writes; otherwise the writer lease is taken
    /// on the explicit reopen path at the first publication and kept until Close.
    /// </summary>
    public IPositionedFile? Writable(IReadOnlyCollection<ulong> pages, out string? failure) => _session.Writable(pages, out failure);

    /// <summary>The live caches' probes, hits, misses and loads on this thread, not yet folded into the cost counters.</summary>
    public static (long Probes, long Hits, long Misses, long Loads) LiveCacheWork()
    {
        (long p, long h, long m, long l) sum = default;
        if (_openOnThread is not { Count: > 0 } open)
        {
            return sum;
        }
        for (int i = 0; i < open.Count; i++)
        {
            DatabaseObject d = open[i];
            bool duplicate = false;
            for (int j = 0; j < i; j++)
            {
                if (ReferenceEquals(open[j].Cache, d.Cache))
                {
                    duplicate = true;
                    break;
                }
            }
            if (duplicate)
            {
                continue;
            }
            CacheCounters c = d.Cache.Counters;
            sum = (sum.p + c.Probes, sum.h + c.Hits, sum.m + c.Misses, sum.l + c.Loads);
        }
        return sum;
    }

    /// <summary>The canonical path (R-DAO-1 DAO-BOOT: Database.Name is the full path, original case).</summary>
    public string Name { get; }

    public PageCache Cache => _session.Cache;

    public FormatDescriptor Format => _session.Format;

    /// <summary>The file's profile, selected from its header at open (R-FMT-1).</summary>
    public FileProfile Profile => _session.Profile;

    /// <summary>
    /// Version: the file format's engine version from page 0's format code (offset 20, <see cref="ProfileSelector"/>;
    /// qualified, R-FMT-1 FMT1-CREATE):
    /// Jet 4 (code 1) "4.0" (r-fmt-1/read-mdb-empty call 6, r-q-fmt-sort/v64-corpus-mdb),
    /// ACE 2007 (code 2) "12.0" (r-fmt-1/read-accdb-empty call 6, r-q-fmt-sort/v128-corpus-accdb),
    /// ACE 2010 (code 3) "14.0" (r-fmt-1/read-accdb-calculated call 6, r-q-fmt-sort/v256-corpus-accdb),
    /// ACE 2016 (code 5) "16.7" (r-fmt-1/read-accdb-bigint call 6, r-expr-1/a-null-empty-error-literals call 7, r-sql-1/b-brackets call 6),
    /// ACE 2019 (code 6) "32.0" (r-fmt-1/read-accdb-datetime2 call 6, r-fmt-2-pres-1/pres-catalog-ladder call 6, r-sort-3/create-nums-accdb call 462).
    /// Any other format code stays refused by name (<c>NotModelled.DatabaseVersionFormat</c>).
    /// </summary>
    private CallResult Version() => VersionResult(Profile.Format);

    internal static CallResult VersionResult(FileFormat format) => format switch
    {
        FileFormat.Jet4 => Text("4.0"),
        FileFormat.Ace2007 => Text("12.0"),
        FileFormat.Ace2010 => Text("14.0"),
        FileFormat.Ace2016 => Text("16.7"),
        FileFormat.Ace2019 => Text("32.0"),
        var other => CallResult.Fail(Failure.NotModelled("NotModelled.DatabaseVersionFormat", $"Database.Version of the {other} format (not observed)")),
    };

    /// <summary>The decoded page-0 fields, read at open through the header mask (II-03 §1.2).</summary>
    public DatabaseHeader Header => _session.Header;

    /// <summary>
    /// CollatingOrder: the database sort identifier of page 0 as VT_I4, the LANGID requested at creation (qualified,
    /// R-FMT-1 FMT1-COLLATING: r-fix-fmt-sort/fmt1-collating-contrast, r-sort-3b/locale-*, r-q-fmt-sort/locale-extra-accdb;
    /// the header field is confirmed against the retained fixtures by HeaderFieldTests). German Phonebook ACCDB
    /// (evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages c313cd5030.a1 calls 101-103)
    /// stores (Identifier=1031, Reserved=1, Version=0) and reports 66567 = (Reserved &lt;&lt; 16) | Identifier (0x00010407).
    /// Any other descriptor whose byte +2 is not zero is unrecorded and refused rather than guessed.
    /// </summary>
    private CallResult CollatingOrder()
    {
        if (Header.SortOrder.Reserved == 0)
        {
            // evidence/r-q62-ready-gate/create-locale-remaining-and-lu-accdb & evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 calls 5, 13):
            // 0xFFFF reports 65279 (0xFEFF).
            // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 call 8) &
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 call 32):
            // 0x9999 reports 39065 (0x9899).
            return Int32(Header.SortOrder == NewDatabaseRequest.InvalidLocaleSort
                ? 65279
                : Header.SortOrder == NewDatabaseRequest.UnsupportedLang9999Sort
                    ? 39065
                    : Header.SortOrder.Identifier);
        }
        if (Header.SortOrder == NewDatabaseRequest.GermanPhonebookSort)
        {
            return Int32((Header.SortOrder.Reserved << 16) | Header.SortOrder.Identifier);
        }
        return CallResult.Fail(Failure.NotImplemented($"Database.CollatingOrder of sort descriptor {Header.SortOrder} with byte +2 = {Header.SortOrder.Reserved} (not observed)"));
    }

    /// <summary>
    /// The file's extent in pages: the larger of the extent at open (or after this session's last catalog change,
    /// W-07/native-metadata-write) and the extent the cache's writers have allocated (<see cref="PageCache.KnownExtentPages"/>:
    /// a row publication that took a page past the file, W-05/growth-structural-closure, r-q16-overflow).
    /// </summary>
    public ulong PageCount => _session.PageCount;

    /// <summary>The catalog as committed, or this Workspace's uncommitted overlay catalog when depth-1 DDL is active (4nfc).</summary>
    public CatalogSnapshot Catalog
    {
        get
        {
            if (HasActiveOverlaySchema)
            {
                return _overlayCatalog ??= CatalogBootstrap.Open(
                    Cache,
                    Format,
                    OverlayExtentPages,
                    out _,
                    readProperties: true,
                    overlay: _workspace.Transactions.OverlayOf(Cache)) ?? _session.Catalog;
            }
            if (_pendingDeferredCatalog is not null)
            {
                return _pendingDeferredCatalog;
            }
            using PrivateOverlay? pendingOverlay = BuildPendingDeferredReadOverlay();
            if (pendingOverlay is not null)
            {
                return _pendingDeferredCatalog ??= CatalogBootstrap.Open(
                    Cache,
                    Format,
                    PageCount,
                    out _,
                    readProperties: true,
                    overlay: pendingOverlay) ?? _session.Catalog;
            }
            return _session.Catalog;
        }
    }

    /// <summary>
    /// The database sort order's text compare for its expressions (II-10 §14: Database compare mode; W-06/restricted-scalar),
    /// made once per database from page 0's sort descriptor; null outside the General family (the kernel then names
    /// DatabaseCollationMissing).
    /// </summary>
    public CalcDb.Expressions.DatabaseCollation? Collation => _session.Collation;

    /// <summary>
    /// The one <see cref="ExpressionContext"/> factory for this Database (R-EXPR-1 EXPR-LOCALE: <see cref="SessionLocale.Lcid"/>,
    /// never the thread's; II-10 §14: Database compare with the file's sort order, plus Windows Text compare for
    /// <c>InStr</c>/<c>StrComp</c> compare=1 and omitted compare).
    /// </summary>
    public ExpressionContext CreateExpressionContext(ExpressionUse use) => _session.CreateExpressionContext(use);

    /// <summary>Opt-in host extension context attached to this Database (null inherits DBEngine or standalone ACE 3085 behavior; W-06/host-extension I-HOST-1).</summary>
    public ExpressionHostContext? HostContext
    {
        get => _hostContext;
        set => _hostContext = value;
    }

    /// <summary>Effective opt-in host extension context for this Database (Database override first, else Engine).</summary>
    internal ExpressionHostContext? EffectiveHostContext => _hostContext ?? Engine.HostContext;

    public void AttachHostExtension(ComHostExtensionSession session, bool setAsHostContext = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        _hostExtensionSessions ??= [];
        if (!_hostExtensionSessions.Contains(session))
        {
            _hostExtensionSessions.Add(session);
        }
        if (setAsHostContext)
        {
            _hostContext = session.Context;
        }
    }

    public ExpressionProgram? CompileExpression(string source, ExpressionSchema schema, ExpressionUse use, out ExpressionFailure? failure) =>
        ExpressionProgram.Compile(source, schema, CreateExpressionContext(use), EffectiveHostContext, out failure);

    internal ExpressionProgramCache ExpressionPrograms => _session.ExpressionPrograms;

    public bool Closed => _closed || _session.Closed;

    public override bool Invalid => Closed;

    /// <summary>
    /// Whether this Database handle is read-only, as Database.Updatable reports it (R-ORACLE-1 OR-WIRE: ReadOnly counts
    /// only when Options is given). Stored per handle: a read-only binding beside a writable session inherits read/write
    /// (<see cref="InheritedWritable"/>), and a read-only binding stays read-only when a later read/write binding makes the
    /// shared session writable (<c>evidence/r-q46-dao-ddl-multi/mh-rwro-*</c>: <c>dbRo.Updatable</c> 0 beside <c>dbRw</c>).
    /// </summary>
    public bool ReadOnly { get; }

    /// <summary>
    /// True when this handle asked for ReadOnly but joined a writable session, so it reads and writes as read/write
    /// (<c>evidence/r-q46-dao-ddl-multi/mh-rwro-*</c>: <c>db2.Updatable</c> -1, INSERT and dynaset Edit/Update succeed;
    /// <c>evidence/r-q47-bigint-expr-edges/mh-rwro-close-rw-first-*</c>: still so after the writer closed;
    /// <c>evidence/r-q43-schema-lval-index/ro-ddl-disc-accdb</c> calls 23–25). Its Execute admits only the statement forms
    /// those records show (<see cref="ActionRoute"/>).
    /// </summary>
    internal bool InheritedWritable { get; }

    /// <summary>True when this binding itself asked for read/write (not read-only and not inherited).</summary>
    internal bool IsOwnWriter => !ReadOnly && !InheritedWritable;

    /// <summary>Whether another open binding of this file in the same Workspace is an own read/write binding.</summary>
    internal bool HasOwnSameWorkspaceWriterBeside => Engine.Sessions.Any(d =>
        !ReferenceEquals(d, this) && !d.Closed && ReferenceEquals(d._pooled, _pooled) && ReferenceEquals(d.Workspace, _workspace) && d.IsOwnWriter);

    /// <summary>True if the pooled session has ever held an own read/write binding (whether still open or since closed).</summary>
    internal bool EverHadWriterPeer => _pooled.EverAdmittedWriter;

    /// <summary>Named refusal for DAO write or updatable-query members not recorded on a ReadOnly handle that inherited read/write.</summary>
    internal static CallResult InheritedWriteRefusal(string member) => CallResult.Fail(Failure.NotModelled(
        "NotModelled.InheritedReadOnlyWrite",
        $"{member} on a ReadOnly handle that inherited read/write from an open writable binding is not recorded (only Database.Updatable, recorded Database.Execute forms, and shared SELECT dynaset Edit/Update are recorded)"));

    /// <summary>
    /// Database.Updatable: <c>Bool(!ReadOnly)</c>, including a ReadOnly handle that inherited read/write beside an
    /// exclusive read/write binding (r-q-wire/opt-opendatabase-options-null-alone calls 3, 34, 38 -> VT_BOOL -1).
    /// </summary>
    private CallResult UpdatableResult() => Bool(!ReadOnly);

    /// <summary>
    /// Whether this Database was opened or created exclusively (no <c>.laccdb</c>/<c>.ldb</c> lock file), selecting
    /// page-0 commit counter slot <c>[0x0E00, 0x0E02)</c> (R-FMT-2; R-CRASH-1 CRASH-ORDER;
    /// evidence/r-q41-create-session-counter).
    /// </summary>
    public bool Exclusive => _session.Exclusive;

    public WorkspaceObject Workspace => _workspace;

    protected override OperationTable Table => Operations;

    protected override Failure? ArgumentCountFailure(MemberDecl member) => InvalidArgumentCount();

    /// <summary>
    /// Repeated named argument or positional+named collision on Database.OpenRecordset fails DAO 3001 with IErrorInfo
    /// and records in DBEngine.Errors (r-q2-cursor-dao/named-dao-refusals #37, named-dao-order-variants #45).
    /// </summary>
    protected override Failure? RepeatedNamedArgumentFailure(MemberDecl member) =>
        member.Name == "OpenRecordset" ? InvalidArgumentCount() : null;

    /// <summary>
    /// OpenRecordset Name and Execute Query (p0, declared BSTR): Missing fails 3001 with IErrorInfo
    /// (r-wire/opt-openrecordset call 124; r-wire/opt-execute call 28); DISP_E_TYPEMISMATCH (Null, object) fails 3421
    /// with IErrorInfo (r-dao-1-err-1/err-bind-types calls 29, 41; r-wire/opt-openrecordset call 118;
    /// r-wire/opt-execute call 26).
    /// </summary>
    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) => member.Name switch
    {
        "OpenRecordset" or "Execute" when conversion is { Parameter: 0, Reason: ArgumentConversionReason.Missing } => InvalidArgumentCount(),
        "OpenRecordset" or "Execute" when conversion is { Parameter: 0, Reason: ArgumentConversionReason.TypeMismatch } =>
            Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true },
        _ => null,
    };

    /// <summary>
    /// Collection properties on <c>Database</c> (<c>TableDefs</c>, <c>QueryDefs</c>, <c>Relations</c>, <c>Containers</c>,
    /// <c>Properties</c>) forward a single extra index argument to the collection's <c>Item</c> member
    /// (r-dao-1-err-1/err-bind-arity-member call 20: <c>db.TableDefs(VT_I4 0)</c> returns the first TableDef).
    /// </summary>
    protected override bool IsCollectionPropertyGet(MemberDecl member) =>
        member.Name is "TableDefs" or "QueryDefs" or "Relations" or "Containers" or "Properties";

    private static CallResult Live(ComObject self, Func<DatabaseObject, CallResult> op)
    {
        var d = (DatabaseObject)self;
        return d.Closed ? d.Fail(3420, DaoErrors.ObjectInvalid) : op(d);
    }

    /// <summary>
    /// Open a file under W-10/native-readers-only: the database with reader-only admission (writers are excluded while
    /// it is held), and for a shared open the lock-file slot ACE's shared sessions use (R-LOCK-2 RO-NATIVE, RO-PAIR); an
    /// exclusive open has no lock file (R-LOCK-1 EX-PROBE). A session that is not read-only takes the writer lease at its
    /// first publication (<see cref="SessionFile"/>, W-05/same-width-mutation). Not yet: reading beside a writer (W-11),
    /// encrypted files (W-L1) and other format profiles.
    /// </summary>
    public static CallResult Open(WorkspaceObject workspace, string name, bool exclusive, bool readOnly, out DatabaseObject? database) =>
        Open(workspace, name, exclusive, readOnly, password: null, out database);

    public static CallResult Open(WorkspaceObject workspace, string name, bool exclusive, bool readOnly, string? password, out DatabaseObject? database)
    {
        database = null;
        if (name.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            bool isDriveExtended = name.Length >= 7
                && char.IsAsciiLetter(name[4])
                && name[5] == ':'
                && name[6] == '\\';
            if (isDriveExtended && (!exclusive || !readOnly) && password is null)
            {
                // r-q2-cursor-dao/boot-alias-path-open-twice call 20 (False, False),
                // r-lock-1-2/{accdb,mdb}-alias-inproc-extended calls 11 & 25 ((False, False) and (True, False)),
                // r-q-cat-txn-lock/ex-alias-extended-path-unheld-control call 21 (False, True):
                // drive-letter extended \\?\ path fails 3043 from DAO.Workspace.
                return workspace.Fail(3043, "Your network access was interrupted. To continue, close the database, and then open it again.");
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ExtendedPathOpenDatabase",
                $"OpenDatabase with \\\\?\\ extended path (exclusive={exclusive}, readOnly={readOnly}) is not recorded"));
        }
        if (name.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.DeviceNamespacePathOpenDatabase",
                $"OpenDatabase with \\\\.\\ device namespace path (exclusive={exclusive}, readOnly={readOnly}) is not recorded"));
        }
        string full;
        try
        {
            full = Path.GetFullPath(name);
        }
        catch (ArgumentException)
        {
            return workspace.Fail(3044, DaoErrors.NotAValidPath(name));
        }
        if (!Directory.Exists(Path.GetDirectoryName(full)))
        {
            return workspace.Fail(3044, DaoErrors.NotAValidPath(name));
        }
        if (!File.Exists(full))
        {
            return workspace.Fail(3024, DaoErrors.FileNotFound(name));
        }
        if (FileSessionPool.Find(full, workspace.Engine.Binding.Identity) is { } pooled)
        {
            return Join(workspace, name, full, exclusive, readOnly, password, pooled, out database);
        }
        if (FileSessionPool.FindCoordinator(full) is { } existingCoord
            && existingCoord.HasExclusiveConflict(EngineKind.Dao, exclusive, readOnly, out EngineKind holderKind, out bool holderExclusive, out _, out FileFormat? existingFormat))
        {
            return OpenDatabaseExclusiveConflictFailure(workspace, name, full, exclusive, holderKind, holderExclusive, existingFormat);
        }
        Admission admission = (exclusive, readOnly) switch
        {
            (true, false) => Admission.Exclusive,
            (true, true) => Admission.ReaderOnly,
            (false, false) => Admission.SharedReadWrite,
            (false, true) => Admission.SharedReadOnly,
        };
        if (SessionFile.Open(full, admission, out OpenResult opened) is not { } file)
        {
            if (opened.NativeError == 5)
            {
                // R-LOCK-1 EX-PERM, R-LOCK-2 RO-PERM: evidence/r-lock-perm/accdb-db-readonly-all-modes #5/#35,
                // mdb-db-readonly-all-modes #5/#35, accdb-readonly-db-two-readers b:18, mdb-readonly-db-two-readers b:18,
                // accdb-db-and-lockfile-readonly #7, mdb-db-and-lockfile-readonly #7:
                // Win32 ERROR_ACCESS_DENIED (5) on a read-only database opened writable fails DAO 3051 without IErrorInfo.
                return workspace.Fail(3051, DaoErrors.CannotOpenOrWriteFile(name));
            }
            if (opened.SharingViolation)
            {
                if (exclusive
                    && full.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
                    && LockFile.TryReadActiveSharedHolder(full, out string? lockUser, out string? lockMachine))
                {
                    // R-LOCK-1 EX-OPEN: evidence/r-lock-1-2/accdb-dao-shared-ro-then-dao-excl-rw,
                    // accdb-dao-shared-rw-then-dao-excl-rw, accdb-dao-shared-rw-then-dao-excl-ro:
                    // exclusive open of an ACCDB held shared via .laccdb fails DAO 3704 from DAO.Workspace without IErrorInfo.
                    return workspace.Fail(3704, DaoErrors.AlreadyOpenedByUser(lockUser!, lockMachine!));
                }
                // R-LOCK-1 EX-OPEN: r-err-1b/lock-native-sharenone-open #7; r-lock-1-2/*-dao-*-then-dao-*,
                // *-native-r-shareread-then-dao-*-rw, *-native-rw-share0-then-dao-*,
                // evidence/r-lock-1-2/accdb-alias-xproc-dot (8866fe5ffa.a1 b:3),
                // evidence/r-lock-1-2/accdb-alias-xproc-slashes (36143a6fb9.a1 b:3),
                // evidence/r-lock-1-2/accdb-alias-xproc-upper (50c89c651f.a1 b:3),
                // evidence/r-lock-1-2/mdb-alias-xproc-dot (53aeb84485.a1 b:3),
                // evidence/r-lock-1-2/mdb-alias-xproc-slashes (fc8c272019.a1 b:3),
                // evidence/r-lock-1-2/mdb-alias-xproc-upper (2b684a9763.a1 b:3);
                // r-q-cat-txn-lock/ex-life-child-and-transaction-owner:
                // Win32 ERROR_SHARING_VIOLATION (32) fails DAO 3045 from DAO.Workspace without IErrorInfo:
                // ACCDB canonicalizes dot segments and forward slashes via Path.GetFullPath while preserving caller casing;
                // Jet 4 MDB preserves the raw caller path string verbatim.
                return workspace.Fail(3045, DaoErrors.FileAlreadyInUse(Format3045Path(name, full)));
            }
            return CallResult.Fail(Failure.NotImplemented($"OpenDatabase when the file cannot be opened for reading (Win32 {opened.NativeError}, sharing violation {opened.SharingViolation})"));
        }
        byte[] header = new byte[4096];
        if (file.GetExtent() < (ulong)header.Length || file.ReadAt(0, header).Status != TransferStatus.Complete)
        {
            file.Dispose();
            // evidence/r-q-ado-misc/rebuild-repair-variants call 21, evidence/r-cplx-rebuild/negative-open-and-compact calls 27, 36:
            // non-Access / shorter-than-one-page files fail DAO 3343 from DAO.Workspace without an IErrorInfo.
            return workspace.Fail(3343, $"Unrecognized database format '{name}'.");
        }
        ProfileRefusal refusal = ProfileSelector.Select(header, out FileProfile? profile);
        if (profile is null)
        {
            file.Dispose();
            return CallResult.Fail(Failure.NotImplemented($"OpenDatabase of this file profile ({refusal})"));
        }
        FormatDescriptor format = profile.Descriptor;
        if (!DatabaseProtection.TryAuthenticate(header, password, out DatabaseProtectionInfo? protInfo, out IFormatPageCipher cipher, out _, format))
        {
            file.Dispose();
            if (protInfo?.Kind == DatabaseProtectionKind.UnsupportedProvider)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.UnsupportedCryptoProvider", protInfo.FailureDetail ?? "unsupported encryption provider"));
            }
            return workspace.Fail(3031, "Not a valid password.");
        }
        ulong extentPages = file.GetExtent() / (ulong)format.PageSize;
        if (extentPages > LargeFileMode.LargeFileMaxPages)
        {
            file.Dispose();
            return workspace.Fail(3049, $"Cannot open database '{name}' ({extentPages} pages exceeds the 64 GiB RowLocator ceiling).");
        }
        if (!profile.IsLargeFileSealed && extentPages > LargeFileMode.StandardMaxPages)
        {
            // Astra C1 (R-LARGE-1/LFM-OVER2G 518433409a.a1): NEVER admit an unsealed oversized database for ordinary
            // shared read-write mutation; admit only read-only inspection or (for ACCDB) explicit exclusive recovery/seal.
            if (!readOnly && (!exclusive || !profile.IsAce))
            {
                file.Dispose();
                return workspace.Fail(
                    3049,
                    $"Cannot open unsealed oversized database '{name}' ({extentPages} pages > {LargeFileMode.StandardMaxPages} without Page 0 0x80 seal; Astra C1 UnsealedOversizedRecovery) for {(profile.IsAce ? "shared read-write" : "write")} access.");
            }
        }
        // BUG-PEER-LOCK-ADMISSION (W-11/W-12): join companion .laccdb/.ldb BEFORE catalog bootstrap so peers
        // see this shared session throughout bootstrap, and dispose the slot cleanly if bootstrap fails.
        LockFile? lockFile = null;
        if (!exclusive)
        {
            lockFile = LockFile.Join(full, Environment.MachineName, workspace.UserName, out int? lockError);
            if (lockFile is null)
            {
                file.Dispose();
                if (lockError == 5)
                {
                    // R-LOCK-1 EX-PERM, R-LOCK-2 RO-PERM: evidence/r-lock-perm/accdb-readonly-lockfile-all-modes,
                    // mdb-readonly-lockfile-all-modes, accdb-db-and-lockfile-readonly, mdb-db-and-lockfile-readonly:
                    // read-only .laccdb/.ldb fails 3050 ("Could not lock file.") on shared RO (#22) and 3051 naming
                    // the lock file on shared RW (#7), both from DAO.Workspace without IErrorInfo.
                    return readOnly
                        ? workspace.Fail(3050, DaoErrors.CouldNotLockFile)
                        : workspace.Fail(3051, DaoErrors.CannotOpenOrWriteFile(LockFile.PathFor(name)));
                }
                return CallResult.Fail(Failure.NotImplemented($"OpenDatabase when the lock file cannot be joined (Win32 {lockError}; folder and lock-file permissions are T-LOCK-11)"));
            }
        }
        InProcessFileCoordinator coordinator = FileSessionPool.GetOrCreateCoordinator(full);
        ulong pages = extentPages;
        ulong initialExtentLimitBytes = profile.IsAce && (profile.IsLargeFileSealed || pages > LargeFileMode.StandardMaxPages)
            ? LargeFileMode.LargeFileMaxExtentBytes
            : LargeFileMode.StandardMaxExtentBytes;
        bool kept = false;
        EncryptedDatabaseFile? encryptedFile = null;
        ComDatabaseSession? session = null;
        try
        {
            PageCache cache = file.CreateCache(
                format.PageSize,
                workspace.Engine.CacheFrames,
                coordinator.Locks,
                cipher,
                out encryptedFile,
                extentPolicy: new FileExtentPolicy(initialExtentLimitBytes));
            CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pages, out CatalogFailure? failure, readProperties: true);
            if (catalog is null)
            {
                return CallResult.Fail(Failure.NotImplemented(failure?.Kind == CatalogFailureKind.NotPlaintext
                    ? "OpenDatabase of an encrypted database (W-L1)"
                    : "OpenDatabase when the catalog cannot be read: " + failure));
            }
            EngineState openEngine = workspace.Engine;
            session = new ComDatabaseSession(
                file,
                lockFile,
                cache,
                profile,
                DatabaseHeader.Decode(header, format),
                pages,
                catalog,
                readOnly,
                "Database",
                (ctx, ent, tbl) => RegisterEditContextChanges(openEngine, full, cache, ctx, ent, tbl),
                exclusive: exclusive,
                encryptedFile: encryptedFile);
            if (!session.TryAttachFileCoordinator(coordinator, EngineKind.Dao, out EngineKind raceHolderKind, out bool raceHolderExclusive, out _, out FileFormat? raceFormat))
            {
                return OpenDatabaseExclusiveConflictFailure(workspace, name, full, exclusive, raceHolderKind, raceHolderExclusive, raceFormat ?? profile.Format);
            }
            session.ConfigureDatabaseLockMode(preferRowLevel: false);
            // evidence/r-lock-1-2/accdb-alias-inproc-upper (1357241a98.a1 call 32),
            // evidence/r-lock-1-2/mdb-alias-inproc-upper (5bf781ab53.a1 call 32):
            // a fresh open preserves caller directory casing from GetFullPath while resolving the leaf filename to its on-disk casing.
            string displayFull = ResolveOnDiskFileName(full);
            database = new DatabaseObject(workspace, displayFull, readOnly, exclusive, session, coordinator);
            kept = true;
            return CallResult.Nothing;
        }
        finally
        {
            if (!kept)
            {
                if (session is not null)
                {
                    session.DisposeAll();
                }
                else
                {
                    lockFile?.Dispose();
                    encryptedFile?.Dispose();
                    file.Dispose();
                }
                FileSessionPool.ReleaseCoordinatorIfEmpty(coordinator);
            }
        }
    }

    private static string ResolveOnDiskFileName(string fullPath)
    {
        string? dir = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName))
        {
            return fullPath;
        }
        try
        {
            foreach (string entry in Directory.EnumerateFiles(dir, fileName))
            {
                string actualName = Path.GetFileName(entry);
                if (string.Equals(actualName, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return Path.Combine(dir, actualName);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return fullPath;
    }

    private static string Format3045Path(string name, string full, FileFormat? format = null)
    {
        bool isAccdb = format is FileFormat.Ace2007 or FileFormat.Ace2010
            || (format is null && full.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase));
        return isAccdb ? full : name;
    }

    private static CallResult OpenDatabaseExclusiveConflictFailure(
        WorkspaceObject workspace,
        string name,
        string full,
        bool exclusive,
        EngineKind holderKind,
        bool holderExclusive,
        FileFormat? format)
    {
        string pathFor3045 = Format3045Path(name, full, format);
        if (holderKind == EngineKind.Ado && holderExclusive && !exclusive)
        {
            // evidence/r-q50-jk44-ddl-vis/vis-dao-ado-admit-accdb and vis-dao-ado-admit-mdb calls 166, 170:
            // ADO Exclusive (Mode=12) blocks DAO Shared RW & RO with DAO 3045 from DAO.Workspace.
            return workspace.Fail(3045, DaoErrors.FileAlreadyInUse(pathFor3045));
        }
        if (holderKind == EngineKind.Dao && holderExclusive)
        {
            // evidence/r-def-cat-txn/link-xproc-attach-exclusive-source (1280b0fb68.a1 calls b:3, b:12),
            // evidence/r-lock-1-2/accdb-dao-excl-rw-then-dao-shared-rw,
            // evidence/r-lock-1-2/mdb-dao-excl-rw-then-dao-shared-rw:
            // opening beside an unpooled exclusive DAO session fails DAO 3045 from DAO.Workspace without IErrorInfo.
            return workspace.Fail(3045, DaoErrors.FileAlreadyInUse(pathFor3045));
        }
        if (holderKind == EngineKind.Dao && !holderExclusive && exclusive)
        {
            // evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb (95ab69ba01.a1 calls b:3, b:73):
            // Exclusive open beside an unpooled shared DAO session fails 3704 on ACCDB and 3045 on Jet 4 MDB.
            bool isAce = format is FileFormat.Ace2007 or FileFormat.Ace2010
                || (format is null && full.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase));
            if (isAce && LockFile.TryReadActiveSharedHolder(full, out string? lockUser, out string? lockMachine))
            {
                return workspace.Fail(3704, DaoErrors.AlreadyOpenedByUser(lockUser!, lockMachine!));
            }
            return workspace.Fail(3045, DaoErrors.FileAlreadyInUse(pathFor3045));
        }
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.CrossEngineExclusiveOpen",
            $"OpenDatabase(exclusive={exclusive}) beside an open {holderKind} {(holderExclusive ? "exclusive" : "shared")} session is not recorded"));
    }

    /// <summary>
    /// A further OpenDatabase of a file the process already has open (W-05 <c>6xzx</c>; qualified.md R-LOCK-1 EX-PUBLIC,
    /// R-LOCK-2 RO-INPROC): admitted or refused by the first binding's mode (<see cref="PooledFileSession.Admit"/>:
    /// 3045 "file already in use" and 3704 "already opened by user" from DAO.Workspace, <c>evidence/r-lock-1-2/*-inproc-*</c>,
    /// <c>evidence/r-q46-dao-ddl-multi/mh-excl-*</c> calls 52–61, 79–81), it shares the pooled session. Its read-only
    /// state follows the open order (<c>evidence/r-q46-dao-ddl-multi/mh-rwro-*</c>, <c>evidence/r-q47-bigint-expr-edges/
    /// mh-rwro-close-rw-first-*</c>): a read-only binding beside a writable session inherits read/write (Updatable -1, its
    /// INSERT and dynaset Edit/Update succeed, also after the writer closed); a read/write binding beside a read-only
    /// session makes the session writable with a lock-file slot of its own (64 to 128 B) while the read-only binding stays
    /// read-only (Updatable 0, INSERT 3073).
    /// </summary>
    private static CallResult Join(WorkspaceObject workspace, string name, string full, bool exclusive, bool readOnly, string? password, PooledFileSession pooled, out DatabaseObject? database)
    {
        database = null;
        ComDatabaseSession session = pooled.Session;
        byte[] page0;
        using (PagePin? pin0 = session.Cache.Pin(0).Pin)
        {
            if (pin0 is null)
            {
                return CallResult.Fail(Failure.NotImplemented("OpenDatabase could not read cached page 0 during pool join"));
            }
            page0 = pin0.Bytes.ToArray();
        }
        if (!DatabaseProtection.TryAuthenticate(page0, password, out DatabaseProtectionInfo? protInfo, out _, out _, session.Format))
        {
            return protInfo?.Kind == DatabaseProtectionKind.UnsupportedProvider
                ? CallResult.Fail(Failure.NotModelled("NotModelled.UnsupportedCryptoProvider", protInfo.FailureDetail ?? "unsupported encryption provider"))
                : workspace.Fail(3031, "Not a valid password.");
        }
        switch (pooled.Admit(new FileBinding(exclusive, readOnly, workspace.UserName), session.Profile.Format == FileFormat.Jet4))
        {
            case InProcessRefusal.FileInUse:
                return workspace.Fail(3045, DaoErrors.FileAlreadyInUse(Format3045Path(name, full, session.Profile.Format)));
            case InProcessRefusal.OpenedByUser:
                return workspace.Fail(3704, DaoErrors.AlreadyOpenedByUser(pooled.First.UserName, Environment.MachineName));
        }
        if (!readOnly && session.ReadOnly)
        {
            if (session.LargeFileState == LargeFileState.UnsealedOversizedRecovery)
            {
                // Astra C1: never upgrade an unsealed oversized read-only inspection session to shared read-write.
                return workspace.Fail(
                    3049,
                    $"Cannot open unsealed oversized database '{name}' ({session.PageCount} pages > {LargeFileMode.StandardMaxPages} without Page 0 0x80 seal; Astra C1 UnsealedOversizedRecovery) for shared read-write access.");
            }
            OpenResult upgrade = session.TryOpenFileSharedReadWriteCandidate(out WindowsFile? candidate);
            if (!upgrade.Succeeded)
            {
                if (upgrade.NativeError == 5)
                {
                    return workspace.Fail(3051, DaoErrors.CannotOpenOrWriteFile(name));
                }
                if (upgrade.SharingViolation)
                {
                    return workspace.Fail(3045, DaoErrors.FileAlreadyInUse(Format3045Path(name, full, session.Profile.Format)));
                }
                return CallResult.Fail(Failure.NotImplemented($"OpenDatabase read/write beside a read-only binding when the file cannot be upgraded to read/write (Win32 {upgrade.NativeError})"));
            }
            LockFile? writerSlot = null;
            if (!session.Exclusive)
            {
                writerSlot = LockFile.Join(full, Environment.MachineName, workspace.UserName, out int? lockError);
                if (writerSlot is null)
                {
                    candidate?.Dispose();
                    if (lockError == 5)
                    {
                        return workspace.Fail(3051, DaoErrors.CannotOpenOrWriteFile(LockFile.PathFor(name)));
                    }
                    return CallResult.Fail(Failure.NotImplemented($"OpenDatabase read/write beside a read-only binding when the lock file cannot be joined (Win32 {lockError}; T-LOCK-11)"));
                }
            }
            if (!session.CommitFileSharedReadWriteUpgrade(candidate))
            {
                writerSlot?.Dispose();
                return CallResult.Fail(Failure.NotImplemented("OpenDatabase read/write beside a read-only binding when the session file was closed or poisoned during upgrade"));
            }
            session.AdmitWriter(writerSlot);
        }
        bool isOwnWriter = !readOnly;
        bool inheritWritable = readOnly && !pooled.First.ReadOnly && pooled.ActiveWriters > 0;
        FileSessionPool.AddHolder(pooled, isOwnWriter);
        // r-q2-cursor-dao/boot-alias-path-open-twice calls 12, 36, 48, 67: alias spellings (upper-case, forward slashes, dot segments)
        // return the canonical path casing of the opened file.
        database = new DatabaseObject(workspace, pooled.FullPath, readOnly: readOnly && !inheritWritable, inheritedWritable: inheritWritable, pooled);
        return CallResult.Nothing;
    }

    /// <summary>
    /// Create a new database file atomically under exclusive admission (R-LOCK-1 EX-CREATE, R-CAT-1 CAT-NEW,
    /// W-07/new-database-image), write the synthesized image through <see cref="NativeProgram"/> /
    /// <see cref="NativeProgramExecutor"/>, and return the open exclusive <see cref="DatabaseObject"/> with no
    /// <c>.laccdb</c> or <c>.ldb</c> lock file. An existing destination is refused with DAO 3204 without touching its bytes.
    /// </summary>
    public static CallResult Create(WorkspaceObject workspace, string name, NewDatabaseRequest request, out DatabaseObject? database)
    {
        database = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return workspace.Fail(3044, DaoErrors.NotAValidPath(name));
        }
        string full;
        try
        {
            full = Path.GetFullPath(name);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return workspace.Fail(3044, DaoErrors.NotAValidPath(name));
        }
        string? directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            return workspace.Fail(3044, DaoErrors.NotAValidPath(name));
        }

        FormatDescriptor format = FormatDescriptor.Jet4Family;
        byte[][] synthesizedPages = NewDatabaseSynthesizer.SynthesizePages(request, format);

        if (SessionFile.CreateNewExclusive(full, out OpenResult opened) is not { } file)
        {
            if (opened.AlreadyExists)
            {
                return workspace.Fail(3204, DaoErrors.DatabaseAlreadyExists);
            }
            if (opened.PathNotFound)
            {
                return workspace.Fail(3044, DaoErrors.NotAValidPath(name));
            }
            return CallResult.Fail(Failure.NotImplemented($"CreateDatabase when the file cannot be created (Win32 {opened.NativeError}, sharing violation {opened.SharingViolation})"));
        }

        bool created = true;
        try
        {
            var revisions = new PreparedRevision[synthesizedPages.Length];
            for (int i = 0; i < synthesizedPages.Length; i++)
            {
                revisions[i] = new PreparedRevision(i + 1, (ulong)i, synthesizedPages[i])
                {
                    Initialize = true,
                    Purpose = WritePurpose.Initialize,
                };
            }
            var unit = new PreparedUnit(format.PageSize, revisions);
            ProgramCompilation compiled = NativeProgram.Compile(unit, ProgramPolicy.CrashOrderData, file.Incarnation, extent: 0);
            if (!compiled.Succeeded)
            {
                return CallResult.Fail(Failure.NotImplemented("CreateDatabase native program compilation failed: " + compiled.Failure));
            }
            NativeOutcome outcome = NativeProgramExecutor.Run(compiled.Program!, file);
            if (!outcome.Completed)
            {
                return CallResult.Fail(Failure.NotImplemented($"CreateDatabase write failed ({outcome.Kind}): {outcome.Cause}"));
            }

            ProfileRefusal refusal = ProfileSelector.Select(synthesizedPages[0], out FileProfile? profile, format);
            if (profile is null)
            {
                return CallResult.Fail(Failure.NotImplemented($"CreateDatabase synthesized header refused ({refusal})"));
            }

            ulong pageCount = (ulong)synthesizedPages.Length;
            DatabaseProtection.TryAuthenticate(synthesizedPages[0], request.Password, out _, out IFormatPageCipher cipher, out _, format);
            var cache = file.CreateCache(
                format.PageSize,
                workspace.Engine.CacheFrames,
                locks: null,
                cipher,
                out EncryptedDatabaseFile encryptedFile,
                extentPolicy: new FileExtentPolicy(LargeFileMode.StandardMaxExtentBytes));
            CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pageCount, out CatalogFailure? failure, readProperties: true);
            if (catalog is null)
            {
                encryptedFile.Dispose();
                return CallResult.Fail(Failure.NotImplemented("CreateDatabase catalog bootstrap failed: " + failure));
            }

            EngineState createEngine = workspace.Engine;
            var session = new ComDatabaseSession(
                file,
                lockFile: null,
                cache,
                profile,
                DatabaseHeader.Decode(synthesizedPages[0], format),
                pageCount,
                catalog,
                readOnly: false,
                "Database",
                (ctx, ent, tbl) => RegisterEditContextChanges(createEngine, full, cache, ctx, ent, tbl),
                exclusive: true,
                encryptedFile: encryptedFile);
            database = new DatabaseObject(workspace, full, readOnly: false, exclusive: true, session, coordinator: null, createdByCreateDatabase: true);
            created = false;
            return CallResult.Nothing;
        }
        finally
        {
            if (created)
            {
                CleanupCreatedFile(file, full);
            }
        }
    }

    private CallResult NewPassword(ReadOnlySpan<nint> args)
    {
        if (Closed)
        {
            return Fail(3420, DaoErrors.ObjectInvalid);
        }
        if (args.Length < 2)
        {
            return CallResult.Fail(Failure.NotImplemented("Database.NewPassword with fewer than 2 arguments"));
        }
        string? oldPassword = Args.Text(args[0]) ?? (Args.TypeOf(args[0]) == VarType.Bstr ? "" : null);
        string? newPassword = Args.Text(args[1]) ?? (Args.TypeOf(args[1]) == VarType.Bstr ? "" : null);
        if (oldPassword is null || newPassword is null)
        {
            return CallResult.Fail(Failure.NotImplemented("Database.NewPassword with non-string arguments"));
        }
        if (ReadOnly || InheritedWritable)
        {
            return Fail(3027, DaoErrors.ReadOnly);
        }
        if (!_session.Exclusive)
        {
            return Fail(3621, "Cannot change password on a shared open database.");
        }
        _workspace.Transactions.EndLazyBurst(Cache);
        if (_workspace.Transactions.OverlayOf(Cache) is not null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.NewPasswordInTransaction",
                "Database.NewPassword with an active transaction overlay is not recorded"));
        }
        if (_workspace.Transactions.TryPeekDeferredCatalogCommit(Cache, out DeferredCatalogCommit? pendingNewPwd)
            && pendingNewPwd is { Kind: DeferredCatalogCommitKind.QueryDef or DeferredCatalogCommitKind.TableDefAppend })
        {
            // r-enc-link/create-enc-accdb-newpwd & create-enc-mdb-newpwd call 32:
            // CreateQueryDef on an exclusive session queues a deferred catalog commit that must flush before NewPassword.
            (MutationOpen flushOpen, string? flushDetail) = _workspace.Transactions.FlushDeferredCatalogCommitIfAny(Cache);
            if (flushOpen != MutationOpen.None)
            {
                return EditPublication.Open(flushOpen, flushDetail);
            }
        }
        if (_workspace.Transactions.TryPeekDeferredCatalogCommit(Cache, out _)
            || _workspace.Transactions.PeekDeferredCloseEdits(Cache).Count > 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.NewPasswordPendingWrite",
                "Database.NewPassword while deferred catalog/close writes are pending is not recorded"));
        }
        NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
            Cache,
            _workspace.Transactions,
            Catalog,
            PageCount,
            Format,
            readOnly: false,
            exclusiveSession: true,
            oldPassword,
            newPassword,
            encryptedFile: _session.EncryptedFile,
            ensureWritable: pages => _session.Writable(pages, out string? wFail) is null ? wFail : null);
        if (outcome.RecoveryUnresolved)
        {
            // BUG-REKEY-RESTORE (W-L1 / R-ENC-1 ENC-FAIL / II-08): quarantine the session against further
            // ordinary mutation and propagate the unresolved recovery failure explicitly.
            string reason = outcome.RestorationReceipt?.UnresolvedDetail
                ?? outcome.Accepted.Detail
                ?? "ACCDB NewPassword rollback restoration is unresolved";
            _session.QuarantineUnresolvedRecovery(reason);
            return EditPublication.Open(
                outcome.Accepted.Open != MutationOpen.None ? outcome.Accepted.Open : MutationOpen.Publication,
                reason);
        }
        if (outcome.ErrorNumber is { } errNo)
        {
            return Fail(errNo, outcome.ErrorDescription!);
        }
        if (outcome.NotModelledTag is { } tag)
        {
            return CallResult.Fail(Failure.NotModelled(tag, outcome.NotModelledDetail ?? tag));
        }
        if (outcome.Accepted.Error is { } error)
        {
            return EditPublication.Published(error);
        }
        if (outcome.Accepted.Open != MutationOpen.None)
        {
            return EditPublication.Open(outcome.Accepted.Open, outcome.Accepted.Detail);
        }
        return CallResult.Nothing;
    }

    private static void CleanupCreatedFile(SessionFile file, string fullPath)
    {
        file.Dispose();
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// The shared edit state of a table of this Database (II-07 §14; W-05/edit-frames): its <see cref="MutationSemantics"/>
    /// compiled once from the TableDef and its stored property blob (CAT-P: Required, AllowZeroLength, DefaultValue,
    /// ValidationRule and ValidationText; v8qw's PropertyBlobs) through the expression service's adapters
    /// (<see cref="ExpressionRuleBinder"/>), its AutoNumber counter, the unique probe over its stored trees, and whether a
    /// relationship names it (MSysRelationships). Made at the first edit member of a recordset over the table and shared by
    /// every recordset of this Database over it; null with the reason when the table's definition or blob cannot be read.
    /// </summary>
    public TableEditContext? EditContext(CatalogEntry entry, out string? failure)
    {
        if (!HasActiveOverlaySchema)
        {
            return _session.EditContext(entry, out failure);
        }
        failure = null;
        if ((_overlayEditContexts ??= []).TryGetValue(entry.Id, out TableEditContext? known))
        {
            return known;
        }
        if (Definition(entry, out failure) is not { } table)
        {
            return null;
        }
        PropertyBlob? blob = Blob(entry, out failure);
        if (failure is not null)
        {
            return null;
        }
        if (Relationships(out failure) is not { } relationships)
        {
            return null;
        }
        if (OverlayCheckConstraints(out failure) is not { } checkConstraints)
        {
            return null;
        }
        ulong extent = OverlayExtentPages;
        _overlayRuleBinder ??= new ExpressionRuleBinder(CreateExpressionContext(ExpressionUse.Query));
        var semantics = MutationSemantics.Compile(
            entry.Name,
            table,
            blob,
            _overlayRuleBinder,
            Format.IndexDescriptor,
            CheckConstraintCatalog.ForTable(checkConstraints, entry.Name));
        try
        {
            _overlayRelationshipContext ??= new CatalogRelationshipContext(Cache, Format, relationships, extent, ResolveOverlayEditContextByName);
            IRelationshipProbe? relProbe = _overlayRelationshipContext.ForTable(entry.Name, table);
            var context = new TableEditContext(semantics, new StoredUniqueProbe(Cache, Format, table, extent), SessionLocale.Lcid, relProbe is not null, new TableFootprints(Cache, Format, table, extent), relProbe);
            if (semantics.HasAppendOnlyColumns)
            {
                IMutationRuleBinder binder = _overlayRuleBinder;
                int tableId = entry.Id;
                CatalogSnapshot snap = Catalog;
                ulong ext = extent;
                context.AfterRowMutation = (ws, kind, newVals, oldVals) =>
                    ComplexVersionHistory.RecordIfNeeded(Cache, Format, snap, ext, SessionLocale.Lcid, semantics, tableId, binder, ws, kind, newVals, oldVals);
            }
            OnEditContextCreated(context, entry, table);
            _overlayEditContexts.Add(entry.Id, context);
            return context;
        }
        catch
        {
            semantics.Dispose();
            throw;
        }
    }

    private TableEditContext? ResolveOverlayEditContextByName(string tableName)
    {
        CatalogEntry? entry = Catalog.LocalTables(Format).FirstOrDefault(e => CatalogRelationshipContext.NamesEqual(e.Name, tableName));
        return entry is null ? null : EditContext(entry, out _);
    }

    /// <summary>MSysObjects Type 9 SQL CHECK constraints read over this Workspace's overlay when depth-1 DDL is active; null with the reason when unreadable.</summary>
    private IReadOnlyList<CheckConstraintCatalogEntry>? OverlayCheckConstraints(out string? failure)
    {
        failure = null;
        if (_overlayCheckConstraints is null)
        {
            _overlayCheckConstraints = _session.CheckConstraints(out failure, _workspace.Transactions.OverlayOf(Cache), Catalog, OverlayExtentPages);
        }
        return _overlayCheckConstraints;
    }

    /// <summary>MSysRelationships, read once per Database at first use (or from this Workspace's overlay when depth-1 DDL is active); null with the reason when it cannot be read.</summary>
    public IReadOnlyList<Relationship>? Relationships(out string? failure)
    {
        if (!HasActiveOverlaySchema)
        {
            return _session.Relationships(out failure);
        }
        failure = null;
        if (_overlayRelationships is null)
        {
            _overlayRelationships = RelationshipCatalog.Read(Cache, Format, Catalog, OverlayExtentPages, out failure, _workspace.Transactions.OverlayOf(Cache));
            if (_overlayRelationships is null)
            {
                failure = "MSysRelationships cannot be read: " + failure;
            }
        }
        return _overlayRelationships;
    }

    internal void RegisterComplexChild(ComplexChildRecordsetObject child)
    {
        if (!_complexChildren.Contains(child))
        {
            _complexChildren.Add(child);
        }
    }

    internal void UnregisterComplexChild(ComplexChildRecordsetObject child) => _complexChildren.Remove(child);

    /// <summary>How the open recordsets of this Database hold <paramref name="table"/>: locked by any one locks it; else the first hold no record decides.</summary>
    public TableHold Hold(string table)
    {
        TableHold hold = TableHold.None;
        foreach (IDatabaseRecordset r in _recordsets)
        {
            TableHold h = r.Holds(table);
            if (h == TableHold.Locked)
            {
                return h;
            }
            if (h != TableHold.None && hold == TableHold.None)
            {
                hold = h;
            }
        }
        foreach (ComplexChildRecordsetObject child in _complexChildren)
        {
            if (!child.Closed
                && ReferenceEquals(child.TargetSession, _session)
                && string.Equals(child.FlatTableName, table, StringComparison.OrdinalIgnoreCase))
            {
                return TableHold.Locked;
            }
        }
        if (_workspace.Transactions.Depth > 0
            && Catalog.LocalTables(Format).FirstOrDefault(e => string.Equals(e.Name, table, StringComparison.OrdinalIgnoreCase)) is { Id: > 0 } localEntry
            && _workspace.HasTxnDmlTableHold(_session, (ulong)(uint)localEntry.Id))
        {
            return TableHold.Locked;
        }
        return hold;
    }

    internal bool AnyLinkedSourceTargets(IEnumerable<string> sourceTableNames, ComDatabaseSession targetSession, string sourceTableName)
    {
        if (Catalog.TablesContainer is not int container)
        {
            return false;
        }
        foreach (string name in sourceTableNames)
        {
            CatalogEntry? linked = Catalog.Entries.FirstOrDefault(e =>
                e.ParentId == container && e.Type == 6 && NamesEqual(e.Name, name));
            if (linked is null
                || string.IsNullOrWhiteSpace(linked.Database)
                || string.IsNullOrWhiteSpace(linked.ForeignName)
                || !string.Equals(linked.ForeignName, sourceTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(linked.Database);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (_linkedSessions.TryGetValue(fullPath, out (PooledFileSession Pooled, bool IsOwnWriter) held)
                && !held.Pooled.Session.Closed
                && ReferenceEquals(held.Pooled.Session, targetSession))
            {
                return true;
            }
        }
        return false;
    }

    private bool HoldsLinkedTarget(ComDatabaseSession targetSession, string sourceTableName)
    {
        foreach (IDatabaseRecordset r in _recordsets)
        {
            if (r.HoldsLinkedTarget(targetSession, sourceTableName))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>How the open recordsets of every Database handle of this engine sharing this file hold <paramref name="table"/>.</summary>
    internal TableHold SharedHold(string table)
    {
        TableHold hold = Hold(table);
        if (hold == TableHold.Locked)
        {
            return hold;
        }
        foreach (DatabaseObject d in Engine.Sessions)
        {
            if (d.Closed || ReferenceEquals(d, this))
            {
                continue;
            }
            if (ReferenceEquals(d._pooled, _pooled))
            {
                TableHold h = d.Hold(table);
                if (h == TableHold.Locked)
                {
                    return h;
                }
                if (h != TableHold.None && hold == TableHold.None)
                {
                    hold = h;
                }
            }
            else if (d.HoldsLinkedTarget(_session, table))
            {
                // r-fix-cat-txn/link-schema-change-own-source call 33:
                // an open Recordset over a linked TableDef in another DatabaseObject locks the source table against DDL (DAO 3211).
                return TableHold.Locked;
            }
        }
        return hold;
    }

    /// <summary>The database as the SQL layer binds and runs against it, made once per Database.</summary>
    public DatabaseSql Sql => _sql ??= new DatabaseSql(this);

    /// <summary>
    /// Refresh clean cached pages modified on disk by another in-process engine (e.g. ADO) when
    /// <c>DBEngine.Idle(dbRefreshCache)</c> is called (R-LOCK-3 / r-q50-jk44-ddl-vis/vis-ado-txn-dao-read-accdb,
    /// vis-cross-cursors-dml-accdb, vis-cross-ddl-accdb).
    /// </summary>
    internal void RefreshIfPageTimeoutExpired()
    {
        if (!Closed && _session.IsPageTimeoutExpired(Engine.PageTimeoutMs))
        {
            RefreshFromDisk();
        }
    }

    internal void RefreshIfExternalOsWrite()
    {
        if (!Closed && _session.RefreshIfExternalOsWrite())
        {
            ExternalCatalogEpoch++;
            CatalogSnapshot before = _session.Catalog;
            _session.ReloadCatalogFromCache(IsTableHeld, () => OnSharedCatalogReloaded(before));
            HashSet<int> externallyDropped = [.. before.LocalTables(Format)
                .Where(e => !Catalog.LocalTables(Format).Any(n => n.Id == e.Id))
                .Select(e => e.Id)];
            if (externallyDropped.Count > 0)
            {
                (_peerDropped ??= []).UnionWith(externallyDropped);
                foreach (int droppedId in externallyDropped)
                {
                    _session.ClearExternalPreservedRowCount(droppedId);
                }
            }
            _sql?.Forget();
        }
    }

    internal void RefreshFromDisk()
    {
        if (_session.RefreshExternallyModifiedPages(filterPages: null))
        {
            ExternalCatalogEpoch++;
            CatalogSnapshot before = _session.Catalog;
            _session.ReloadCatalogFromCache(IsTableHeld, () => OnSharedCatalogReloaded(before));
            HashSet<int> externallyDropped = [.. before.LocalTables(Format)
                .Where(e => !Catalog.LocalTables(Format).Any(n => n.Id == e.Id))
                .Select(e => e.Id)];
            if (externallyDropped.Count > 0)
            {
                (_peerDropped ??= []).UnionWith(externallyDropped);
                foreach (int droppedId in externallyDropped)
                {
                    _session.ClearExternalPreservedRowCount(droppedId);
                }
            }
            if (_queryDefs is not null)
            {
                // evidence/r-def-cat-txn/cat-xproc-catalog-visibility (8e9a69fe3c.a1 calls 34-36) and
                // evidence/r-fix-cat-txn/cat-xproc-catalog-visibility (8a01a7b908.a1 calls 19, 24-25):
                // QueryDefs membership reflects externally added/removed saved queries immediately once cache refreshes
                // (via DBEngine.Idle(8) or PageTimeout), while already-held QueryDef wrappers keep their prior SQL
                // until explicit QueryDefs.Refresh() (evidence/r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb
                // dcc762e017.a1), and TableDefs and Properties stay cached until Refresh().
                List<DaoObject> evicted = [];
                _queryDefs.Relist(evicted: evicted);
                foreach (DaoObject wrapper in evicted)
                {
                    if (wrapper is QueryDefObject qd && qd.Mode == QueryDefMode.Saved)
                    {
                        (_pendingExternallyDeletedQueryDefs ??= []).Add(new WeakReference<QueryDefObject>(qd));
                    }
                }
            }
            _sql?.Forget();
        }
    }

    /// <summary>Refresh page 0 (and a target table's pages when <paramref name="targetTableName"/> is given) before a write/publication.</summary>
    internal void RefreshBeforeWrite(bool allPages = false) => _session.RefreshBeforeWrite(allPages);

    /// <summary>
    /// Refresh page 0/1 and the TableDef segment chain of <paramref name="targetTableName"/> on its owning session
    /// (local or linked backend) before <c>Recordset.AddNew</c> so an already-open cursor sees peer AutoNumber
    /// advances (<c>evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb</c>
    /// <c>1e75b79cd3.a1</c> calls a:1020-1035, b:10-12).
    /// </summary>
    internal void RefreshTargetTableDefBeforeAddNew(string? targetTableName)
    {
        if (!string.IsNullOrWhiteSpace(targetTableName)
            && Catalog.TablesContainer is int container
            && Catalog.Entries.FirstOrDefault(e => e.ParentId == container && e.Type == 6 && NamesEqual(e.Name, targetTableName)) is { Database: { } dbPath, ForeignName: { } foreign }
            && !string.IsNullOrWhiteSpace(dbPath)
            && !string.IsNullOrWhiteSpace(foreign)
            && _linkedSessions.TryGetValue(Path.GetFullPath(dbPath), out (PooledFileSession Pooled, bool IsOwnWriter) linked))
        {
            ComDatabaseSession backend = linked.Pooled.Session;
            if (!backend.Exclusive && backend.HasExternalLockFile)
            {
                backend.RefreshTableDefBeforeAddNew(foreign, _workspace.Transactions);
            }
            return;
        }
        if (!Exclusive && _session.HasExternalLockFile)
        {
            _session.RefreshTableDefBeforeAddNew(targetTableName, _workspace.Transactions);
        }
    }

    /// <summary>Refresh page 0/1 and <paramref name="targetTableName"/>'s pages before a targeted DML write, preserving staleness on unrelated tables.</summary>
    internal void RefreshTableBeforeWrite(string? targetTableName)
    {
        RefreshTablePagesBeforeWrite(targetTableName, targetDataPages: null, refreshExternalDataPages: true, retireEditContext: true);
    }

    internal void RefreshTablePagesBeforeWrite(
        string? targetTableName,
        IReadOnlyCollection<ulong>? targetDataPages,
        bool refreshExternalDataPages,
        bool retireEditContext)
    {
        _session.RefreshTablePagesBeforeWrite(targetTableName, targetDataPages, refreshExternalDataPages, retireEditContext);
        if (!string.IsNullOrWhiteSpace(targetTableName)
            && Catalog.TablesContainer is int container
            && Catalog.Entries.FirstOrDefault(e => e.ParentId == container && e.Type == 6 && NamesEqual(e.Name, targetTableName)) is { Database: { } dbPath, ForeignName: { } foreign }
            && !string.IsNullOrWhiteSpace(dbPath)
            && !string.IsNullOrWhiteSpace(foreign)
            && _linkedSessions.TryGetValue(Path.GetFullPath(dbPath), out (PooledFileSession Pooled, bool IsOwnWriter) linked))
        {
            linked.Pooled.Session.RefreshTablePagesBeforeWrite(foreign, targetDataPages, refreshExternalDataPages, retireEditContext);
        }
    }

    /// <summary>Whether another in-process session has written catalog pages that this session has not refreshed yet.</summary>
    internal bool HasPendingExternalCatalogWrites() => _session.HasPendingExternalCatalogWrites();

    /// <summary>Whether commits on <paramref name="cache"/> target page-0 secondary slot <c>0x0E04</c> (ReadOnlyFirst or lock-file slot 2; r-q50-jk44-ddl-vis/vis-dao-ado-admit-accdb).</summary>
    internal bool IsSecondaryCommitSlot(PageCache cache) => ((IPublicationTarget)_session).IsSecondaryCommitSlot(cache);

    /// <summary>
    /// If the most recent lock conflict on this session's cache was held by an in-process ADO Connection, return its
    /// user name so DAO reports <c>3260</c> instead of <c>3188</c> (r-q50-jk44-ddl-vis/vis-cross-conflict-accdb).
    /// </summary>
    internal bool TryResolveCrossEngineLock(out string holderUserName)
    {
        if (TryResolveCrossEngineLockOnSession(_session, out holderUserName))
        {
            return true;
        }
        foreach ((PooledFileSession pooled, _) in _linkedSessions.Values)
        {
            if (!pooled.Session.Closed && TryResolveCrossEngineLockOnSession(pooled.Session, out holderUserName))
            {
                return true;
            }
        }
        holderUserName = "";
        return false;
    }

    private static bool TryResolveCrossEngineLockOnSession(ComDatabaseSession session, out string holderUserName)
    {
        if (session.Cache.LastConflictHolder is { } id
            && session.FileCoordinator is { } coord
            && coord.TryGetLockerOwner(id, out LockerOwner owner)
            && owner.Kind == EngineKind.Ado)
        {
            session.RecordCrossEngineLockConflict();
            holderUserName = owner.UserName;
            return true;
        }
        holderUserName = "";
        return false;
    }

    internal void RefreshAllConflictInvalidatedPages()
    {
        _session.RefreshConflictInvalidatedPages();
        foreach ((PooledFileSession pooled, _) in _linkedSessions.Values)
        {
            if (!pooled.Session.Closed)
            {
                pooled.Session.RefreshConflictInvalidatedPages();
            }
        }
    }

    /// <summary>
    /// Refuse unrecorded operations interleaved while a DAO <c>TableDefs.Append</c> deferred TableDef write is pending
    /// on this Database's cache (qualified.md <c>R-FMT-2, R-CRASH-1 r-q41</c>).
    /// For shared ACCDB <c>TableDef.Fields.Append</c> followed by a SELECT snapshot <c>OpenRecordset</c>
    /// (<c>r-dao-1b/coll-append-field-existing-rows</c> call 24), flush the deferred TableDef write cleanly.
    /// </summary>
    internal CallResult? PendingDeferredTableDefRefusal(string name, string operation, bool allowFieldAppendFlush = false, bool allowTableAppendOpenFlush = false)
    {
        if (_workspace.Transactions.TryPeekDeferredCatalogCommit(Cache, out DeferredCatalogCommit? pending)
            && pending is { Kind: DeferredCatalogCommitKind.TableDefAppend, PendingTableDefPage: not null })
        {
            if ((allowFieldAppendFlush
                    && !Exclusive
                    && Profile.IsAce
                    && _session.LastDeferredFieldAppendPage == pending.PendingTableDefPage)
                || (allowTableAppendOpenFlush
                    && (Profile.IsAce || (Exclusive && _session.LastDeferredFieldAppendPage == pending.PendingTableDefPage))))
            {
                _session.LastDeferredFieldAppendPage = null;
                ClearSameWorkspacePendingDeferredCatalogCaches();
                (MutationOpen open, string? detail) = _workspace.Transactions.FlushDeferredCatalogCommitIfAny(Cache);
                return open != MutationOpen.None ? EditPublication.Open(open, detail) : null;
            }
            return CallResult.Fail(Failure.NotModelled(
                name,
                $"{operation} while a DAO TableDefs.Append deferred TableDef write (page {pending.PendingTableDefPage}) is pending is not recorded (qualified.md R-FMT-2, R-CRASH-1 r-q41)"));
        }
        return null;
    }

    /// <summary>
    /// Flush any pending deferred <c>TableDefs.Append</c> / <c>Fields.Append</c> commit before a SQL <c>Execute</c>
    /// statement (<c>Database.Execute</c>, <c>QueryDef.Execute</c>): ACE writes the deferred TDEF page (+1 to page-0
    /// <c>0xE00</c>) before the statement runs (<c>evidence/r-q56-dao-ddl-props/exec-pending-deferred-tdef-accdb</c>,
    /// <c>-mdb</c>; <c>evidence/r-ado-1b/create-main</c>, <c>create-mdb</c>; <c>evidence/r-cursor-1b/create-bulk</c>).
    /// </summary>
    internal CallResult? FlushPendingDeferredTableDefForExecute()
    {
        if (_workspace.Transactions.TryPeekDeferredCatalogCommit(Cache, out DeferredCatalogCommit? pending)
            && pending is { Kind: DeferredCatalogCommitKind.TableDefAppend })
        {
            bool reloadCatalog = pending.PendingTableDefPage is null;
            _session.LastDeferredFieldAppendPage = null;
            ClearSameWorkspacePendingDeferredCatalogCaches();
            (MutationOpen open, string? detail) = _workspace.Transactions.FlushDeferredCatalogCommitIfAny(Cache);
            if (open != MutationOpen.None)
            {
                return EditPublication.Open(open, detail);
            }
            if (reloadCatalog && SchemaPublished(PageCount) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
        }
        return null;
    }

    /// <summary>
    /// OpenRecordset(Name, Type, Options, LockEdit) on a local table: table-type, dynaset, snapshot or forward-only; on
    /// SELECT text or a saved select query, a recordset over the SQL executor (<see cref="SelectRoute"/>). Not yet:
    /// crosstabs and the other saved families (W-06/relational-spill, W-07), LockEdit, editing (W-05).
    /// </summary>
    private CallResult OpenRecordset(ReadOnlySpan<nint> args)
    {
        if (Closed)
        {
            return Fail(3420, DaoErrors.ObjectInvalid);
        }
        if (PendingDeferredTableDefRefusal(
                "NotModelled.OpenRecordsetWithPendingDeferredTableDef",
                "OpenRecordset",
                allowFieldAppendFlush: args.Length > 1 && Args.Int32(args[1], omitted: null) == 4 && Args.SqlText(args[0]) is { } openSql && openSql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase),
                allowTableAppendOpenFlush: args.Length > 1 && Args.Int32(args[1], omitted: null) == 1 && !string.IsNullOrWhiteSpace(Args.SqlText(args[0])) && !Args.SqlText(args[0])!.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) is { } deferredRefusal)
        {
            return deferredRefusal;
        }
        // evidence/r-def-expr-sql/str-sql-text-edge-bytes (#7, #14, #21, #28, #84, #91, #98, #105, #126):
        // ACE decodes SQL/source BSTRs with LPCWSTR semantics (odd-byte zero-extended + NUL-truncated).
        string? name = Args.SqlText(args[0]);
        if (name is null)
        {
            return CallResult.Fail(Failure.NotImplemented("OpenRecordset with a null source"));
        }
        int? type = null;
        if (args.Length > 1 && args[1] != 0 && !TypedCall.IsMissing(Args.Cell(args[1])))
        {
            type = Args.Int32(args[1], omitted: null);
            if (type is null)
            {
                CalcDb.Foundation.VarType typeVt = (CalcDb.Foundation.VarType)ByRefValues.Dereference(Args.Cell(args[1])).Vt;
                if (typeVt is CalcDb.Foundation.VarType.Null or CalcDb.Foundation.VarType.Bstr)
                {
                    // r-dao-1-err-1/err-bind-optional-cells calls 17, 34; r-dao-1-err-1/err-bind-types call 5;
                    // r-wire/opt-openrecordset calls 22, 100; r-q2-cursor-dao/byref-dao-openrecordset call 45:
                    // Null (including VT_BYREF|VT_VARIANT -> VT_NULL) or non-numeric BSTR Type fails 3421 without IErrorInfo.
                    return Fail(3421, DaoErrors.ConversionError);
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.OpenRecordsetTypeConversion",
                    $"OpenRecordset Type argument of type {typeVt} failed Int32 conversion (only Null and non-numeric BSTR 3421 are recorded)"));
            }
            if (type is not (1 or 2 or 4 or 8))
            {
                // r-dao-1-err-1/err-bind-optional-cells call 11 (Empty -> 0), err-bind-types call 23 (Bool True -> -1),
                // recordset-state-inventory call 44 (16 dbOpenDynamic), r-wire/opt-openrecordset call 16 (Empty -> 0):
                // invalid RecordsetType fails 3001 without IErrorInfo.
                return Fail(3001, DaoErrors.InvalidArgument);
            }
        }
        bool optionsMissing = args.Length > 2 && (args[2] == 0 || TypedCall.IsMissing(Args.Cell(args[2])));
        bool lockEditPresent = args.Length > 3 && args[3] != 0 && !TypedCall.IsMissing(Args.Cell(args[3]));
        if (optionsMissing && lockEditPresent)
        {
            // r-cursor-1b/open-argument-shapes, r-fix-cursor-dao/open-argument-shapes-rw (call 140):
            // OpenRecordset("F", 2, Missing, 3) fails 3001 ("Invalid argument.", no IErrorInfo) when Options is Missing and LockEdit is supplied.
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        int? options = Args.Int32(args.Length > 2 ? args[2] : 0, omitted: 0);
        int? lockEdit = null;
        if (lockEditPresent)
        {
            CalcDb.Values.NativeVariant* lockCell = Args.Cell(args[3]);
            if (!CalcDb.Values.OwnedVariant.TryChangeScalar(lockCell, CalcDb.Foundation.VarType.I4, SessionLocale.Lcid, out CalcDb.Values.NativeVariant lockConverted, out _))
            {
                CalcDb.Foundation.VarType lockVt = (CalcDb.Foundation.VarType)ByRefValues.Dereference(lockCell).Vt;
                if (lockVt is CalcDb.Foundation.VarType.Null or CalcDb.Foundation.VarType.Bstr)
                {
                    // r-cursor-1b/open-lockedits-values: VT_NULL or non-numeric BSTR LockEdit fails 3421 without IErrorInfo.
                    return Fail(3421, DaoErrors.ConversionError);
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.OpenRecordsetLockEditConversion",
                    $"OpenRecordset LockEdit argument of type {lockVt} failed Int32 conversion (only Null and non-numeric BSTR 3421 are recorded)"));
            }
            lockEdit = (int)lockConverted.Int64;
        }
        if (options is null)
        {
            return CallResult.Fail(Failure.NotImplemented("OpenRecordset with an Options argument that is not numeric"));
        }
        if (lockEdit is not (null or 2 or 3 or 4))
        {
            // r-cursor-1b/open-argument-shapes (call 149), r-cursor-1b/open-lockedits-values:
            // LockEdit outside {2 dbPessimistic, 3 dbOptimistic, 4 dbReadOnly} fails 3001 without IErrorInfo.
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        if (_workspace.Transactions.Depth == 0)
        {
            // evidence/r-lock-3-4-txn/txn-nest-observed (2a302d376e.a1 call b:25),
            // evidence/r-lock-3-4-txn/txn-multi-two-files (ad5b7e5587.a1 call b:22),
            // evidence/r-lock-3-4-txn/txn-local-xproc-other-table (05adce458b.a1 call a:42),
            // evidence/r-q-cat-txn-lock/txn-view-refresh-boundary (02e7d081f1.a1 calls b:36, b:54, b:72, b:90),
            // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:117-129),
            // evidence/r-txn-1b/xproc-uncommitted-ddl (call b:49 vs b:58):
            // OpenRecordset keeps clean cached pages stale within dbPageTimeout (5000 ms) unless DBEngine.Idle(8)
            // ran or a conflicting page was invalidated via RefreshConflictInvalidatedPages(), and refreshes on
            // PageTimeout expiry at transaction depth 0.
            RefreshIfPageTimeoutExpired();
        }
        CatalogEntry? entry = Catalog.LocalTables(Format).FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        if (type is null && options != 0 && !(entry is not null && options == 4 && lockEdit is null or 3))
        {
            // CUR-PROV: with the Type cell omitted, option 4 is recorded only on a local table with LockEdit omitted (open-argument-shapes) or 3 (prov-readonly-option-forms call 64: 3001).
            return CallResult.Fail(Failure.NotImplemented("OpenRecordset with Options and no Type (CUR-PROV's omitted-Type rule)"));
        }
        if (entry is null)
        {
            if (Catalog.TablesContainer is int linkedContainer
                && Catalog.Entries.FirstOrDefault(e => e.ParentId == linkedContainer && e.Type == 6 && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) is { } linkedEntry)
            {
                return OpenLinkedTableRecordset(linkedEntry, type, options.Value, lockEdit);
            }
            string trimmed = name.TrimStart();
            // evidence/r-lock-3-4-txn/write-timing-optimistic-seechanges (234b7b14d3.a1 call 7),
            // evidence/r-q99-ready-gate/lock-xproc-pessimistic-seechanges-ddl-accdb-mdb (b54d52d4a0.a1 calls 28, 121):
            // ACCDB and Jet 4 MDB SELECT dynaset (type 2) with dbSeeChanges (512) and dbOptimistic (3) are admitted.
            bool recordedQueryLockEdit = type == 2
                && trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && ((lockEdit is 2 or 3 && options == 0)
                    || ((Profile.IsAce || Profile.Format == FileFormat.Jet4) && lockEdit == 3 && options == 512));
            if (lockEdit is not null && !recordedQueryLockEdit)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.OpenRecordsetQueryLockEdit",
                    $"OpenRecordset of a query with LockEdit {lockEdit} and Options {options} (only local-table LockEdit, SELECT dynaset LockEdit 2/3 with Options=0, and ACCDB/Jet 4 MDB SELECT dynaset LockEdit 3 with dbSeeChanges 512 are recorded)"));
            }
            if (type != 1 && IsDirectSelectOrCrosstabSql(trimmed))
            {
                return SelectRoute.Open(this, name, type, options.Value, pessimistic: lockEdit != 3);
            }
            if (FindSavedQueryForDispatch(name) is { } saved)
            {
                return OpenSaved(saved, type, options.Value);
            }
            if (Catalog.Entries.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return CallResult.Fail(Failure.NotImplemented("OpenRecordset of a saved query MSysQueries does not list (W-06/relational-spill)"));
            }
            // Table-type (1) reports 3011 (r-oracle-1/failed-call-t1, r-wire/opt-openrecordset call 106,
            // r-err-1b/arg-openrs-opentable-on-sql call 7, r-cursor-1b/open-argument-shapes call 50);
            // non-table-type or omitted Type reports 3078 (r-dao-1-err-1/err-bind-types call 35, r-wire/opt-openrecordset call 112).
            return type == 1
                ? Fail(3011, DaoErrors.ObjectNotFound(name))
                : Fail(3078, SqlMessages.NoInputTable(name));
        }
        return OpenLocalTableRecordset(entry, type, options.Value, lockEdit, fromTableDef: false);
    }

    /// <summary>
    /// Shared local-table recordset open used by both <c>Database.OpenRecordset</c> and <c>_TableDef.OpenRecordset</c>
    /// (one open path; W-08 / R-DAO-1 / R-FMT-1): system tables fail 3112 from <c>DAO.Database</c> for recorded forms
    /// (<c>r-fmt-1/read-accdb-*</c> and <c>read-mdb-*</c> <c>_TableDef.OpenRecordset(4)</c>; <c>r-cat-1/msys-queries*</c>
    /// <c>Database.OpenRecordset("MSysQueries", 1)</c>); user tables open table-type (1), dynaset (2), snapshot (4) or
    /// forward-only (8).
    /// </summary>
    internal CallResult OpenLocalTableRecordset(CatalogEntry entry, int? type, int options, int? lockEdit, bool fromTableDef)
    {
        _session.RefreshConflictInvalidatedPages();
        if (PendingDeferredTableDefRefusal("NotModelled.OpenRecordsetWithPendingDeferredTableDef", "OpenRecordset") is { } deferredRefusal)
        {
            return deferredRefusal;
        }
        if (type is not (null or 1 or 2 or 4 or 8))
        {
            return CallResult.Fail(Failure.NotImplemented($"OpenRecordset type {type}"));
        }
        if ((entry.Flags & TableDefObject.SystemObjectFlag) != 0)
        {
            // r-fmt-1/read-accdb-* and read-mdb-* (52 records, tdf.OpenRecordset(4)): 3112 from DAO.Database;
            // r-cat-1/msys-queries and msys-queries-compacted (call 19, db.OpenRecordset("MSysQueries", 1)): 3112 from DAO.Database.
            bool recordedSystemOpen = fromTableDef ? type == 4 : type == 1;
            if (recordedSystemOpen && options == 0 && lockEdit is null)
            {
                return Fail(3112, SqlMessages.NoReadPermission(entry.Name));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.SystemTableOpenRecordset",
                $"OpenRecordset on system table '{entry.Name}' (fromTableDef={fromTableDef}) with Type={type?.ToString() ?? "(omitted)"}, Options={options}, LockEdit={lockEdit?.ToString() ?? "(omitted)"} is not recorded"));
        }
        if (_session.HasExternalLockFile
            && entry.Id > 0
            && !_session.TryProbeExternalTableNotExclusivelyLocked((ulong)(uint)entry.Id, Engine.LockWait, out string preExclUser, out string preExclMachine))
        {
            return Fail(3261, DaoErrors.TableExclusivelyLockedByUser(entry.Name, preExclUser, preExclMachine));
        }
        if (!fromTableDef
            && !ReadOnly
            && _workspace.Transactions.Depth == 0
            && !Exclusive
            && _session.HasExternalLockFile
            && SharedHold(entry.Name) == TableHold.None
            && entry.Id > 0)
        {
            if (_session.RefreshTableDefForOpen((uint)entry.Id, entry.Name, out bool tableDefMissing))
            {
                _sql?.Forget();
            }
            if (tableDefMissing)
            {
                return Fail(3011, DaoErrors.ObjectNotFound(entry.Name));
            }
        }
        if (Definition(entry, out string? viewFailure) is not { } table)
        {
            return CallResult.Fail(Failure.NotImplemented("OpenRecordset when the TableDef cannot be read: " + viewFailure));
        }
        // A local table opens table-type when no type is given (dbOpenTable 1); dynaset 2, snapshot 4 and forward-only 8
        // populate through the occurrence store (CUR-POP).
        // r-cursor-1b/open-argument-shapes, r-fix-cursor-dao/open-argument-shapes-rw (call 131):
        // when Type is omitted and Options is 4, ACE opens a table-type recordset without applying dbReadOnly (Updatable = !ReadOnly).
        int effectiveOptions = type is null && options == 4 ? 0 : options;
        int recordsetType = type ?? 1;
        if (recordsetType == 1 && lockEdit == 3)
        {
            // r-dao-1-err-1/err-bind-optional-cells call 5: db.OpenRecordset("T", Missing, 0, 3) -> 3001 (table-type rejects dbOptimistic).
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        if (lockEdit == 4 && recordsetType != 2)
        {
            // r-cursor-1b/open-lockedits-values only probes LockEdit = 4 (dbReadOnly) on dynaset (2).
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.OpenRecordsetLockEditReadOnlyType",
                $"OpenRecordset type {recordsetType} with LockEdit 4 (dbReadOnly) (only dynaset type 2 is recorded)"));
        }
        switch (RecordsetOptions.Admit(recordsetType, effectiveOptions, readOnlyDatabase: ReadOnly))
        {
            case OptionAdmission.InvalidArgument:
                return Fail(3001, DaoErrors.InvalidArgument);
            case OptionAdmission.NotModelled:
                return CallResult.Fail(Failure.NotImplemented($"OpenRecordset type {recordsetType} with Options {effectiveOptions} (an accepted option whose effect is not modelled: RecordsetOptions)"));
        }
        if (DenyReadTable(entry.Name) is { } denyReadTable)
        {
            return Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(denyReadTable));
        }
        if (recordsetType == 1 && DenyWriteTable(entry.Name) is { } denyWriteTable)
        {
            return Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(denyWriteTable));
        }
        TraversalFailure? traversal;
        // A table-type, dynaset, snapshot, or forward-only recordset reads this Workspace's own unpublished rows
        // through its live overlay while a level has changed the file and the committed images before the first change
        // (Isam PageSource, tasks rf2n, hm8k; evidence/r-q65-ready-gate/edit-publication-counter-and-rules-accdb-mdb e3b7830578.a1 calls 173-190).
        // Snapshot materializes its rows on Open and keeps those read values across Rollback while failing writes 3027.
        PageSource source = new(Cache, _workspace.Transactions);
        uint? tempStartPage = null;
        uint? bookmarkBase = null;
        (string Name, string Detail)? bookmarkBaseRefusal = null;
        if (recordsetType is 2 or 4)
        {
            tempStartPage = Engine.PeekFreeTempStartPage(excludingFamilyRoot: null, out bool hasMultiPageNeighbour, out bool hasUnrecordedMultiPageNeighbour);
            bookmarkBase = ResolveKeysetBookmarkBase(recordsetType, table, tempStartPage.Value, hasMultiPageNeighbour, hasUnrecordedMultiPageNeighbour, out bookmarkBaseRefusal);
        }
        ulong cursorExtent = OverlayExtentPages;
        IComparer<string>? databaseOrder = Collation is { } order
            ? Comparer<string>.Create((a, b) => order.Compare(a, b))
            : null;
        IRecordCursor? cursor = recordsetType == 1
            ? TableCursor.Open(source, Format, table, cursorExtent, (ulong)entry.Id, out traversal)
            : PopulationCursor.Open(source, Format, table, cursorExtent, forwardOnly: recordsetType == 8, out traversal,
                bookmarkBase: bookmarkBase,
                snapshot: recordsetType == 4,
                appendOnly: recordsetType == 2 && RecordsetOptions.IsAppendOnly(options),
                databaseOrder: databaseOrder);
        if (cursor is null)
        {
            return MapTraversalFailure(traversal, "OpenRecordset when the table cannot be traversed: ");
        }
        // Opening a local-table snapshot (OpenRecordset("Table", dbOpenSnapshot)) does NOT end ACE's lazy commit
        // burst at p0+0xE02 (evidence/r-q92-ready-gate/dao-collect-put-table-and-select-accdb-mdb 89b44ef035.a1
        // calls 86/225: both ACCDB and Jet 4 MDB keep the surrounding table + query edits in one burst, p0+0xE02 = 0x02).
        // SQL SELECT snapshots (evidence/r-q10-commit-counter-edits/two-edits-snapshot-between call 12;
        // evidence/r-fix-cursor-dao/edit-validation-errors-per-failure call 47) continue to end the burst in DatabaseSql.cs.
        EnsureReadOnlyFirstView();
        var recordset = new RecordsetObject(this, entry, cursor, recordsetType, effectiveOptions, lockEdit != 3, tempStartPage, bookmarkBaseRefusal, readOnlyByLockEdit: lockEdit == 4);
        if (tempStartPage is uint claimedStart)
        {
            Engine.OccupyTempPages(claimedStart, recordset);
        }
        if (!TryAcquireExternalTableLocksForRecordset(recordset, out CallResult lockFailure))
        {
            if (tempStartPage is uint claimedToRelease)
            {
                Engine.ReleaseTempPages(claimedToRelease, recordset);
            }
            recordset.Release();
            return lockFailure;
        }
        _recordsets.Add(recordset);
        CallResult result = Object(recordset);
        recordset.Release();
        return result;
    }

    /// <summary>
    /// A saved query opened as a recordset (Database.OpenRecordset by name, QueryDef.OpenRecordset): a select query runs its
    /// SQL as ACE renders it (QuerySql, CAT-Q); action and DDL queries fail 3219 from DAO.Database
    /// (r-cat-1b/qd-openrecordset-on-action); a saved ODBC pass-through query fails 3151 from DAO.Database
    /// (r-cat-1b/qd-passthrough-saved-run); the other families are not this slice's.
    /// </summary>
    public CallResult OpenSaved(SavedQuery query, int? type, int options)
    {
        if (PendingDeferredTableDefRefusal("NotModelled.OpenRecordsetWithPendingDeferredTableDef", "OpenRecordset") is { } deferredRefusal)
        {
            return deferredRefusal;
        }
        if (query.Family is QueryFamily.Update or QueryFamily.Delete or QueryFamily.Append or QueryFamily.MakeTable or QueryFamily.DataDefinition)
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (query.Family == QueryFamily.PassThrough)
        {
            string connect = query.TypeRow?.Name1 ?? "";
            if (TryExtractOdbcDsn(connect, out string dsn))
            {
                return Fail(3151, DaoErrors.OdbcConnectionFailed(dsn));
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.OpenPassThroughConnect", $"OpenRecordset of PassThrough query '{query.Name}' with Connect '{connect}' (only ODBC;DSN=... is recorded in r-cat-1b/qd-passthrough-saved-run)"));
        }
        if (query.Family is not (QueryFamily.Select or QueryFamily.Crosstab)
            && !(query.Family == QueryFamily.Union && (Profile.IsAce ? type is 2 or 4 : type == 4) && options == 0))
        {
            return CallResult.Fail(Failure.NotImplemented($"OpenRecordset of a saved {query.Family?.ToString() ?? "unclassified"} query (W-06/relational-spill, W-07)"));
        }
        RenderedSql sql = QueryDefinitionCompiler.RenderSql(query);
        return sql.Text is { } text
            ? SelectRoute.Open(this, text, type, options, name: query.Name, queryEntry: query.Entry)
            : CallResult.Fail(Failure.NotModelled("NotModelled.QuerySqlShape", $"the SQL of '{query.Name}': {sql.NotModelled}"));
    }

    private static bool IsDirectSelectOrCrosstabSql(ReadOnlySpan<char> trimmed)
    {
        // evidence/r-def-expr-sql/sql-text-framing-forms call 287: ((SELECT 1 AS v FROM One)) opens directly as SELECT SQL.
        // Only ASCII SQL whitespace is skipped inside leading '('; multi-paren stripping applies to SELECT only (TRANSFORM stays <= 1 '(').
        ReadOnlySpan<char> head = trimmed;
        int parens = 0;
        while (head.Length > 0 && head[0] == '(')
        {
            parens++;
            head = head[1..];
            while (head.Length > 0 && head[0] is ' ' or '\t' or '\r' or '\n' or '\v' or '\f')
            {
                head = head[1..];
            }
        }
        if (head.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || (parens <= 1 && head.StartsWith("TRANSFORM", StringComparison.OrdinalIgnoreCase))
            // evidence/r-sql-1/union-binding (#56): "TABLE L UNION SELECT rid, 'r' FROM R"
            || (trimmed.StartsWith("TABLE", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 5 && char.IsWhiteSpace(trimmed[5])))
        {
            return true;
        }
        if (trimmed.StartsWith("PARAMETERS", StringComparison.OrdinalIgnoreCase))
        {
            int semi = trimmed.IndexOf(';');
            if (semi >= 0)
            {
                ReadOnlySpan<char> body = trimmed[(semi + 1)..].TrimStart();
                return body.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                    || body.StartsWith("(SELECT", StringComparison.OrdinalIgnoreCase)
                    || body.StartsWith("TRANSFORM", StringComparison.OrdinalIgnoreCase)
                    || body.StartsWith("(TRANSFORM", StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    internal static bool TryExtractOdbcDsn(string connect, out string dsn)
    {
        dsn = "";
        if (!connect.StartsWith("ODBC;", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        foreach (string part in connect.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Trim().Equals("DSN", StringComparison.OrdinalIgnoreCase))
            {
                dsn = part[(eq + 1)..].Trim();
                return dsn.Length > 0;
            }
        }
        return false;
    }

    /// <summary>
    /// Keyset bookmark base for a newly opened or requeried table dynaset or snapshot (R-CURSOR-1 CUR-ID), per
    /// <c>r-q6-bookmarks</c> and <c>r-q24-bookmarks</c>:
    /// <list type="bullet">
    /// <item>Table-opened dynaset (2): always 0x0200 regardless of open neighbours (r-q24-bookmarks/q4-dyn-beside-snap-0300,
    /// r-q24-bookmarks/q4-dyn-beside-forwardonly, r-q24-bookmarks/q4-dyn-beside-select-dynaset,
    /// r-q24-bookmarks/q4-dyn-beside-select-snapshot, r-q24-bookmarks/r2-q4-dyn-beside-big-snapshot,
    /// r-cursor-1/id-bookmark-shape, r-fix-cursor-dao/id-bookmark-assign-fresh, r-cursor-1b/clone-bookmark-sharing,
    /// r-q6-bookmarks/snapshot-base-neighbours).</item>
    /// <item>1- or 2-column all-LONG (including COUNTER, indexed or unindexed) table snapshot (4): always 0x0200 beside any
    /// neighbour (r-q24-bookmarks/q2-snap-long1-beside-moved-dynaset, r-q24-bookmarks/q2-snap-long2-beside-dynaset,
    /// r-q24-bookmarks/r2-q2-snap-long1-beside-fo-query-snapw, r-q24-bookmarks/r2-q2-snap-long2-beside-fo-query-snapw,
    /// r-q24-bookmarks/q3-schema-idx-long1-nonunique, r-q24-bookmarks/q3-schema-idx-long1-pk,
    /// r-q24-bookmarks/q3-schema-idx-long2-pk, r-q24-bookmarks/r2-q3-1col-counter,
    /// r-q24-bookmarks/r2-q3-2col-counter-long, r-q6-bookmarks/first-snapshot-columns-longs-1,
    /// r-q6-bookmarks/first-snapshot-columns-longs-2, r-q6-bookmarks/snapshot-base-neighbours), while still occupying a
    /// temp-page slot (r-q24-bookmarks/r2-q1-snap-w-beside-l1-neighbours).</item>
    /// <item>Every other table snapshot (4) over a recorded schema: <c>0x0300 + 0x0300 * slot</c> from the per-engine
    /// temp-page allocator occupied by open table-opened dynaset and snapshot families (r-q24-bookmarks/q1-snap-w-alone,
    /// r-q24-bookmarks/q1a-snap-w-beside-dynaset-unmoved, r-q24-bookmarks/q1b-snap-w-beside-2-dynasets,
    /// r-q24-bookmarks/q1c-snap-w-beside-snapshot, r-q24-bookmarks/r2-q1-gap-reuse,
    /// r-q24-bookmarks/r2-q1-requery-partial-close, r-cursor-1/life-requery 0x0600 -&gt; 0x0300,
    /// r-cursor-1b/clone-bookmark-sharing 0x0900; schemas in r-q6-bookmarks rounds 2-5,
    /// r-q24-bookmarks/q3-schema-1col-bit, r-q24-bookmarks/q3-schema-1col-short, r-q24-bookmarks/q3-schema-1col-single,
    /// r-q24-bookmarks/q3-schema-2col-long-ole, r-q24-bookmarks/r2-q3-1col-binary4, r-q24-bookmarks/r2-q3-2col-short-short,
    /// r-q24-bookmarks/r2-q3-idx-text-pk).</item>
    /// </list>
    /// Unprobed column types (DECIMAL, VARBINARY, ExtendedDateTime) refuse with <c>NotModelled.SnapshotBookmarkBaseSchema</c>;
    /// a fully populated ACCDB multi-page dynaset (2 + ceil(N / 453) temp pages) or inline 0x0300-class snapshot
    /// (2 + dataPages temp pages) shifts the first data page cleanly
    /// (r-q24-bookmarks/r2-q1-snap-t-beside-big-dynaset 0x0a00, r-q24-bookmarks/r2-q1-snap-t-beside-big-snapshot 0x4200),
    /// while a partially populated, MDB, or otherwise unrecorded multi-page neighbour refuses with
    /// <c>NotModelled.SnapshotBookmarkBaseWithMultiPageNeighbour</c>.
    /// </summary>
    internal uint? ResolveKeysetBookmarkBase(
        int recordsetType,
        TableDefinition table,
        uint tempStartPage,
        bool hasMultiPageNeighbour,
        bool hasUnrecordedMultiPageNeighbour,
        out (string Name, string Detail)? refusal)
    {
        if (recordsetType == 2 || IsLong1Or2Snapshot(table))
        {
            refusal = null;
            return KeysetBookmark.FirstBase;
        }
        if (!IsRecordedSnapshotSchema(table))
        {
            refusal = ("NotModelled.SnapshotBookmarkBaseSchema",
                "Bookmark on a snapshot whose table has a DECIMAL, VARBINARY or other unrecorded column type (not probed in r-q6-bookmarks or r-q24-bookmarks)");
            return null;
        }
        if (hasUnrecordedMultiPageNeighbour || (hasMultiPageNeighbour && !Profile.IsAce))
        {
            refusal = ("NotModelled.SnapshotBookmarkBaseWithMultiPageNeighbour",
                "Bookmark on a snapshot opened while an open dynaset or snapshot neighbour has an unrecorded multi-page temp-page span (partially populated, MDB, LVAL, or interleaved)");
            return null;
        }
        refusal = null;
        return KeysetBookmark.SnapshotBaseForFirstDataPage(tempStartPage + 2);
    }

    /// <summary>True for a 1- or 2-column table where every column is native LONG (including COUNTER, indexed or unindexed).</summary>
    internal static bool IsLong1Or2Snapshot(TableDefinition table) =>
        table.Columns.Count is 1 or 2 && table.Columns.All(static c => c.TypeCode == NativeTypes.Long);

    /// <summary>
    /// True when every column type of <paramref name="table"/> was probed in r-q6-bookmarks or r-q24-bookmarks
    /// (excludes DECIMAL / NativeTypes.Numeric, VARBINARY / non-fixed NativeTypes.Binary, and ExtendedDateTime).
    /// </summary>
    internal static bool IsRecordedSnapshotSchema(TableDefinition table) =>
        table.Columns.Count > 0 && table.Columns.All(static c => c.TypeCode switch
        {
            NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long
                or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double or NativeTypes.DateTime
                or NativeTypes.Text or NativeTypes.Ole or NativeTypes.Memo or NativeTypes.Guid => true,
            NativeTypes.Binary => c.IsFixed,
            _ => false,
        });

    /// <summary>
    /// Conservative upper-bound check that <paramref name="rowCount"/> materialized rows of a 0x0300-class snapshot
    /// definitely fit within its first 4096-byte temp page (row 0 always fits: first-snapshot-created-600 call 611,
    /// r2-q1-snap-t-beside-big-snapshot call 6; small tables like W/T/F fit; Big 2048 rows spills across 61 pages).
    /// </summary>
    internal static bool FitsOnSingleSnapshotTempPage(TableDefinition table, long rowCount)
    {
        if (rowCount <= 1)
        {
            return true;
        }
        if (rowCount > 255)
        {
            return false;
        }
        long perRowBytes = 16 + table.Columns.Count * 2L;
        foreach (ColumnDescriptor c in table.Columns)
        {
            perRowBytes += c.TypeCode switch
            {
                NativeTypes.Boolean or NativeTypes.Byte => 1,
                NativeTypes.Integer => 2,
                NativeTypes.Long or NativeTypes.Single => 4,
                NativeTypes.Currency or NativeTypes.Double or NativeTypes.DateTime => 8,
                NativeTypes.Guid => 16,
                NativeTypes.Memo or NativeTypes.Ole => 128,
                NativeTypes.Binary or NativeTypes.Text => Math.Max((long)c.Length, 4),
                _ => 256,
            };
        }
        return rowCount * perRowBytes <= 3000;
    }

    /// <summary>A new SELECT query or identity recordset of this Database: kept until it closes, returned with the caller's reference.</summary>
    public CallResult Adopt<T>(T recordset) where T : DaoObject, IDatabaseRecordset
    {
        if (!TryAcquireExternalTableLocksForRecordset(recordset, out CallResult lockFailure))
        {
            recordset.Release();
            return lockFailure;
        }
        _recordsets.Add(recordset);
        CallResult result = Object(recordset);
        recordset.Release();
        return result;
    }

    /// <summary>
    /// Execute(Query, Options) (W-07/actions, W-07/native-metadata-write; II-11 §§22-28): an Options value that does not
    /// convert is 3421 (r-dao-1-err-1/err-bind-types); a SELECT is 3065 (r-err-1b/sql-execute-select); the name of a saved
    /// query runs that query (<see cref="ActionRoute.ExecuteSaved"/>); any other text goes to the SQL layer's action and
    /// DDL executor (<see cref="ActionExecutor"/>), whose ACE errors come from DAO.Database. RecordsAffected is set from the
    /// outcome, 0 on a failure (SQL-ACT-FAIL); a success leaves DBEngine.Errors as it was (STR-SCHEMA: the old 3211 still
    /// reads after a successful ALTER; ERR-PARTIAL and r-q18-statements: a no-flag statement that skipped rows raises nothing).
    /// </summary>
    private CallResult Execute(nint query, nint optionsArg)
    {
        if (Args.Int32(optionsArg, omitted: 0) is not { } options)
        {
            // r-dao-1-err-1/err-bind-types; r-wire/opt-execute calls 10-11: non-numeric BSTR or VT_NULL Options
            // fails DAO 3421 from DAO.Database without IErrorInfo and leaves RecordsAffected unchanged.
            return Args.TypeOf(optionsArg) is Foundation.VarType.Bstr or Foundation.VarType.Null
                ? Fail(3421, DaoErrors.ConversionError)
                : CallResult.Fail(Failure.NotImplemented("Execute with an Options argument that is not numeric"));
        }
        if (optionsArg != 0 && Args.TypeOf(optionsArg) == Foundation.VarType.Bool && options == -1)
        {
            // r-wire/opt-execute calls 18-19: VT_BOOL -1 Options fails DAO 3001 ("Invalid argument.") from DAO.Database
            // without IErrorInfo and leaves RecordsAffected unchanged.
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        // evidence/r-def-expr-sql/str-sql-text-edge-bytes (#180, #185): odd-byte zero-extended + NUL-truncated SQL BSTR.
        string sql = Args.SqlText(query) ?? "";
        if (SelectRoute.IsSelect(sql))
        {
            if (PendingDeferredTableDefRefusal("NotModelled.ExecuteWithPendingDeferredTableDef", "Database.Execute") is { } deferredRefusal)
            {
                return deferredRefusal;
            }
            // A SELECT with a PARAMETERS clause: no record shows whether Execute answers 3061 (no values) or 3065 first
            // (DAO-QUERY records only a saved QueryDef's Execute).
            return sql.AsSpan().TrimStart().StartsWith("PARAMETERS", StringComparison.OrdinalIgnoreCase)
                ? CallResult.Fail(Failure.NotModelled("NotModelled.ExecuteParameterSelect", "Database.Execute of a SELECT with a PARAMETERS clause: 3061 or 3065 is not recorded"))
                : Affected(Fail(3065, SelectRoute.CannotExecuteSelect));
        }
        if (FindSavedQueryForDispatch(sql) is { } saved)
        {
            return ActionRoute.ExecuteSaved(this, this, saved, options, null, ref _recordsAffected);
        }
        return ActionRoute.Execute(this, this, sql, options, null, ActionErrorSource.Database, ref _recordsAffected);
    }

    /// <summary>A failure of Execute before the SQL layer ran: RecordsAffected reads 0 after it without clearing last DML (SQL-ACT-FAIL).</summary>
    private CallResult Affected(CallResult failed)
    {
        _recordsAffected.Fail();
        _ddlRecordsAffectedOverride = null;
        return failed;
    }

    /// <summary>
    /// A SchemaWriter over this Database's cache, catalog, extent, and active transaction overlay (when any overlay
    /// exists, including DML preceding the first DDL), the one route of TableDefs.Append and SQL DDL
    /// (W-07/native-metadata-write). Null with the reason when the session cannot write.
    /// </summary>
    public SchemaWriter? OpenSchemaWriter(out string? failure) =>
        _workspace.Transactions.OverlayOf(Cache) is { } overlay
            ? _session.OpenSchemaWriter(out failure, overlay, Catalog, OverlayExtentPages)
            : _session.OpenSchemaWriter(out failure);

    /// <summary>
    /// A SQL DDL statement's catalog change was published (<see cref="DatabaseSql.OnSchemaPublished"/>). Inside an
    /// explicit transaction, invalidates this Database's overlay catalog cache without mutating the shared committed
    /// catalog; outside a transaction, reloads the shared catalog.
    /// </summary>
    public void SqlSchemaPublished(ulong extentPages)
    {
        CatalogSnapshot before = Catalog;
        if (_workspace.Transactions.Depth > 0)
        {
            ClearSameWorkspaceOverlaySchemaCaches();
            InvalidateChangedIndexDistinctCounts(before, Catalog);
            return;
        }
        CatalogSnapshot sharedBefore = _session.Catalog;
        _session.SqlSchemaPublished(extentPages, IsTableHeld, () => OnSharedCatalogReloaded(sharedBefore));
        InvalidateChangedIndexDistinctCounts(sharedBefore, Catalog);
    }

    /// <summary>The reason a statement cannot run against this Database's current catalog, or null.</summary>
    public string? SchemaFailure => _session.SchemaFailure;

    /// <summary>
    /// Whether DDL statement <paramref name="sql"/> may run beside the open recordsets: an existing table it changes,
    /// drops, or references in a FOREIGN KEY constraint that an open recordset holds in a way no record decides (a
    /// snapshot of the table itself or a forward-only recordset, <see cref="TableHold"/>) refuses it by name; so does
    /// an MSysRelationships that cannot be read (the binder's 3281 and 3383 read it). A statement that does not parse
    /// is left to the executor, which answers it.
    /// </summary>
    public Failure? DdlRefusal(string sql) => DdlRefusal(DdlParser.Parse(sql, out _));

    /// <summary>Single-parse overload of <see cref="DdlRefusal(string)"/> reusing a parser-owned <see cref="DdlParseResult"/> (Wave 23A).</summary>
    public Failure? DdlRefusal(DdlParseResult parsed) => DdlRefusal(parsed.Statement);

    /// <summary>Single-parse overload of <see cref="DdlRefusal(string)"/> reusing an already parsed <see cref="DdlStatement"/> (Wave 23A).</summary>
    public Failure? DdlRefusal(DdlStatement? statement)
    {
        foreach (string table in DdlTargets(statement))
        {
            switch (SharedHold(table))
            {
                case TableHold.TableSnapshot:
                    return Failure.NotModelled("NotModelled.DdlBesideTableSnapshot", $"DDL on '{table}' while a snapshot opened on the table is open: whether it locks the table (3211) is not recorded");
                case TableHold.ForwardOnly:
                    return Failure.NotModelled("NotModelled.DdlBesideForwardOnly", $"DDL on '{table}' while a forward-only recordset of it is open: whether it locks the table (3211) is not recorded");
            }
        }
        return Relationships(out string? failure) is null ? Failure.NotImplemented("DDL when " + failure) : null;
    }

    internal static IEnumerable<string> DdlTargets(DdlStatement? statement)
    {
        switch (statement)
        {
            case CreateTableStatement create:
                foreach (DdlColumnDef col in create.Columns)
                {
                    foreach (DdlColumnConstraint cc in col.Constraints)
                    {
                        if (cc.Kind == DdlConstraintKind.ForeignKey && cc.RefTable is { } refTable)
                        {
                            yield return refTable;
                        }
                    }
                }
                foreach (DdlTableConstraint tc in create.TableConstraints)
                {
                    if (tc.Kind == DdlConstraintKind.ForeignKey && tc.RefTable is { } refTable)
                    {
                        yield return refTable;
                    }
                }
                break;
            case DropTableStatement drop:
                foreach (string table in drop.TableNames)
                {
                    yield return table;
                }
                break;
            case CreateIndexStatement index:
                yield return index.TableName;
                break;
            case DropIndexStatement index:
                yield return index.TableName;
                break;
            case AlterTableStatement alter:
                yield return alter.TableName;
                switch (alter.Action)
                {
                    case AddConstraintAlterAction { Constraint: { Kind: DdlConstraintKind.ForeignKey, RefTable: { } refTable } }:
                        yield return refTable;
                        break;
                    case AddColumnsAlterAction addCols:
                        foreach (DdlColumnDef col in addCols.Columns)
                        {
                            foreach (DdlColumnConstraint cc in col.Constraints)
                            {
                                if (cc.Kind == DdlConstraintKind.ForeignKey && cc.RefTable is { } colRefTable)
                                {
                                    yield return colRefTable;
                                }
                            }
                        }
                        break;
                }
                break;
        }
    }

    /// <summary>A catalog table's decoded TableDef, read through the cache (null with the reason when it cannot be read).</summary>
    public TableDefinition? Definition(CatalogEntry entry, out string? failure)
    {
        if (HasActiveOverlaySchema)
        {
            return DefinitionFromSource(entry, new PageSource(Cache, _workspace.Transactions.OverlayOf(Cache)), out failure);
        }
        using PrivateOverlay? pendingOverlay = BuildPendingDeferredReadOverlay();
        return pendingOverlay is not null
            ? DefinitionFromSource(entry, new PageSource(Cache, pendingOverlay), out failure)
            : _session.Definition(entry, out failure);
    }

    private TableDefinition? DefinitionFromSource(CatalogEntry entry, PageSource source, out string? failure) =>
        ComDatabaseSession.DecodeTableDefinition(source, Format, entry, () => Blob(entry, out _), out failure);

    /// <summary>
    /// TableDefs: the local tables of the catalog, system tables included, in name order as ACE lists them
    /// (r-cat-1b/tabledef-members-ddl: MSysACEs … MSysRelationships, T, U, W). One collection object per Database.
    /// </summary>
    private CallResult TableDefsCollection()
    {
        if (_tableDefs is null)
        {
            (IReadOnlyList<string> names, Func<DefinitionCollection, int, DaoObject> make, string? memberFailure) = TableDefsMembership();
            if (memberFailure is not null)
            {
                return memberFailure.StartsWith("NotModelled.SortOrder:", StringComparison.Ordinal)
                    ? CallResult.Fail(Failure.NotModelled("NotModelled.SortOrder", memberFailure["NotModelled.SortOrder:".Length..].TrimStart()))
                    : CallResult.Fail(Failure.NotImplemented(memberFailure));
            }
            // r-cat-1/names #150: TableDefs.Item("Te\u0301") (NFD) fails 3265 while TableDef.Fields.Item("Cafe\u0301") composes NFC.
            _tableDefs = new DefinitionCollection(DaoTypes.TableDefs, "DAO.TableDefs", this, names, make, holdsDatabase: false, normalizeComposed: false)
            {
                Appender = static (c, arg) => c.Database.AppendTableDef(c, arg),
                Deleter = static (c, arg) => c.Database.DeleteTableDef(c, arg),
                Membership = TableDefsMembership,
                BeforeRefresh = static c => c.Database.RefreshIfPageTimeoutExpired(),
                PreserveHeldByName = true, // r-q-cursor-dao/index-distinctcount-dml call 20: Refresh preserves held TableDef COM identity
                AppendNewOnRelist = true, // r-q2-cursor-dao/enum-refresh-during-walk: Refresh appends newly created tables at the end
                Refreshed = static (c, held) => c.Database.TableDefsRefreshed(held),
                ClosedSource = "DAO.Database", // 3420 after Close from the owner (r-dao-1-err-1/life-database-workspace-close)
                ObjectIndexFailure = (3421, DaoErrors.ConversionError), // r-dao-1-err-1/coll-tabledefs-index-variants
                NameEndsAtNul = true, // r-dao-1-err-1/coll-name-variants
            };
        }
        return Object(_tableDefs);
    }

    /// <summary>
    /// <c>TableDefs.Delete(Name)</c>: when <paramref name="arg"/> names no member in the collection's current
    /// (possibly stale) snapshot, ACE fails 3265 from <c>DAO.TableDefs</c> without an <c>IErrorInfo</c>
    /// (<c>r-dao-1-err-1/coll-mutation-refresh</c> calls 17, 19: <c>tdfs.Delete("M1")</c> before <c>Refresh()</c>).
    /// Deleting an existing user table drops it via <see cref="SchemaWriter.DropTable"/>, relists <see cref="DefinitionCollection"/>,
    /// and invalidates any held <see cref="TableDefObject"/> for that table immediately (<c>r-fix-cursor-dao/deleted-tabledef-held-calls</c> calls 15, 49–74).
    /// </summary>
    private CallResult DeleteTableDef(DefinitionCollection tableDefs, nint arg)
    {
        if (Args.Text(arg) is not { } name)
        {
            return CallResult.Fail(Failure.NotImplemented("DAO.TableDefs.Delete with a non-string Name"));
        }
        if (!tableDefs.ContainsName(name))
        {
            return tableDefs.Fail(3265, DaoErrors.ItemNotFound);
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("DAO.TableDefs.Delete on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("DAO.TableDefs.Delete");
        }
        CatalogEntry? entry = Catalog.LocalTables(Format).FirstOrDefault(e => (e.Flags & HiddenFromTableDefs) == 0 && NamesEqual(e.Name, name));
        if (entry is null)
        {
            if (Catalog.TablesContainer is int container
                && Catalog.Entries.FirstOrDefault(e => e.ParentId == container && e.Type is 4 or 6 && (e.Flags & HiddenFromTableDefs) == 0 && NamesEqual(e.Name, name)) is { } linkedEntry)
            {
                if (linkedEntry.Type != 6)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.LinkedTableDefDelete", $"DAO.TableDefs.Delete('{name}') on an ODBC linked table (type {linkedEntry.Type}) is not modelled"));
                }
                entry = linkedEntry;
            }
            else
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.TableDefsDeleteLocallyDropped", $"DAO.TableDefs.Delete('{name}') after the table was already dropped via SQL before Refresh (not recorded)"));
            }
        }
        if ((entry.Flags & TableDefObject.SystemObjectFlag) != 0)
        {
            return CallResult.Fail(Failure.NotImplemented("DAO.TableDefs.Delete on a system table (not recorded)"));
        }
        TableHold hold = SharedHold(entry.Name);
        if (hold != TableHold.None)
        {
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 125, 135, 145, 280):
            // on a shared open at depth 0 for a local table outside relationships, holding table-type (1), dynaset (2),
            // or SELECT snapshot (4) on ACCDB—or table-type (1) on Jet 4 MDB—fails DAO TableDefs.Delete with 3211 from DAO.TableDefs.
            bool holdRecorded = Profile.IsAce
                ? hold == TableHold.Locked
                : Profile.Format == FileFormat.Jet4 && HasTableTypeHold(entry.Name);
            if (holdRecorded
                && !Exclusive
                && entry.Type == 1
                && _workspace.Transactions.Depth == 0
                && Relationships(out _) is { } rels
                && !rels.Any(r => NamesEqual(r.Table, entry.Name) || NamesEqual(r.ForeignTable, entry.Name)))
            {
                return tableDefs.Fail(3211, DaoErrors.TableInUse(entry.Name));
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.TableDefsDeleteInUse", $"DAO.TableDefs.Delete('{entry.Name}') while the table is held open by a Recordset (not recorded)"));
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth == 0)
        {
            if (FlushPendingDeferredTableDefForExecute() is { } deferredFlush)
            {
                return deferredFlush;
            }
        }
        else if (PendingDeferredTableDefRefusal("NotModelled.DeleteTableDefWithPendingDeferredTableDef", "TableDefs.Delete") is { } deferredRefusal)
        {
            return deferredRefusal;
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDefs.Delete: " + writerFailure));
        }
        SchemaOutcome outcome = writer.DropTable(workspace, new DropTableRequest(entry.Name, SchemaRoute.Dao));
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3281 => tableDefs.Fail(3281, DaoErrors.CannotDeleteIndexInUse),
                _ => CallResult.Fail(Failure.NotImplemented("TableDefs.Delete: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (workspace.Depth == 0 && outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            tableDefs.Relist(appendNew: true);
        }
        else if (workspace.Depth > 0 && accepted.Accepted)
        {
            ClearSameWorkspaceOverlaySchemaCaches();
            tableDefs.Relist(appendNew: true);
        }
        if (accepted.Error is { } error)
        {
            return EditPublication.Published(error);
        }
        if (accepted.Open != MutationOpen.None)
        {
            return EditPublication.Open(accepted.Open, accepted.Detail);
        }
        _sessionTableDefRowCounts?.Remove(entry.Id);
        _sessionIndexDistinctCounts?.Remove(entry.Id);
        _sessionTableDefFields?.Remove(entry.Id);
        _unrefreshedAppendedComplexFields?.Remove(entry.Id);
        _linkedSessionConnects?.Remove(entry.Id);
        foreach (TableDefObject held in _heldTableDefs.ToArray())
        {
            if (held.Entry.Id == entry.Id)
            {
                held.InvalidateDropped();
            }
        }
        return CallResult.Nothing;
    }

    /// <summary>
    /// The TableDefs members of the current catalog. ACE does not list the tables whose catalog flags carry 0x00030000
    /// (the MSysComplexType_* tables, flags 0x80030000 in r-cat-1b/tabledef-members-ddl; observed in that file only).
    /// </summary>
    /// <summary>
    /// Stable O(N log N) sort by database collation name order (CAT-03 / CAT-13; W-01/perf Wave 9). Pre-extracts item
    /// names once and propagates the first <c>TryCompare</c> refusal cleanly without throwing.
    /// </summary>
    private bool TrySortByNameOrder<T>(IReadOnlyList<T> items, Func<T, string> nameOf, out T[] sorted, out string? sortFailure)
    {
        if (Collation is not { } order)
        {
            sorted = [.. items.OrderBy(nameOf, StringComparer.OrdinalIgnoreCase)];
            sortFailure = null;
            return true;
        }
        int n = items.Count;
        T[] src = new T[n];
        string[] srcNames = new string[n];
        for (int i = 0; i < n; i++)
        {
            src[i] = items[i];
            srcNames[i] = nameOf(src[i]);
        }
        if (n <= 1)
        {
            sorted = src;
            sortFailure = null;
            return true;
        }
        T[] dst = new T[n];
        string[] dstNames = new string[n];
        for (int width = 1; width < n; width <<= 1)
        {
            for (int left = 0; left < n; left += width << 1)
            {
                int mid = Math.Min(left + width, n);
                int right = Math.Min(left + (width << 1), n);
                int i = left, j = mid, k = left;
                while (i < mid && j < right)
                {
                    if (!order.TryCompare(srcNames[i], srcNames[j], out int cmp))
                    {
                        sorted = [];
                        sortFailure = FindInsertionSortFailure(items, nameOf, order)
                            ?? $"NotModelled.SortOrder: Non-General collation {order.Order} cannot compare '{srcNames[i]}' and '{srcNames[j]}'";
                        return false;
                    }
                    if (cmp <= 0)
                    {
                        dst[k] = src[i];
                        dstNames[k] = srcNames[i];
                        i++;
                    }
                    else
                    {
                        dst[k] = src[j];
                        dstNames[k] = srcNames[j];
                        j++;
                    }
                    k++;
                }
                while (i < mid)
                {
                    dst[k] = src[i];
                    dstNames[k] = srcNames[i];
                    i++;
                    k++;
                }
                while (j < right)
                {
                    dst[k] = src[j];
                    dstNames[k] = srcNames[j];
                    j++;
                    k++;
                }
            }
            (src, dst) = (dst, src);
            (srcNames, dstNames) = (dstNames, srcNames);
        }
        sorted = src;
        sortFailure = null;
        return true;
    }

    private static string? FindInsertionSortFailure<T>(IReadOnlyList<T> items, Func<T, string> nameOf, CalcDb.Expressions.DatabaseCollation order)
    {
        string[] buffer = new string[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            buffer[i] = nameOf(items[i]);
        }
        for (int i = 1; i < buffer.Length; i++)
        {
            string keyName = buffer[i];
            int j = i - 1;
            while (j >= 0)
            {
                string otherName = buffer[j];
                if (!order.TryCompare(otherName, keyName, out int cmp))
                {
                    return $"NotModelled.SortOrder: Non-General collation {order.Order} cannot compare '{otherName}' and '{keyName}'";
                }
                if (cmp <= 0)
                {
                    break;
                }
                buffer[j + 1] = buffer[j];
                j--;
            }
            buffer[j + 1] = keyName;
        }
        return null;
    }

    private (IReadOnlyList<string> Names, Func<DefinitionCollection, int, DaoObject> Make, string? Failure) TableDefsMembership()
    {
        // r-cat-1/names 143[6..8]: TableDefs enumerates in the database sort order ("Tä" < "Tbl" < "Té"), falling back to OrdinalIgnoreCase when Collation is absent.
        IEnumerable<CatalogEntry> raw = Catalog.TablesContainer is int container
            ? Catalog.Entries.Where(e => e.ParentId == container && (e.Type == Format.Catalog.LocalTableType || e.Type is 4 or 6))
            : Catalog.LocalTables(Format);
        CatalogEntry[] filtered = [.. raw.Where(e => (e.Flags & HiddenFromTableDefs) == 0 && !CatalogObjectClassifier.IsHiddenComplexTableEntry(e))];
        if (!TrySortByNameOrder(filtered, static e => e.Name, out CatalogEntry[] tables, out string? sortFailure))
        {
            return ([], static (_, _) => throw new InvalidOperationException(), sortFailure);
        }
        return ([.. tables.Select(t => t.Name)], (c, i) =>
        {
            CatalogEntry entry = tables[i];
            CatalogEntry? live = null;
            if (Catalog.TablesContainer is int liveContainer)
            {
                IReadOnlyList<CatalogEntry> byId = Catalog.ById(entry.Id).Entries;
                for (int bi = 0; bi < byId.Count; bi++)
                {
                    CatalogEntry candidate = byId[bi];
                    if (candidate.ParentId == liveContainer
                        && (candidate.Type == Format.Catalog.LocalTableType || candidate.Type is 4 or 6)
                        && NamesEqual(candidate.Name, entry.Name))
                    {
                        live = candidate;
                        break;
                    }
                }
            }
            return new TableDefObject(c, live ?? entry);
        }, null);
    }

    /// <summary>
    /// CreateTableDef(Name, Attributes, SourceTableName, Connect): a draft TableDef (r-dao-1-err-1/draft-tabledef-field:
    /// omitted/empty name reads ""; Null is 3421; &gt;64 chars is 3001; explicit dbAttachedTable at CreateTableDef is 3001
    /// in f814d88706.a1 call 36).
    /// </summary>
    private CallResult CreateTableDef(nint name, nint attributes, nint sourceTableName, nint connect)
    {
        string? text = name == 0 || TypedCall.IsMissing(Args.Cell(name))
            ? ""
            : Args.TypeOf(name) == CalcDb.Foundation.VarType.Null
                ? null
                : Args.Text(name);
        if (text is null)
        {
            return Fail(3421, DaoErrors.ConversionError);
        }
        if (text.Length > 64)
        {
            // r-dao-1-err-1/err-invalid-names call 54: 65-char name fails 3001 at CreateTableDef (shorter invalid names fail 3125 at Append).
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        int attr = 0;
        if (attributes != 0 && !TypedCall.IsMissing(Args.Cell(attributes)))
        {
            if (Args.TypeOf(attributes) is CalcDb.Foundation.VarType.Empty or CalcDb.Foundation.VarType.Null)
            {
                // r-wire/opt-createtabledef calls 16, 22: VT_EMPTY or VT_NULL Attributes fails DAO 3001 ("Invalid argument.")
                // from DAO.Database without IErrorInfo.
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            if (Args.Int32(attributes, null) is not int parsedAttr)
            {
                return CallResult.Fail(Failure.NotImplemented("CreateTableDef with non-numeric Attributes"));
            }
            if (parsedAttr != 0 && parsedAttr != TableDefObject.AttachExclusiveFlag)
            {
                // f814d88706.a1 call 36: passing dbAttachedTable (1073741824) explicitly to CreateTableDef fails 3001 without IErrorInfo.
                // evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb (316ee3e8e7.a1 calls 17, 40)
                // and evidence/r-def-cat-txn/link-xproc-attach-exclusive-source (1280b0fb68.a1 call 4): dbAttachExclusive (65536 = 0x00010000) is admitted.
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            attr = parsedAttr;
        }
        string srcName = "";
        if (sourceTableName != 0 && !TypedCall.IsMissing(Args.Cell(sourceTableName)))
        {
            if (Args.TypeOf(sourceTableName) == CalcDb.Foundation.VarType.Null)
            {
                return Fail(3421, DaoErrors.ConversionError);
            }
            srcName = Args.Text(sourceTableName) ?? "";
        }
        string conn = "";
        if (connect != 0 && !TypedCall.IsMissing(Args.Cell(connect)))
        {
            if (Args.TypeOf(connect) == CalcDb.Foundation.VarType.Null)
            {
                return Fail(3421, DaoErrors.ConversionError);
            }
            conn = Args.Text(connect) ?? "";
        }
        var draft = new NewTableDefObject(this, text, attr, srcName, conn);
        CallResult result = Object(draft);
        draft.Release();
        return result;
    }

    internal ComDatabaseSession? AcquireLinkedSession(string databasePath, out LinkedTargetError error, out string? failure, out string fullPath, string? password = null, bool exclusive = false) =>
        AcquireLinkedSession(databasePath, out error, out failure, out fullPath, out _, password, allowUnambiguousStoredFallback: true, exclusive: exclusive);

    internal ComDatabaseSession? AcquireLinkedSession(
        string databasePath,
        out LinkedTargetError error,
        out string? failure,
        out string fullPath,
        out bool invalidPassword,
        string? password,
        bool allowUnambiguousStoredFallback,
        bool exclusive = false)
    {
        failure = null;
        invalidPassword = false;
        try
        {
            fullPath = Path.GetFullPath(databasePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            fullPath = databasePath;
            error = LinkedTargetError.FileNotFound;
            failure = $"linked database path '{databasePath}' is invalid";
            return null;
        }
        if (password is null && allowUnambiguousStoredFallback)
        {
            password = FindUnambiguousStoredLinkedPassword(fullPath);
        }
        if (string.Equals(fullPath, Name, StringComparison.OrdinalIgnoreCase))
        {
            if (exclusive && !_session.Exclusive)
            {
                error = LinkedTargetError.AttachExclusiveUnsupported;
                failure = $"dbAttachExclusive self-link on non-exclusive host '{fullPath}' is not recorded";
                return null;
            }
            error = LinkedTargetError.None;
            return _session;
        }
        if (_linkedSessions.TryGetValue(fullPath, out (PooledFileSession Pooled, bool IsOwnWriter) held) && !held.Pooled.Session.Closed)
        {
            if (exclusive && !held.Pooled.Session.Exclusive)
            {
                error = LinkedTargetError.AttachExclusiveUnsupported;
                failure = $"dbAttachExclusive upgrade of already-opened shared linked target '{fullPath}' is not recorded";
                return null;
            }
            if (!VerifyPooledSessionPassword(held.Pooled.Session, password))
            {
                invalidPassword = true;
                error = LinkedTargetError.ReadFailure;
                failure = $"linked database '{fullPath}' could not be authenticated";
                return null;
            }
            error = LinkedTargetError.None;
            return held.Pooled.Session;
        }
        if (FileSessionPool.Find(fullPath, Engine.Binding.Identity) is { } existingPooled)
        {
            ComDatabaseSession joinedSession = existingPooled.Session;
            if (exclusive && !joinedSession.Exclusive)
            {
                error = LinkedTargetError.AttachExclusiveUnsupported;
                failure = $"dbAttachExclusive linked target '{fullPath}' already opened shared in-process is not recorded";
                return null;
            }
            if (!VerifyPooledSessionPassword(joinedSession, password))
            {
                invalidPassword = true;
                error = LinkedTargetError.ReadFailure;
                failure = $"linked database '{fullPath}' could not be authenticated";
                return null;
            }
            InProcessRefusal admit = existingPooled.Admit(new FileBinding(exclusive, ReadOnly, _workspace.UserName), joinedSession.Profile.Format == FileFormat.Jet4);
            if (admit != InProcessRefusal.None)
            {
                error = admit == InProcessRefusal.FileInUse ? LinkedTargetError.FileInUse : LinkedTargetError.ReadFailure;
                failure = admit == InProcessRefusal.FileInUse
                    ? DaoErrors.FileAlreadyInUse(fullPath)
                    : $"linked database '{fullPath}' is opened in an incompatible mode in this process";
                return null;
            }
            if (!ReadOnly && joinedSession.ReadOnly)
            {
                if (joinedSession.LargeFileState == LargeFileState.UnsealedOversizedRecovery)
                {
                    // Astra C1: never upgrade an unsealed oversized read-only linked target session to shared read-write.
                    error = LinkedTargetError.ReadFailure;
                    failure = $"Cannot open unsealed oversized linked database '{fullPath}' ({joinedSession.PageCount} pages > {LargeFileMode.StandardMaxPages} without Page 0 0x80 seal; Astra C1 UnsealedOversizedRecovery) for shared read-write access.";
                    return null;
                }
                OpenResult upgrade = joinedSession.TryOpenFileSharedReadWriteCandidate(out WindowsFile? candidate);
                if (!upgrade.Succeeded)
                {
                    error = upgrade.SharingViolation ? LinkedTargetError.FileInUse : LinkedTargetError.ReadFailure;
                    failure = upgrade.SharingViolation
                        ? DaoErrors.FileAlreadyInUse(fullPath)
                        : $"linked database '{fullPath}' could not be upgraded to read/write (Win32 {upgrade.NativeError})";
                    return null;
                }
                LockFile? writerSlot = null;
                if (!joinedSession.Exclusive)
                {
                    writerSlot = LockFile.Join(fullPath, Environment.MachineName, _workspace.UserName, out int? lockError);
                    if (writerSlot is null)
                    {
                        candidate?.Dispose();
                        error = LinkedTargetError.ReadFailure;
                        failure = $"linked database '{fullPath}' lock file could not be joined (Win32 {lockError})";
                        return null;
                    }
                }
                if (!joinedSession.CommitFileSharedReadWriteUpgrade(candidate))
                {
                    writerSlot?.Dispose();
                    error = LinkedTargetError.ReadFailure;
                    failure = $"linked database '{fullPath}' could not commit read/write handle upgrade";
                    return null;
                }
                joinedSession.AdmitWriter(writerSlot);
            }
            bool isOwnWriter = !ReadOnly;
            FileSessionPool.AddHolder(existingPooled, isOwnWriter);
            existingPooled.AttachCoordinator(_workspace.Transactions);
            joinedSession.FileCoordinator?.RegisterLocker(_workspace.Transactions.Locker, EngineKind.Dao, _workspace.UserName, joinedSession);
            _linkedSessions[fullPath] = (existingPooled, isOwnWriter);
            error = LinkedTargetError.None;
            return joinedSession;
        }
        if (!File.Exists(fullPath))
        {
            error = LinkedTargetError.FileNotFound;
            failure = $"linked database '{fullPath}' was not found";
            return null;
        }
        // evidence/r-q50-jk44-ddl-vis/vis-dao-ado-admit-accdb, vis-dao-ado-admit-mdb (calls 166, 170),
        // evidence/r-def-cat-txn/link-xproc-attach-exclusive-source (1280b0fb68.a1): do not attach onto a linked target held
        // incompatibly by another in-process engine/binding (DAO exclusive=True or ADO Mode=12).
        if (FileSessionPool.FindCoordinator(fullPath) is { } existingCoord
            && existingCoord.HasExclusiveConflict(EngineKind.Dao, exclusive: exclusive, readOnly: ReadOnly, out _, out _, out _, out _))
        {
            error = LinkedTargetError.FileInUse;
            failure = DaoErrors.FileAlreadyInUse(fullPath);
            return null;
        }
        Admission admission = (exclusive, ReadOnly) switch
        {
            (true, false) => Admission.Exclusive,
            (true, true) => Admission.ReaderOnly,
            (false, false) => Admission.SharedReadWrite,
            (false, true) => Admission.SharedReadOnly,
        };
        if (SessionFile.Open(fullPath, admission, out OpenResult opened) is not { } file)
        {
            error = opened.PathNotFound ? LinkedTargetError.FileNotFound : LinkedTargetError.ReadFailure;
            failure = $"linked database '{fullPath}' could not be opened (Win32 {opened.NativeError})";
            return null;
        }
        byte[] header = new byte[4096];
        if (file.GetExtent() < (ulong)header.Length || file.ReadAt(0, header).Status != TransferStatus.Complete)
        {
            file.Dispose();
            error = LinkedTargetError.UnrecognizedFormat;
            failure = $"linked database '{fullPath}' is shorter than one page or unreadable";
            return null;
        }
        ProfileRefusal refusal = ProfileSelector.Select(header, out FileProfile? profile);
        if (profile is null)
        {
            file.Dispose();
            error = LinkedTargetError.UnrecognizedFormat;
            failure = $"linked database '{fullPath}' has an unrecorded file profile ({refusal})";
            return null;
        }
        FormatDescriptor format = profile.Descriptor;
        if (!DatabaseProtection.TryAuthenticate(header, password, out _, out IFormatPageCipher cipher, out _, format))
        {
            file.Dispose();
            invalidPassword = true;
            error = LinkedTargetError.ReadFailure;
            failure = $"linked database '{fullPath}' could not be authenticated";
            return null;
        }
        ulong extentPages = file.GetExtent() / (ulong)format.PageSize;
        if (extentPages > LargeFileMode.LargeFileMaxPages)
        {
            file.Dispose();
            error = LinkedTargetError.ReadFailure;
            failure = $"linked database '{fullPath}' ({extentPages} pages) exceeds the 64 GiB RowLocator ceiling";
            return null;
        }
        if (!profile.IsLargeFileSealed && extentPages > LargeFileMode.StandardMaxPages && !ReadOnly && (!exclusive || !profile.IsAce))
        {
            // Astra C1: never admit an unsealed oversized linked target for ordinary shared read-write access.
            file.Dispose();
            error = LinkedTargetError.ReadFailure;
            failure = $"Cannot open unsealed oversized linked database '{fullPath}' ({extentPages} pages > {LargeFileMode.StandardMaxPages} without Page 0 0x80 seal; Astra C1 UnsealedOversizedRecovery) for {(profile.IsAce ? "shared read-write" : "write")} access.";
            return null;
        }
        // BUG-PEER-LOCK-ADMISSION (W-11/W-12): join companion .laccdb/.ldb BEFORE catalog bootstrap so peers
        // see this shared linked target open throughout bootstrap, and release the slot if bootstrap fails.
        LockFile? lockFile = null;
        if (!exclusive)
        {
            lockFile = LockFile.Join(fullPath, Environment.MachineName, _workspace.UserName, out int? lfErr);
            if (lockFile is null)
            {
                file.Dispose();
                error = LinkedTargetError.ReadFailure;
                failure = $"linked database '{fullPath}' lock file could not be joined (Win32 {lfErr})";
                return null;
            }
        }
        InProcessFileCoordinator coordinator = FileSessionPool.GetOrCreateCoordinator(fullPath);
        ulong pages = extentPages;
        ulong initialExtentLimit = profile.IsAce && (profile.IsLargeFileSealed || pages > LargeFileMode.StandardMaxPages)
            ? LargeFileMode.LargeFileMaxExtentBytes
            : LargeFileMode.StandardMaxExtentBytes;
        bool kept = false;
        EncryptedDatabaseFile? encryptedFile = null;
        ComDatabaseSession? createdSession = null;
        try
        {
            PageCache cache = file.CreateCache(
                format.PageSize,
                Engine.CacheFrames,
                coordinator.Locks,
                cipher,
                out encryptedFile,
                extentPolicy: new FileExtentPolicy(initialExtentLimit));
            CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pages, out CatalogFailure? catFail, readProperties: true);
            if (catalog is null)
            {
                error = LinkedTargetError.ReadFailure;
                failure = $"linked database '{fullPath}' catalog unreadable: {catFail}";
                return null;
            }
            bool ownWriter = !ReadOnly;
            string targetPath = fullPath;
            createdSession = new ComDatabaseSession(
                file,
                lockFile,
                cache,
                profile,
                DatabaseHeader.Decode(header, format),
                pages,
                catalog,
                ReadOnly,
                "Database",
                (ctx, ent, tbl) =>
                {
                    Engine.Changes.Register(ctx.Semantics, targetPath);
                    if (ctx.Counter is { } counter && createdSession is not null)
                    {
                        Engine.Changes.Register(targetPath, ent.Name, counter, tbl.AutoNumber, createdSession.Cache, tbl.FirstPage);
                    }
                },
                exclusive: exclusive,
                encryptedFile: encryptedFile);
            // Atomic conflict check + registration under coordinator._gate
            // (evidence/r-q50-jk44-ddl-vis/vis-dao-ado-admit-accdb, vis-dao-ado-admit-mdb, evidence/r-def-cat-txn/link-xproc-attach-exclusive-source).
            if (!createdSession.TryAttachFileCoordinator(coordinator, EngineKind.Dao, out _, out _, out _, out _))
            {
                error = LinkedTargetError.FileInUse;
                failure = DaoErrors.FileAlreadyInUse(fullPath);
                return null;
            }
            createdSession.ConfigureDatabaseLockMode(preferRowLevel: false);
            coordinator.RegisterLocker(_workspace.Transactions.Locker, EngineKind.Dao, _workspace.UserName, createdSession);
            PooledFileSession pooled = FileSessionPool.Register(fullPath, Engine.Binding.Identity, createdSession, new FileBinding(exclusive, ReadOnly, _workspace.UserName));
            pooled.AttachCoordinator(_workspace.Transactions);
            _linkedSessions[fullPath] = (pooled, ownWriter);
            kept = true;
            error = LinkedTargetError.None;
            return createdSession;
        }
        finally
        {
            if (!kept)
            {
                if (createdSession is not null)
                {
                    createdSession.DisposeAll();
                }
                else
                {
                    lockFile?.Dispose();
                    encryptedFile?.Dispose();
                    file.Dispose();
                }
                FileSessionPool.ReleaseCoordinatorIfEmpty(coordinator);
            }
        }
    }

    private CallResult OpenLinkedTableRecordset(CatalogEntry linkedEntry, int? type, int options, int? lockEdit)
    {
        if (PendingDeferredTableDefRefusal("NotModelled.OpenRecordsetWithPendingDeferredTableDef", "OpenRecordset") is { } deferredRefusal)
        {
            return deferredRefusal;
        }
        if (type is not (2 or 4 or 8))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.LinkedTableOpenRecordsetType",
                $"OpenRecordset on linked table '{linkedEntry.Name}' with Type={type?.ToString() ?? "(omitted)"} (only dynaset 2, snapshot 4, forward-only 8 are supported)"));
        }
        int recordsetType = type.Value;
        if (lockEdit == 4 && recordsetType != 2)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.OpenRecordsetLockEditReadOnlyType",
                $"OpenRecordset type {recordsetType} with LockEdit 4 (dbReadOnly) (only dynaset type 2 is recorded)"));
        }
        switch (RecordsetOptions.Admit(recordsetType, options, readOnlyDatabase: ReadOnly))
        {
            case OptionAdmission.InvalidArgument:
                return Fail(3001, DaoErrors.InvalidArgument);
            case OptionAdmission.NotModelled:
                return CallResult.Fail(Failure.NotImplemented($"OpenRecordset type {recordsetType} with Options {options} (RecordsetOptions)"));
        }
        if (DenyReadTable(linkedEntry.Name) is { } denyReadTable)
        {
            return Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(denyReadTable));
        }
        if (string.IsNullOrWhiteSpace(linkedEntry.Database) || string.IsNullOrWhiteSpace(linkedEntry.ForeignName))
        {
            return CallResult.Fail(Failure.NotImplemented($"OpenRecordset on linked table '{linkedEntry.Name}' without target metadata"));
        }
        string? linkPwd = ExtractPasswordFromConnect(linkedEntry.Connect ?? SessionLinkedConnect(linkedEntry.Id));
        bool attachExclusive = TableDefObject.HasCatalogAttachExclusive(linkedEntry);
        ComDatabaseSession? targetSession = AcquireLinkedSession(
            linkedEntry.Database,
            out LinkedTargetError err,
            out string? openFail,
            out string fullPath,
            out bool invalidPassword,
            linkPwd,
            allowUnambiguousStoredFallback: false,
            exclusive: attachExclusive);
        if (targetSession is null)
        {
            if (invalidPassword)
            {
                return Fail(3031, "Not a valid password.");
            }
            if (err == LinkedTargetError.LockedExclusively
                || (err == LinkedTargetError.ReadFailure && openFail is not null && openFail.Contains("(Win32 32)", StringComparison.Ordinal)))
            {
                return Fail(3045, DaoErrors.FileAlreadyInUse(fullPath));
            }
            return err switch
            {
                LinkedTargetError.UnrecognizedFormat => Fail(3343, $"Unrecognized database format '{fullPath}'."),
                LinkedTargetError.FileNotFound => Fail(3024, DaoErrors.FileNotFound(fullPath)),
                LinkedTargetError.AttachExclusiveUnsupported => CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AttachExclusiveLinkedTable",
                    openFail ?? $"dbAttachExclusive linked table '{linkedEntry.Name}' open is not recorded")),
                LinkedTargetError.FileInUse => CallResult.Fail(Failure.NotModelled(
                    "NotModelled.LinkedTargetExclusiveConflict",
                    $"OpenRecordset on linked table '{linkedEntry.Name}' while target '{fullPath}' is held incompatibly in-process is not recorded")),
                _ => CallResult.Fail(Failure.NotImplemented("OpenRecordset of linked table: " + openFail)),
            };
        }
        targetSession.RefreshConflictInvalidatedPages();
        CatalogEntry? targetEntry = targetSession.Catalog.LocalTables(targetSession.Format)
            .FirstOrDefault(e => string.Equals(e.Name, linkedEntry.ForeignName, StringComparison.OrdinalIgnoreCase));
        if (targetEntry is null)
        {
            return Fail(3078, SqlMessages.NoInputTable(linkedEntry.ForeignName));
        }
        if (targetSession.Definition(targetEntry, out string? viewFailure) is not { } table)
        {
            return CallResult.Fail(Failure.NotImplemented("OpenRecordset when linked TableDef cannot be read: " + viewFailure));
        }
        PageSource source = new(targetSession.Cache, _workspace.Transactions);
        uint? tempStartPage = null;
        uint? bookmarkBase = null;
        (string Name, string Detail)? bookmarkBaseRefusal = null;
        if (recordsetType is 2 or 4)
        {
            tempStartPage = Engine.PeekFreeTempStartPage(excludingFamilyRoot: null, out bool hasMultiPageNeighbour, out bool hasUnrecordedMultiPageNeighbour);
            bookmarkBase = ResolveKeysetBookmarkBase(recordsetType, table, tempStartPage.Value, hasMultiPageNeighbour, hasUnrecordedMultiPageNeighbour, out bookmarkBaseRefusal);
        }
        ulong cursorExtent = PageAllocator.ExtentOf(targetSession.Cache, targetSession.PageCount, _workspace.Transactions.OverlayOf(targetSession.Cache));
        DatabaseCollation? targetCollation = DatabaseCollation.For(targetSession.Header.SortOrder);
        IComparer<string>? databaseOrder = targetCollation is not null
            ? Comparer<string>.Create((a, b) => targetCollation.Compare(a, b))
            : null;
        IRecordCursor? cursor = PopulationCursor.Open(source, targetSession.Format, table, cursorExtent, forwardOnly: recordsetType == 8, out TraversalFailure? traversal,
            bookmarkBase: bookmarkBase,
            snapshot: recordsetType == 4,
            appendOnly: recordsetType == 2 && RecordsetOptions.IsAppendOnly(options),
            databaseOrder: databaseOrder);
        if (cursor is null)
        {
            return MapTraversalFailure(traversal, "OpenRecordset when the linked table cannot be traversed: ");
        }
        if (recordsetType == 4)
        {
            _workspace.Transactions.EndLazyBurst(targetSession.Cache);
        }
        var recordset = new RecordsetObject(this, targetEntry, cursor, recordsetType, options, lockEdit != 3, tempStartPage, bookmarkBaseRefusal, readOnlyByLockEdit: lockEdit == 4,
            linkedTargetSession: targetSession, linkedTargetPath: fullPath, linkedTableName: linkedEntry.Name);
        if (tempStartPage is uint claimedStart)
        {
            Engine.OccupyTempPages(claimedStart, recordset);
        }
        _recordsets.Add(recordset);
        CallResult result = Object(recordset);
        recordset.Release();
        return result;
    }

    private static CallResult MapTraversalFailure(TraversalFailure? traversal, string fallbackPrefix)
    {
        if (traversal?.Predicate is { } predicate && predicate.StartsWith("NotModelled.DynasetOrder", StringComparison.Ordinal))
        {
            int colon = predicate.IndexOf(':');
            string name = colon > 0 ? predicate[..colon] : predicate;
            string detail = colon > 0 ? predicate[(colon + 1)..].TrimStart() : predicate;
            return CallResult.Fail(Failure.NotModelled(name, detail));
        }
        return CallResult.Fail(Failure.NotImplemented(fallbackPrefix + traversal?.Predicate));
    }

    internal (TableDefinition? Definition, PropertyBlob? Blob, LinkedTargetError Error, string? Failure, string FullPath) InspectLinkedTable(string databasePath, string sourceTableName, string? connect = null)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(databasePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, null, LinkedTargetError.FileNotFound, $"linked database path '{databasePath}' is invalid", databasePath);
        }
        if (string.Equals(fullPath, Name, StringComparison.OrdinalIgnoreCase))
        {
            CatalogEntry? local = Catalog.LocalTables(Format).FirstOrDefault(e => string.Equals(e.Name, sourceTableName, StringComparison.OrdinalIgnoreCase));
            return local is null
                ? (null, null, LinkedTargetError.ObjectNotFound, $"target table '{sourceTableName}' not found", fullPath)
                : (Definition(local, out string? defFail), Blob(local, out _), LinkedTargetError.None, defFail, fullPath);
        }
        string? password = ExtractPasswordFromConnect(connect);
        if (FileSessionPool.Find(fullPath, Engine.Binding.Identity) is { } pooled && !pooled.Session.Closed)
        {
            ComDatabaseSession s = pooled.Session;
            if (!VerifyPooledSessionPassword(s, password))
            {
                return (null, null, LinkedTargetError.ReadFailure, $"linked database '{fullPath}' could not be authenticated", fullPath);
            }
            CatalogEntry? ent = s.Catalog.LocalTables(s.Format).FirstOrDefault(e => string.Equals(e.Name, sourceTableName, StringComparison.OrdinalIgnoreCase));
            return ent is null
                ? (null, null, LinkedTargetError.ObjectNotFound, $"target table '{sourceTableName}' not found", fullPath)
                : (s.Definition(ent, out string? defFail), s.Blob(ent, out _), LinkedTargetError.None, defFail, fullPath);
        }
        if (!TryInspectLinkedTargetFile(fullPath, password, sourceTableName, Engine.CacheFrames, out _, out TableDefinition? def, out PropertyBlob? blob, out _, out LinkedTargetError err, out _, out string? openFail))
        {
            return (null, null, err, openFail ?? $"Could not open linked database '{fullPath}'", fullPath);
        }
        return (def, blob, LinkedTargetError.None, null, fullPath);
    }

    private static bool VerifyPooledSessionPassword(ComDatabaseSession session, string? password)
    {
        using PagePin? page0 = session.Cache.Pin(0).Pin;
        if (page0 is null)
        {
            return false;
        }
        return DatabaseProtection.TryAuthenticate(page0.Bytes, password, out _, out _, out _, session.Format);
    }

    private string? FindUnambiguousStoredLinkedPassword(string fullPath)
    {
        if (Catalog.TablesContainer is not int container)
        {
            return null;
        }
        string? agreed = null;
        bool sawMatch = false;
        foreach (CatalogEntry e in Catalog.Entries)
        {
            if (e.ParentId != container || e.Type != 6 || string.IsNullOrWhiteSpace(e.Database))
            {
                continue;
            }
            string candidatePath;
            try
            {
                candidatePath = Path.GetFullPath(e.Database);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (!string.Equals(candidatePath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string? pwd = ExtractPasswordFromConnect(e.Connect);
            if (!sawMatch)
            {
                agreed = pwd;
                sawMatch = true;
            }
            else if (!string.Equals(agreed, pwd, StringComparison.Ordinal))
            {
                // Never borrow one link's saved password for another link targeting the same file without that password.
                return null;
            }
        }
        return agreed;
    }

    internal static string? ExtractPasswordFromConnect(string? connect)
    {
        if (string.IsNullOrWhiteSpace(connect))
        {
            return null;
        }
        foreach (string segment in connect.Split(';'))
        {
            int eq = segment.IndexOf('=');
            if (eq > 0 && segment.AsSpan(0, eq).Trim().Equals("PWD", StringComparison.OrdinalIgnoreCase))
            {
                return segment[(eq + 1)..];
            }
        }
        return null;
    }

    private bool TryInspectLinkedTarget(
        string fullPath,
        string? password,
        string sourceTableName,
        bool needDefinition,
        out CatalogEntry? entry,
        out TableDefinition? definition,
        out PropertyBlob? blob,
        out bool targetIsAce,
        out LinkedTargetError error,
        out bool invalidPassword,
        out string? detail)
    {
        if (string.Equals(fullPath, Name, StringComparison.OrdinalIgnoreCase))
        {
            entry = null;
            definition = null;
            blob = null;
            targetIsAce = Profile.IsAce;
            error = LinkedTargetError.None;
            invalidPassword = false;
            detail = null;
            if (!VerifyPooledSessionPassword(_session, password))
            {
                invalidPassword = true;
                error = LinkedTargetError.ReadFailure;
                detail = $"linked database '{fullPath}' could not be authenticated";
                return false;
            }
            entry = Catalog.LocalTables(Format).FirstOrDefault(e =>
                string.Equals(e.Name, sourceTableName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                error = LinkedTargetError.ObjectNotFound;
                detail = $"target table '{sourceTableName}' not found";
                return false;
            }
            if (needDefinition)
            {
                definition = Definition(entry, out detail);
                if (definition is null)
                {
                    error = LinkedTargetError.ReadFailure;
                    return false;
                }
                blob = Blob(entry, out _);
            }
            return true;
        }
        if (FileSessionPool.Find(fullPath, Engine.Binding.Identity) is { } pooled && !pooled.Session.Closed)
        {
            ComDatabaseSession s = pooled.Session;
            entry = null;
            definition = null;
            blob = null;
            targetIsAce = s.Profile.IsAce;
            error = LinkedTargetError.None;
            invalidPassword = false;
            detail = null;
            if (!VerifyPooledSessionPassword(s, password))
            {
                invalidPassword = true;
                error = LinkedTargetError.ReadFailure;
                detail = $"linked database '{fullPath}' could not be authenticated";
                return false;
            }
            if (pooled.Admit(new FileBinding(false, ReadOnly, _workspace.UserName), s.Profile.Format == FileFormat.Jet4) == InProcessRefusal.FileInUse)
            {
                error = LinkedTargetError.FileInUse;
                detail = DaoErrors.FileAlreadyInUse(fullPath);
                return false;
            }
            entry = s.Catalog.LocalTables(s.Format).FirstOrDefault(e =>
                string.Equals(e.Name, sourceTableName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                error = LinkedTargetError.ObjectNotFound;
                detail = $"target table '{sourceTableName}' not found";
                return false;
            }
            if (needDefinition)
            {
                definition = s.Definition(entry, out detail);
                if (definition is null)
                {
                    error = LinkedTargetError.ReadFailure;
                    return false;
                }
                blob = s.Blob(entry, out _);
            }
            return true;
        }
        return TryInspectLinkedTargetFile(
            fullPath,
            password,
            sourceTableName,
            Engine.CacheFrames,
            out entry,
            out definition,
            out blob,
            out targetIsAce,
            out error,
            out invalidPassword,
            out detail);
    }

    private static bool TryInspectLinkedTargetFile(
        string fullPath,
        string? password,
        string sourceTableName,
        int cacheFrames,
        out CatalogEntry? entry,
        out TableDefinition? definition,
        out PropertyBlob? blob,
        out bool targetIsAce,
        out LinkedTargetError error,
        out bool invalidPassword,
        out string? detail)
    {
        entry = null;
        definition = null;
        blob = null;
        targetIsAce = false;
        error = LinkedTargetError.None;
        invalidPassword = false;
        detail = null;

        if (!File.Exists(fullPath))
        {
            error = LinkedTargetError.FileNotFound;
            detail = $"Could not find file '{fullPath}'.";
            return false;
        }
        // evidence/r-q50-jk44-ddl-vis/vis-dao-ado-admit-accdb, vis-dao-ado-admit-mdb,
        // evidence/r-def-cat-txn/link-xproc-attach-exclusive-source: do not inspect a linked target held exclusively
        // by another in-process engine/binding (DAO exclusive=True or ADO Mode=12).
        if (FileSessionPool.FindCoordinator(fullPath) is { } existingCoord
            && existingCoord.HasExclusiveConflict(EngineKind.Dao, exclusive: false, readOnly: true, out _, out _, out _, out _))
        {
            error = LinkedTargetError.FileInUse;
            detail = DaoErrors.FileAlreadyInUse(fullPath);
            return false;
        }
        if (SessionFile.Open(fullPath, Admission.SharedReadOnly, out OpenResult opened) is not { } file)
        {
            error = opened.PathNotFound ? LinkedTargetError.FileNotFound : LinkedTargetError.ReadFailure;
            detail = $"cannot open linked database '{fullPath}' for reading (Win32 {opened.NativeError})";
            return false;
        }
        using (file)
        {
            byte[] headerBytes = new byte[4096];
            if (file.GetExtent() < (ulong)headerBytes.Length || file.ReadAt(0, headerBytes).Status != TransferStatus.Complete)
            {
                error = LinkedTargetError.UnrecognizedFormat;
                detail = $"linked database '{fullPath}' is shorter than one page or unreadable";
                return false;
            }
            ProfileRefusal refusal = ProfileSelector.Select(headerBytes, out FileProfile? profile);
            if (profile is null)
            {
                error = LinkedTargetError.UnrecognizedFormat;
                detail = $"linked database '{fullPath}' has an unrecorded file profile ({refusal})";
                return false;
            }
            FormatDescriptor format = profile.Descriptor;
            targetIsAce = DatabaseHeader.IsAccdb(headerBytes, format);
            if (!DatabaseProtection.TryAuthenticate(headerBytes, password, out DatabaseProtectionInfo? info, out IFormatPageCipher cipher, out string? authFail, format))
            {
                if (info is not null && info.Kind != DatabaseProtectionKind.UnsupportedProvider)
                {
                    invalidPassword = true;
                }
                error = LinkedTargetError.ReadFailure;
                detail = authFail ?? $"linked database '{fullPath}' could not be authenticated";
                return false;
            }
            ulong pageCount = file.GetExtent() / (ulong)format.PageSize;
            if (pageCount > LargeFileMode.LargeFileMaxPages)
            {
                error = LinkedTargetError.ReadFailure;
                detail = $"linked database '{fullPath}' ({pageCount} pages) exceeds the 64 GiB RowLocator ceiling";
                return false;
            }
            ulong roExtentLimit = profile.IsAce && (profile.IsLargeFileSealed || pageCount > LargeFileMode.StandardMaxPages)
                ? LargeFileMode.LargeFileMaxExtentBytes
                : LargeFileMode.StandardMaxExtentBytes;
            PageCache cache = file.CreateCache(
                format.PageSize,
                cacheFrames,
                null,
                cipher,
                out EncryptedDatabaseFile encFile,
                extentPolicy: new FileExtentPolicy(roExtentLimit));
            using (encFile)
            {
                CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pageCount, out CatalogFailure? catFail, readProperties: true);
                if (catalog is null)
                {
                    error = LinkedTargetError.ReadFailure;
                    detail = $"linked database '{fullPath}' catalog cannot be read ({catFail})";
                    return false;
                }
                entry = catalog.LocalTables(format).FirstOrDefault(e =>
                    string.Equals(e.Name, sourceTableName, StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    error = LinkedTargetError.ObjectNotFound;
                    detail = $"target table '{sourceTableName}' not found";
                    return false;
                }
                TableDefSegmentView? view = TableDefSegmentView.Open(
                    (uint)entry.Id,
                    p =>
                    {
                        using PagePin? pin = cache.Pin(p).Pin;
                        return pin is null ? null : (ReadOnlyMemory<byte>?)pin.Bytes.ToArray();
                    },
                    format,
                    64,
                    out string? tdefFail);
                if (view is null)
                {
                    error = LinkedTargetError.ReadFailure;
                    detail = tdefFail;
                    return false;
                }
                TableDefinition? raw = TableDefDecoder.Decode(view, (uint)entry.Id, format, out tdefFail);
                if (raw is null)
                {
                    error = LinkedTargetError.ReadFailure;
                    detail = tdefFail;
                    return false;
                }
                blob = entry.Properties is { Length: > 0 } cachedProps ? PropertyBlob.Read(cachedProps, out _) : null;
                definition = raw.Columns.Any(c => ScalarCodecs.IsCalculated(c, format.Payload))
                    ? ScalarCodecs.BindCalculatedResults(raw, blob, format.Payload)
                    : raw;
                return true;
            }
        }
    }

    internal CallResult RefreshLinkedTable(TableDefObject tableDef, string connectText)
    {
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.RefreshLink on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDef.RefreshLink");
        }
        if (tableDef.DroppedByPeer)
        {
            return CallResult.Fail(Failure.Dao(3078, "DAO.TableDef", SqlMessages.NoInputTable(tableDef.Name)));
        }
        if (TableDefObject.HasCatalogAttachExclusive(tableDef.Entry))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.LinkedTableDefRefreshAttachExclusive",
                "TableDef.RefreshLink on a dbAttachExclusive linked table is not recorded"));
        }
        if (!TryParseLinkedConnect(connectText, out string rawPath, out string? password))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.LinkedTableDefConnect", $"TableDef.RefreshLink Connect '{connectText}' without ';DATABASE=' prefix is not recorded"));
        }
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return CallResult.Fail(Failure.Dao(3024, "DAO.TableDef", DaoErrors.FileNotFound(rawPath)));
        }
        if (_linkedSessions.TryGetValue(fullPath, out (PooledFileSession Pooled, bool _) heldLinked)
            && !heldLinked.Pooled.Session.Closed
            && heldLinked.Pooled.Session.RefreshExternallyModifiedPages(filterPages: null))
        {
            heldLinked.Pooled.Session.ReloadCatalogFromCache(static _ => false);
        }
        string sourceTable = tableDef.Entry.ForeignName ?? "";
        if (!TryInspectLinkedTarget(fullPath, password, sourceTable, needDefinition: true, out _, out TableDefinition? targetDef, out PropertyBlob? targetBlob, out _, out LinkedTargetError err, out bool invalidPassword, out string? openFail))
        {
            if (invalidPassword)
            {
                // r-enc-link/link-credentials calls 12, 28: wrong or missing password on RefreshLink fails DAO 3031 from DAO.TableDef.
                return CallResult.Fail(Failure.Dao(3031, "DAO.TableDef", "Not a valid password."));
            }
            return err switch
            {
                LinkedTargetError.FileNotFound => CallResult.Fail(Failure.Dao(3024, "DAO.TableDef", DaoErrors.FileNotFound(fullPath))),
                LinkedTargetError.UnrecognizedFormat => CallResult.Fail(Failure.Dao(3343, "DAO.TableDef", $"Unrecognized database format '{fullPath}'.")),
                LinkedTargetError.ObjectNotFound => CallResult.Fail(Failure.Dao(3011, "DAO.TableDef", DaoErrors.ObjectNotFound(sourceTable))),
                LinkedTargetError.FileInUse => CallResult.Fail(Failure.NotModelled(
                    "NotModelled.LinkedTargetExclusiveConflict",
                    $"TableDef.RefreshLink on linked table '{tableDef.Name}' while target '{fullPath}' is held exclusively in-process is not recorded")),
                _ => CallResult.Fail(Failure.NotImplemented("RefreshLink target: " + openFail)),
            };
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.LinkedTableDefRefreshInTxn", "TableDef.RefreshLink inside BeginTrans is not recorded"));
        }
        if (workspace.PeekDeferredCloseEdits(Cache).Any(e => e.Delta is WholePage or DataPageReplaceRowDelta))
        {
            return EditPublication.Open(MutationOpen.Publication, "TableDef.RefreshLink while deferred Close edits are pending is not recorded");
        }
        if (FlushPendingDeferredTableDefForExecute() is { } flushErr)
        {
            return flushErr;
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("RefreshLink: " + writerFailure));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        bool savePwd = TableDefObject.HasCatalogAttachSavePwd(tableDef.Entry) && password is not null;
        string? storedConnect = savePwd ? $"MS Access;PWD={password};" : null;
        SchemaOutcome outcome = writer.RefreshLink(
            workspace,
            new RefreshLinkedTableRequest(tableDef.Name, fullPath, Connect: storedConnect, Route: SchemaRoute.Dao, SavePassword: savePwd),
            nowBits,
            nowBits);
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3219 => CallResult.Fail(Failure.Dao(3219, "DAO.TableDef", DaoErrors.InvalidOperation)),
                3265 => CallResult.Fail(Failure.Dao(3265, "DAO.TableDef", DaoErrors.ItemNotFound)),
                _ => CallResult.Fail(Failure.NotImplemented("RefreshLink: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            _tableDefs?.Relist();
        }
        if (accepted.Error is not null || accepted.Open != MutationOpen.None)
        {
            return accepted.Error is { } error ? EditPublication.Published(error)
                : EditPublication.Open(accepted.Open, accepted.Detail);
        }
        if (Catalog.TablesContainer is int container
            && Catalog.Entries.FirstOrDefault(e => e.ParentId == container && e.Type == 6 && NamesEqual(e.Name, tableDef.Name)) is { } refreshedEntry)
        {
            SetSessionLinkedConnect(refreshedEntry.Id, connectText);
            tableDef.OnLinkedRefreshed(refreshedEntry, connectText, targetDef, targetBlob);
        }
        _sql?.Forget();
        return CallResult.Nothing;
    }

    private static bool TryParseLinkedConnect(string connect, out string databasePath, out string? password)
    {
        databasePath = "";
        password = null;
        if (string.IsNullOrWhiteSpace(connect))
        {
            return false;
        }
        string[] parts = connect.Split(';');
        // Provider token before the first ';' must be empty or "MS Access" (ODBC/other providers stay refused).
        string provider = parts[0].Trim();
        if (provider.Length > 0 && !provider.Equals("MS Access", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        for (int i = 1; i < parts.Length; i++)
        {
            int eq = parts[i].IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }
            ReadOnlySpan<char> key = parts[i].AsSpan(0, eq).Trim();
            string val = parts[i][(eq + 1)..];
            if (key.Equals("DATABASE", StringComparison.OrdinalIgnoreCase))
            {
                databasePath = val.Trim();
            }
            else if (key.Equals("PWD", StringComparison.OrdinalIgnoreCase))
            {
                password = val;
            }
        }
        return databasePath.Length > 0;
    }

    private CallResult AppendLinkedTableDef(DefinitionCollection tableDefs, NewTableDefObject draft)
    {
        if (!SchemaWriter.IsValidName(draft.Name))
        {
            return tableDefs.Fail(3125, DaoErrors.InvalidName(draft.Name));
        }
        if (!TryParseLinkedConnect(draft.Connect, out string rawPath, out string? password))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.LinkedTableDefConnect", $"TableDefs.Append of linked table '{draft.Name}' Connect '{draft.Connect}' without ';DATABASE=' prefix is not recorded"));
        }
        bool attachExclusive = (draft.DraftAttributes & TableDefObject.AttachExclusiveFlag) != 0;
        if (attachExclusive && password is not null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.LinkedTableDefAttachExclusiveWithPassword",
                $"TableDefs.Append of dbAttachExclusive linked table '{draft.Name}' with a password Connect is not recorded"));
        }
        if (string.IsNullOrWhiteSpace(draft.SourceTableName))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.LinkedTableDefAppend", "TableDefs.Append with Connect requires non-empty SourceTableName"));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDefs.Append on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDefs.Append");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.LinkedTableDefAppendInTxn", "TableDefs.Append of a linked table inside BeginTrans is not recorded"));
        }
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return CallResult.Fail(Failure.Dao(3024, "DAO.TableDef", DaoErrors.FileNotFound(rawPath)));
        }
        if (!TryInspectLinkedTarget(fullPath, password, draft.SourceTableName, needDefinition: false, out CatalogEntry? targetEntry, out _, out _, out bool targetIsAce, out LinkedTargetError err, out bool invalidPassword, out string? openFail) || targetEntry is null)
        {
            if (invalidPassword)
            {
                return CallResult.Fail(Failure.Dao(3031, "DAO.TableDef", "Not a valid password."));
            }
            if (!Profile.IsAce && targetIsAce)
            {
                // r-def-cat-txn/link-mdb-host-accdb-source (e4fd09bc56.a1 calls 6-8):
                // Jet 4 MDB host cannot link an ACCDB source: fails 3845 (0x800A0F05) from DAO.TableDefs, HelpFile=null, HelpContext=-1, no IErrorInfo.
                return CallResult.Fail(new Failure(
                    FailureKind.Dao,
                    unchecked((int)0x800A0F05),
                    "DAO.TableDefs",
                    DaoErrors.LinkLaterVersionNotSupported,
                    HelpFile: null,
                    HelpContext: -1));
            }
            return err switch
            {
                // f814d88706.a1 call 47: missing target file fails 3024 from DAO.TableDef without IErrorInfo.
                LinkedTargetError.FileNotFound => CallResult.Fail(Failure.Dao(3024, "DAO.TableDef", DaoErrors.FileNotFound(fullPath))),
                // f814d88706.a1 call 44: missing source table fails 3011 from DAO.TableDefs without IErrorInfo.
                LinkedTargetError.ObjectNotFound => tableDefs.Fail(3011, DaoErrors.ObjectNotFound(draft.SourceTableName)),
                LinkedTargetError.FileInUse => CallResult.Fail(Failure.NotModelled(
                    "NotModelled.LinkedTargetExclusiveConflict",
                    $"TableDefs.Append of linked table '{draft.Name}' while target '{fullPath}' is held exclusively in-process is not recorded")),
                _ => CallResult.Fail(Failure.NotImplemented("TableDefs.Append linked target: " + openFail)),
            };
        }
        if (!Profile.IsAce && targetIsAce)
        {
            return CallResult.Fail(new Failure(
                FailureKind.Dao,
                unchecked((int)0x800A0F05),
                "DAO.TableDefs",
                DaoErrors.LinkLaterVersionNotSupported,
                HelpFile: null,
                HelpContext: -1));
        }
        if (FlushPendingDeferredTableDefForExecute() is { } flushErr)
        {
            return flushErr;
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDefs.Append: " + writerFailure));
        }
        ulong appendBits = SchemaWriter.DateBits(DateTime.Now);
        bool savePwd = (draft.DraftAttributes & TableDefObject.AttachSavePwdFlag) != 0 && password is not null;
        string? storedConnect = savePwd ? $"MS Access;PWD={password};" : null;
        SchemaOutcome outcome = writer.CreateLinkedTable(
            workspace,
            new CreateLinkedTableRequest(draft.Name, targetEntry.Name, fullPath, Connect: storedConnect, Route: SchemaRoute.Dao, SavePassword: savePwd, AttachExclusive: attachExclusive),
            appendBits,
            appendBits);
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3010 => tableDefs.Fail(3010, DaoErrors.TableExists(draft.Name)),
                3125 => tableDefs.Fail(3125, DaoErrors.InvalidName(draft.Name)),
                _ => CallResult.Fail(Failure.NotImplemented("TableDefs.Append linked: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            tableDefs.Relist(appendNew: true);
        }
        if (accepted.Error is not null || accepted.Open != MutationOpen.None)
        {
            return accepted.Error is { } error ? EditPublication.Published(error)
                : EditPublication.Open(accepted.Open, accepted.Detail);
        }
        if (Catalog.TablesContainer is int container
            && Catalog.Entries.FirstOrDefault(e => e.ParentId == container && e.Type == 6 && NamesEqual(e.Name, draft.Name)) is { } addedEntry)
        {
            SetSessionLinkedConnect(addedEntry.Id, draft.Connect);
            var attachedTable = new TableDefObject(tableDefs, addedEntry);
            attachedTable.SetSessionConnect(draft.Connect);
            tableDefs.RegisterHeld(addedEntry.Name, attachedTable);
            draft.Attach(attachedTable);
            attachedTable.Release();
        }
        draft.MarkAppended(appendBits);
        return CallResult.Nothing;
    }

    /// <summary>
    /// TableDefs.Append of a draft (W-07/native-metadata-write; R-CAT-1 CAT-X; r-q11-ddl-closure/append-dao): no fields
    /// is 3264 from DAO.TableDefs (r-dao-1-err-1/draft-tabledef-field); otherwise the draft is lowered to a typed
    /// CREATE TABLE on the DAO route and accepted by the Workspace's coordinator, which publishes it at once outside a
    /// level. The new table's dates are the draft's creation and the Append's clock readings. Inside a BeginTrans level
    /// the level's own catalog view (TXN-DDL) is not built yet, so Append there is named.
    /// </summary>
    public CallResult AppendTableDef(DefinitionCollection tableDefs, nint arg)
    {
        if (Args.ObjectOf<NewTableDefObject>(arg) is not { } draft)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDefs.Append of an argument that is not a CalcDb draft TableDef"));
        }
        if (draft.AttachedTableDef is not null)
        {
            if (tableDefs.ContainsName(draft.Name))
            {
                return tableDefs.Fail(3010, DaoErrors.TableExists(draft.Name));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.TableDefsReappendAttached",
                $"TableDefs.Append of an already-appended deleted TableDef '{draft.Name}' is not recorded"));
        }
        if (draft.Connect.Length > 0 || draft.SourceTableName.Length > 0)
        {
            return AppendLinkedTableDef(tableDefs, draft);
        }
        if (draft.DraftAttributes != 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.LocalTableDefDraftAttributes",
                $"TableDefs.Append of local table '{draft.Name}' with draft Attributes={draft.DraftAttributes} is not recorded"));
        }
        bool validName = SchemaWriter.IsValidName(draft.Name);
        if (draft.Fields.Members.Count == 0)
        {
            // No fields defined fails 3264 from DAO.TableDefs before name validity or duplicate-name checks (r-dao-1-err-1/draft-tabledef-field, r-q15-ddl-open/refusal-precedence).
            return tableDefs.Fail(3264, DaoErrors.NoFieldDefined);
        }
        if (draft.Fields.Members.FirstOrDefault(f => !SchemaWriter.IsValidName(f.Name)) is { } badField)
        {
            // A field named "" is 3125 from DAO.TableDef, naming the field (r-dao-1-err-1/draft-tabledef-field, call 45);
            // with an invalid table name as well, which is reported is not recorded.
            return validName ? CallResult.Fail(Failure.Dao(3125, "DAO.TableDef", DaoErrors.InvalidName(badField.Name)))
                : CallResult.Fail(Failure.NotImplemented("TableDefs.Append of a draft whose table and field names are both invalid (which ACE reports is not recorded)"));
        }
        if (ReadOnly)
        {
            // evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb (8d25b5407e.a1 calls 162, 330):
            // shared read-only OpenDatabase(path, False, True) alone at depth 0 on ACCDB and Jet 4 MDB fails
            // TableDefs.Append of a valid non-duplicate table name with 3027 from DAO.TableDefs.
            if (!Exclusive
                && !EverHadWriterPeer
                && validName
                && !tableDefs.ContainsName(draft.Name)
                && _workspace.Transactions.Depth == 0
                && !Engine.Sessions.Any(d => !ReferenceEquals(d, this) && !d.Closed && !d.ReadOnly && string.Equals(d.Name, Name, StringComparison.OrdinalIgnoreCase))
                && (Profile.IsAce || Profile.Format == FileFormat.Jet4))
            {
                return tableDefs.Fail(3027, DaoErrors.ReadOnly);
            }
            return CallResult.Fail(Failure.NotImplemented("TableDefs.Append on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDefs.Append");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 1)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDefs.Append inside nested BeginTrans (depth > 1) is not recorded (qualified.md R-TXN-1 4nfc Open)"));
        }
        IMutationRuleBinder? ruleBinder = null;
        if (draft.DraftValidationRule.Length > 0)
        {
            ruleBinder = _overlayRuleBinder ??= new ExpressionRuleBinder(CreateExpressionContext(ExpressionUse.Query));
        }
        else
        {
            foreach (NewFieldObject f in draft.Fields.Members)
            {
                if (f.PropertiesPut.ContainsKey("Expression")
                    || f.PropertiesPut.ContainsKey("DefaultValue")
                    || f.PropertiesPut.ContainsKey("ValidationRule"))
                {
                    ruleBinder = _overlayRuleBinder ??= new ExpressionRuleBinder(CreateExpressionContext(ExpressionUse.Query));
                    break;
                }
            }
        }
        if (draft.Request(out string? notWritten, out string? notModelledCode, ruleBinder) is not { } request)
        {
            return CallResult.Fail(notModelledCode is not null
                ? Failure.NotModelled(notModelledCode, notWritten!)
                : Failure.NotImplemented(notWritten!));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDefs.Append: " + writerFailure));
        }
        // r-q15-ddl-open/date-create-vs-append: both DateCreate and DateUpdate record the Append timestamp.
        ulong appendBits = SchemaWriter.DateBits(DateTime.Now);
        SchemaOutcome outcome = RunSchemaWithAutoSealRetry(workspace, writer, w => w.CreateTable(workspace, request, appendBits, appendBits), "TableDefs.Append", out CallResult? autoSealFail);
        if (autoSealFail is { } sealFail)
        {
            return sealFail;
        }
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 163, 176):
                // SHORT (Integer) draft field with =Date() / =Now() DefaultValue fails TableDefs.Append with DAO 6 (0x800A0006,
                // "Overflow") from DAO.Field, HelpFile=null, HelpContext=-1, no IErrorInfo.
                6 => CallResult.Fail(Failure.Dao(6, "DAO.Field", refused.Message ?? "Overflow")),
                3001 => CallResult.Fail(Failure.Dao(3001, "DAO.TableDef", DaoErrors.InvalidArgument)),
                3010 => tableDefs.Fail(3010, DaoErrors.TableExists(request.Name)),
                // Draft Text field Size > 255 fails 3017 from DAO.TableDef after allocating and freeing 0-col TDEF
                // (evidence/r-q49-dt2-draftprops/draft-props-errors-accdb & -mdb call 252).
                3017 => CallResult.Fail(Failure.Dao(3017, "DAO.TableDef", refused.Message ?? "The size of a field is too long.")),
                // Two AutoNumber fields fail 3090 from DAO.TableDef after allocating and freeing 1-col TDEF
                // (evidence/r-q49-dt2-draftprops/draft-props-errors-accdb & -mdb call 160).
                3090 => CallResult.Fail(Failure.Dao(3090, "DAO.TableDef", refused.Message ?? "Resultant table not allowed to have more than one AutoNumber field.")),
                // Invalid table names (including empty "") fail 3125 from DAO.TableDefs (r-cat-1/names, r-q15-ddl-open/empty-name-append).
                3125 => tableDefs.Fail(3125, DaoErrors.InvalidName(request.Name)),
                // Draft TableDefs.Append with a duplicate field fails 3191 from DAO.TableDef after writing and
                // dropping the first field (evidence/r-q28-schema-write-open/pair-dao-*).
                3191 => CallResult.Fail(Failure.Dao(3191, "DAO.TableDef", "Cannot define field more than once.")),
                // Syntax error in draft Field.ValidationRule or Field.DefaultValue fails 3320 from DAO.Field
                // after committing the column's Required=False and shrinking/dropping the TDEF
                // (evidence/r-q49-dt2-draftprops/draft-props-errors-accdb & -mdb calls 175, 223).
                3320 => CallResult.Fail(Failure.Dao(3320, "DAO.Field", refused.Message ?? "Syntax error (missing operator) in table-level validation expression.")),
                // Cross-column draft Field.ValidationRule fails 3783 from DAO.Field with no HelpFile/HelpContext (-1)
                // after committing the column's LvProp spill and shrinking/dropping TDEF + MSysObjects
                // (evidence/r-q49-dt2-draftprops/draft-props-errors-accdb & -mdb call 193).
                3783 => CallResult.Fail(Failure.Dao(3783, "DAO.Field", refused.Message ?? "Invalid SQL syntax - cannot use multiple columns in a column-level CHECK constraint.") with { HelpFile = null, HelpContext = -1 }),
                // Table-level ValidationRule referencing an unknown field fails 3799 from DAO.TableDef
                // after committing field properties and dropping the TDEF
                // (evidence/r-q49-dt2-draftprops/draft-props-errors-accdb & -mdb call 238).
                3799 => CallResult.Fail(Failure.Dao(3799, "DAO.TableDef", refused.Message!)),
                // Invalid or circular calculated column expression fails 3859 from DAO.TableDef with no HelpFile/HelpContext (-1)
                // (evidence/r-q59-ready-gate/calc-field-expression-accdb call 93, r-q-fmt-sort/calc-dependency-accdb call 23).
                3859 => CallResult.Fail(Failure.Dao(3859, "DAO.TableDef", refused.Message ?? "Invalid calculated column expression.") with { HelpFile = null, HelpContext = -1 }),
                // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 call 12):
                // CDec(12) in a calculated column fails TableDefs.Append with 3950 (0x800A0F6E) from DAO.TableDef,
                // HelpFile=null, HelpContext=-1.
                3950 => CallResult.Fail(Failure.Dao(3950, "DAO.TableDef", refused.Message ?? "Syntax error in expression.") with { HelpFile = null, HelpContext = -1 }),
                _ => CallResult.Fail(Failure.NotImplemented("TableDefs.Append: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (workspace.Depth == 0 && outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            tableDefs.Relist(appendNew: true);
        }
        else if (workspace.Depth > 0 && accepted.Accepted)
        {
            ClearSameWorkspaceOverlaySchemaCaches();
            tableDefs.Relist(appendNew: true);
        }
        if (accepted.Error is not null || accepted.Open != MutationOpen.None)
        {
            return accepted.Error is { } error ? EditPublication.Published(error)
                : EditPublication.Open(accepted.Open, accepted.Detail);
        }
        if (((workspace.Depth == 0 && outcome.PublishedAny) || (workspace.Depth > 0 && accepted.Accepted))
            && Catalog.LocalTables(Format).FirstOrDefault(e => NamesEqual(e.Name, request.Name)) is { } addedEntry)
        {
            // evidence/r-q49-dt2-draftprops/held-tabledefs-dao-mutations-accdb (546194ac37.a2 calls 78-130) &
            // evidence/r-q49-dt2-draftprops/held-tabledefs-dao-mutations-mdb (48a1866035.a2 calls 78-130): while a
            // client still holds the appended draft TableDef (td2), TableDefs.Item returns that exact COM wrapper
            // identity across Name rename and TableDefs.Refresh; once released (td1 call 21), OnFinalRelease
            // unregisters it and Item creates a fresh wrapper.
            var attachedTable = new TableDefObject(tableDefs, addedEntry);
            draft.Attach(attachedTable, tableDefs);
            tableDefs.RegisterHeld(addedEntry.Name, draft);
            attachedTable.Release();
        }
        draft.MarkAppended(appendBits);
        return CallResult.Nothing;
    }

    /// <summary>
    /// Attached <c>TableDef.Fields.Append</c> (W-07 / R-CAT-1, R-DAO-1;
    /// <c>evidence/r-q46-dao-ddl-multi/cf-attached-scalar-*</c>, <c>cf-attached-decimal-*</c>,
    /// <c>evidence/r-dao-1b/coll-append-field-existing-rows</c>): lowers the draft Field to an
    /// <see cref="AddFieldRequest"/> via <see cref="SchemaWriter.AddField"/>, reloads the catalog and TableDef,
    /// binds the appended <see cref="NewFieldObject"/> in place (preserving COM identity), and relists
    /// <paramref name="fields"/> immediately.
    /// </summary>
    internal CallResult AppendField(TableDefObject tableDef, DefinitionCollection fields, nint arg)
    {
        if (Args.ObjectOf<NewFieldObject>(arg) is not { } field)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Append of an argument that is not a CalcDb Field"));
        }
        if (field.IsAttached || field.AppendedTo is not null)
        {
            return fields.Fail(3367, DaoErrors.AlreadyInCollection);
        }
        if (tableDef.IsLinked)
        {
            // r-q61-ready-gate/dao-draft-setters-after-attach-txn-accdb call 174:
            // attached TableDef.Fields.Append on a linked table fails 3057 from DAO.Fields without IErrorInfo.
            return fields.Fail(3057, DaoErrors.NotSupportedOnLinkedTables);
        }
        // Another binding of the file dropped the table: 3078 from DAO.TableDef (r-q47-bigint-expr-edges/mh-held-tdf-after-drop-* call 85).
        if (tableDef.DroppedByPeer)
        {
            return CallResult.Fail(Failure.Dao(3078, "DAO.TableDef", SqlMessages.NoInputTable(tableDef.Name)));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Append on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDef.Fields.Append");
        }
        if (tableDef.IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Append on a system table (not recorded)"));
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 1)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Append inside nested BeginTrans (depth > 1) is not recorded (qualified.md R-TXN-1 4nfc Open)"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            // r-def-cursor-dao/err-dup-field-append #28: open recordset on table fails 3211 from DAO.TableDef without IErrorInfo.
            return CallResult.Fail(Failure.Dao(3211, "DAO.TableDef", DaoErrors.TableInUse(tableDef.Name)));
        }
        if (field.ToNewField(forAttachedTable: true, out string? notWritten, out string? notModelledCode) is not { } newField)
        {
            return CallResult.Fail(notModelledCode is not null
                ? Failure.NotModelled(notModelledCode, notWritten!)
                : Failure.NotImplemented(notWritten!));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Fields.Append: " + writerFailure));
        }
        IMutationRuleBinder? addFieldRuleBinder = newField.Expression is not null
            ? (_overlayRuleBinder ??= new ExpressionRuleBinder(CreateExpressionContext(ExpressionUse.Query)))
            : null;
        SchemaOutcome outcome = RunSchemaWithAutoSealRetry(
            workspace,
            writer,
            w => w.AddField(
                workspace,
                new AddFieldRequest(tableDef.Name, newField, SchemaRoute.Dao, RuleBinder: addFieldRuleBinder),
                SchemaWriter.DateBits(DateTime.Now)),
            "Fields.Append",
            out CallResult? autoSealFail);
        if (autoSealFail is { } sealFail)
        {
            return sealFail;
        }
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3191 => CallResult.Fail(Failure.Dao(3191, "DAO.TableDef", "Cannot define field more than once.")),
                3125 => CallResult.Fail(Failure.Dao(3125, "DAO.TableDef", DaoErrors.InvalidName(newField.Name))),
                // r-cplx-rebuild/calc-admission call 11, r-fix-cat-txn/calc-admission-refreshed call 17, r-cplx-rebuild/create-cx-calc calls 52, 72:
                // disallowed calculated column expression fails DAO 3859 (0x800A0F13) from DAO.TableDef, HelpFile=null, HelpContext=-1.
                3859 => CallResult.Fail(new Failure(
                    FailureKind.Dao,
                    unchecked((int)0x800A0F13),
                    "DAO.TableDef",
                    refused.Message ?? $"The expression {newField.Expression} cannot be used in a calculated column.",
                    HelpFile: null,
                    HelpContext: -1)),
                3866 => CallResult.Fail(new Failure(
                    FailureKind.Dao,
                    unchecked((int)0x800A0F1A),
                    "DAO.TableDef",
                    refused.Message ?? "The expression cannot be saved because it refers to itself.",
                    HelpFile: null,
                    HelpContext: -1)),
                3867 => CallResult.Fail(new Failure(
                    FailureKind.Dao,
                    unchecked((int)0x800A0F1B),
                    "DAO.TableDef",
                    refused.Message ?? "The expression cannot be saved because it refers to another table.",
                    HelpFile: null,
                    HelpContext: -1)),
                3950 => CallResult.Fail(new Failure(
                    FailureKind.Dao,
                    unchecked((int)0x800A0F6E),
                    "DAO.TableDef",
                    refused.Message ?? "Syntax error in expression.",
                    HelpFile: null,
                    HelpContext: -1)),
                _ => CallResult.Fail(Failure.NotImplemented("Fields.Append: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if ((workspace.Depth == 0 && outcome.PublishedAny) || (workspace.Depth > 0 && accepted.Accepted))
        {
            if (workspace.Depth == 0 && outcome.PublishedAny)
            {
                _session.LastDeferredFieldAppendPage = _workspace.Transactions.TryPeekDeferredCatalogCommit(Cache, out DeferredCatalogCommit? pendingField)
                    && pendingField is { Kind: DeferredCatalogCommitKind.TableDefAppend }
                    ? pendingField.PendingTableDefPage
                    : null;
                if (SchemaPublished(outcome.ExtentPages) is { } stale)
                {
                    return CallResult.Fail(Failure.NotImplemented(stale));
                }
            }
            else
            {
                ClearSameWorkspaceOverlaySchemaCaches();
            }
            tableDef.Refresh();
            if (tableDef.Definition is { } updatedDef && updatedDef.Columns.Count > 0)
            {
                ColumnDescriptor[] visibleCols = [.. updatedDef.Columns.Where(TableDefObject.IsVisibleTableDefColumn)];
                int ordinal = Array.FindIndex(visibleCols, c => string.Equals(c.Name, newField.Name, StringComparison.OrdinalIgnoreCase));
                if (ordinal >= 0)
                {
                    ColumnDescriptor addedCol = visibleCols[ordinal];
                    int? addedComplexType = addedCol.TypeCode == NativeTypes.Complex
                        ? ResolveTableComplexColumnDaoType(tableDef, (int)updatedDef.FirstPage, addedCol.Name)
                        : null;
                    if (addedCol.TypeCode == NativeTypes.Complex)
                    {
                        // evidence/r-def-cat-txn/cx-drop-complex-column-then-compact (4becf71f99.a1 calls 69[2].1, 89[2].1)
                        // and evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb (calls 53[2..3].1):
                        // a DAO-appended complex field reports raw NativeTypes.Complex (18) through TableDef.Fields until
                        // TableDef.Fields.Refresh(), TableDefs.Refresh(), or reopen resolves MSysComplexColumns (101..109).
                        MarkUnrefreshedAppendedComplexField(tableDef.Entry.Id, addedCol.Name);
                    }
                    AppendCachedTableDefField(
                        tableDef.Entry.Id,
                        addedCol,
                        tableDef.Blob,
                        addedCol.TypeCode == NativeTypes.Complex ? NativeTypes.Complex : addedComplexType);
                    tableDef.RelistFieldsFromCache();
                    field.Attach(tableDef, fields, addedCol, ordinal, addedComplexType);
                    fields.RegisterHeld(addedCol.Name, field);
                }
                else
                {
                    tableDef.RelistFieldsFromCache();
                }
            }
            else
            {
                tableDef.RelistFieldsFromCache();
            }
        }
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    /// <summary>
    /// Attached <c>TableDef.Fields.Delete(Name)</c> (<c>evidence/r-q52-ddl-make-domain/dao-idx-errors-*</c> call 377;
    /// <c>evidence/r-fix-cursor-dao/coll-delete-field-unindexed</c>; <c>evidence/r-q57-ready-gate/dao-fields-delete-unindexed-accdb</c>):
    /// checks relationship participation (3303), then delegates to <see cref="SchemaWriter.AlterDropColumn"/> on the
    /// DAO route, mapping 3265 and 3280 from <c>DAO.Fields</c> and relisting <paramref name="fields"/>.
    /// </summary>
    internal CallResult DeleteField(TableDefObject tableDef, DefinitionCollection fields, nint nameArg)
    {
        if (Args.Text(nameArg) is not { } fieldName)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Delete of a non-string name"));
        }
        if (tableDef.DroppedByPeer)
        {
            return CallResult.Fail(Failure.Dao(3078, "DAO.TableDef", SqlMessages.NoInputTable(tableDef.Name)));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Delete on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDef.Fields.Delete");
        }
        if (tableDef.IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Delete on a system table (not recorded)"));
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 1)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Delete inside nested BeginTrans (depth > 1) is not recorded"));
        }
        if (workspace.Depth == 1 && (!Profile.IsAce || Exclusive))
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Delete inside BeginTrans is recorded only for shared ACCDB at depth 1 (evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.Fields.Delete on '{tableDef.Name}' while a recordset of it is open is not recorded"));
        }
        ColumnDescriptor? targetCol = null;
        if (tableDef.Definition is { } def)
        {
            targetCol = def.Columns.FirstOrDefault(c => string.Equals(c.Name, fieldName, StringComparison.OrdinalIgnoreCase));
            if (targetCol is not null)
            {
                // r-dao-1b/coll-delete-field-indexed calls 43, 51: relationship check precedes index check -> 3303 from DAO.Fields.
                var rels = Relationships(out string? relFailure);
                if (relFailure is not null)
                {
                    return CallResult.Fail(Failure.NotImplemented("TableDef.Fields.Delete could not read MSysRelationships: " + relFailure));
                }
                if (rels is not null && rels.Any(r =>
                    (string.Equals(r.Table, tableDef.Name, StringComparison.OrdinalIgnoreCase) && r.Columns.Any(c => string.Equals(c.Referenced, targetCol.Name, StringComparison.OrdinalIgnoreCase)))
                    || (string.Equals(r.ForeignTable, tableDef.Name, StringComparison.OrdinalIgnoreCase) && r.Columns.Any(c => string.Equals(c.Foreign, targetCol.Name, StringComparison.OrdinalIgnoreCase)))))
                {
                    return fields.Fail(3303, DaoErrors.CannotDeleteFieldInRelation);
                }
            }
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Fields.Delete: " + writerFailure));
        }
        SchemaOutcome outcome = writer.AlterDropColumn(
            workspace,
            new AlterDropColumnRequest(tableDef.Name, fieldName, SchemaRoute.Dao),
            SchemaWriter.DateBits(DateTime.Now));
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            if (refused.Error is null && workspace.Depth == 0 && tableDef.Definition is { } mdbDef)
            {
                if (targetCol is null)
                {
                    return fields.Fail(3265, DaoErrors.ItemNotFound);
                }
                if (mdbDef.PhysicalIndexes.Any(p => p.Columns.Any(ic => ic.PhysicalNumber == targetCol.PhysicalNumber)))
                {
                    return fields.Fail(3280, DaoErrors.CannotDeleteIndexedField);
                }
            }
            return refused.Error switch
            {
                3265 => fields.Fail(3265, DaoErrors.ItemNotFound),
                3280 => fields.Fail(3280, DaoErrors.CannotDeleteIndexedField),
                _ => CallResult.Fail(Failure.NotImplemented("Fields.Delete: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (workspace.Depth == 0 && outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
        }
        else if (workspace.Depth > 0 && accepted.Accepted)
        {
            ClearSameWorkspaceOverlaySchemaCaches();
        }
        else if (accepted.Accepted)
        {
            ClearSameWorkspacePendingDeferredCatalogCaches();
        }
        if (accepted.Error is not null || accepted.Open != MutationOpen.None)
        {
            return accepted.Error is { } error ? EditPublication.Published(error)
                : EditPublication.Open(accepted.Open, accepted.Detail);
        }
        DaoObject? deletedHeld = fields.FindHeld(fieldName);
        if (deletedHeld is DefinitionFieldObject defField)
        {
            defField.InvalidateDeleted();
        }
        else if (deletedHeld is NewFieldObject newField)
        {
            newField.InvalidateDeleted();
        }
        tableDef.Refresh();
        RemoveCachedTableDefField(tableDef.Entry.Id, fieldName);
        tableDef.RelistFieldsFromCache();
        tableDef.RefreshHeldFieldsFromDefinition();
        return CallResult.Nothing;
    }

    /// <summary>
    /// Attached <c>TableDef.Indexes.Append</c> (W-07, W-08 / R-CAT-1, R-DAO-1;
    /// <c>evidence/r-q52-ddl-make-domain/dao-idx-empty-accdb</c>, <c>dao-idx-populated-accdb</c>,
    /// <c>dao-idx-delete-accdb</c>, <c>dao-idx-errors-accdb</c>,
    /// <c>evidence/r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-accdb</c>).
    /// </summary>
    internal CallResult AppendIndex(TableDefObject tableDef, DefinitionCollection indexes, nint arg)
    {
        if (Args.ObjectOf<IndexObject>(arg) is not null)
        {
            return indexes.Fail(3367, DaoErrors.AlreadyInCollection);
        }
        if (Args.ObjectOf<NewIndexObject>(arg) is not { } index)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Indexes.Append of an argument that is not a CalcDb Index"));
        }
        if (index.IsAttached || index.AppendedTo is not null)
        {
            return indexes.Fail(3367, DaoErrors.AlreadyInCollection);
        }
        if (tableDef.IsLinked)
        {
            // f814d88706.a1 call 71: TableDef.Indexes.Append on a linked table fails 3057 from DAO.Indexes without IErrorInfo.
            return indexes.Fail(3057, DaoErrors.NotSupportedOnLinkedTables);
        }
        if (tableDef.LocallyDropped)
        {
            // r-fix-cursor-dao/deleted-tabledef-held-calls calls 45–47: Indexes.Append on a held TableDef dropped by SQL
            // on the same handle before TableDefs.Refresh fails 3078 (with Preceding 3011) from DAO.Indexes.
            Failure f3011 = Failure.Dao(3011, "DAO.Indexes", DaoErrors.ObjectNotFound(tableDef.Name));
            Failure f3078 = Failure.Dao(3078, "DAO.Indexes", SqlMessages.NoInputTable(tableDef.Name)) with { Preceding = f3011 };
            return CallResult.Fail(f3078);
        }
        if (ReadOnly)
        {
            return indexes.Fail(3027, DaoErrors.ReadOnly);
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDef.Indexes.Append");
        }
        if (tableDef.IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Indexes.Append on a system table (not recorded)"));
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Indexes.Append inside BeginTrans is not recorded"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            // r-def-cursor-dao/err-dup-index-append #36: open recordset on table fails 3211 from DAO.Indexes without IErrorInfo.
            return indexes.Fail(3211, DaoErrors.TableInUse(tableDef.Name));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Indexes.Append: " + writerFailure));
        }
        if (index.HasUnprobedRequiredAfterClearUnique)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.DraftIndexClearUniqueWithoutRequired",
                "appending a draft Index after Primary = True; Unique = False without setting Required is not recorded"));
        }
        NewIndex newIndex = index.ToNewIndex();
        SchemaOutcome outcome = RunSchemaWithAutoSealRetry(
            workspace,
            writer,
            w => w.CreateIndex(workspace, new CreateIndexRequest(tableDef.Name, newIndex, SchemaRoute.Dao), SchemaWriter.DateBits(DateTime.Now)),
            "Indexes.Append",
            out CallResult? autoSealFail);
        if (autoSealFail is { } sealFail)
        {
            return sealFail;
        }
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3022 => indexes.Fail(3022, DaoErrors.DuplicateKey),
                3058 => indexes.Fail(3058, DaoErrors.NullInIndex),
                3125 => indexes.Fail(3125, DaoErrors.InvalidName(newIndex.Name)),
                3264 => indexes.Fail(3264, DaoErrors.NoFieldDefined),
                3283 => indexes.Fail(3283, DaoErrors.PrimaryKeyExists),
                3284 => indexes.Fail(3284, DaoErrors.IndexExists),
                3285 => indexes.Fail(3285, DaoErrors.InvalidIndexDefinition),
                3409 => indexes.Fail(3409, DaoErrors.InvalidIndexField(refused.NotWritten ?? "")),
                _ => CallResult.Fail(Failure.NotImplemented("Indexes.Append: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            // evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 calls 30, 125):
            // live DAO appends a newly created Index at the end of the cached Indexes collection until Refresh().
            indexes.Relist(appendNew: true);
            if (tableDef.Definition is { } updatedDef
                && updatedDef.LogicalIndexes.FirstOrDefault(li => string.Equals(li.Name, newIndex.Name, StringComparison.OrdinalIgnoreCase)) is { } addedLogical)
            {
                index.Attach(tableDef, indexes, updatedDef, addedLogical);
                indexes.RegisterHeld(addedLogical.Name, index);
                // Wave 199 Open #2 (evidence/r-sort-3b/dao-index-flags seq 208[0].6,
                // evidence/r-sort-3b/memo-index-ddl seq 140[6..7].6, evidence/r-dao-1b/index-create-readback):
                // ACE caches DistinctCount = 0 on the open TableDef for a newly appended index
                // until Indexes.Refresh(), TableDefs.Refresh(), or Database reopen.
                CacheIndexDistinctCount(tableDef.Entry.Id, addedLogical.Name, 0);
            }
        }
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    /// <summary>
    /// Attached <c>TableDef.Indexes.Delete(Name)</c> (W-07, W-08 / R-CAT-1, R-DAO-1;
    /// <c>evidence/r-q52-ddl-make-domain/dao-idx-delete-*</c>, <c>dao-idx-errors-*</c>).
    /// </summary>
    internal CallResult DeleteIndex(TableDefObject tableDef, DefinitionCollection indexes, nint nameArg)
    {
        if (Args.Text(nameArg) is not { } indexName)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Indexes.Delete of a non-string name"));
        }
        if (ReadOnly)
        {
            return indexes.Fail(3027, DaoErrors.ReadOnly);
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDef.Indexes.Delete");
        }
        if (tableDef.IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Indexes.Delete on a system table (not recorded)"));
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Indexes.Delete inside BeginTrans is not recorded"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.Indexes.Delete on '{tableDef.Name}' while a recordset of it is open is not recorded"));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Indexes.Delete: " + writerFailure));
        }
        SchemaOutcome outcome = writer.DropIndex(workspace, new DropIndexRequest(tableDef.Name, indexName, SchemaRoute.Dao), SchemaWriter.DateBits(DateTime.Now));
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3265 => indexes.Fail(3265, DaoErrors.ItemNotFound),
                3281 => indexes.Fail(3281, DaoErrors.CannotDeleteIndexInUse),
                _ => CallResult.Fail(Failure.NotImplemented("Indexes.Delete: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            DaoObject? held = indexes.FindHeld(indexName);
            if (held is IndexObject heldIndex)
            {
                heldIndex.InvalidateDeleted();
            }
            else if (held is NewIndexObject heldNewIndex)
            {
                heldNewIndex.InvalidateDeleted();
            }
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            RemoveCachedIndexDistinctCount(tableDef.Entry.Id, indexName);
            indexes.Relist();
        }
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    /// <summary>
    /// Attached <c>Index.Name = newName</c> (<c>r-cat-1b/index-rename</c>,
    /// <c>evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>): renames the logical index via
    /// <see cref="SchemaWriter.RenameIndex"/>, refreshes the held TableDef and Index wrappers through the pending
    /// deferred-close read overlay, and relists <paramref name="indexes"/> in General sort order.
    /// </summary>
    internal CallResult RenameIndex(
        TableDefObject tableDef,
        DefinitionCollection indexes,
        IndexObject index,
        LogicalIndex logical,
        string newName)
    {
        if (tableDef.DroppedByPeer)
        {
            return CallResult.Fail(Failure.NotImplemented("Index.Name put on a TableDef dropped by another binding (not recorded)"));
        }
        if (tableDef.LocallyDropped)
        {
            return CallResult.Fail(Failure.NotImplemented("Index.Name put on a locally dropped TableDef (not recorded)"));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("Index.Name put on a read-only Database (not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("Index.Name put");
        }
        if (tableDef.IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented("Index.Name put on a system table (not recorded)"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"Index.Name put on '{tableDef.Name}' while a recordset of it is open (not recorded)"));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Index.Name put: " + writerFailure));
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        string oldName = logical.Name;
        SchemaOutcome outcome = writer.RenameIndex(
            workspace,
            new RenameIndexRequest(tableDef.Name, oldName, newName, SchemaRoute.Dao),
            SchemaWriter.DateBits(DateTime.Now));
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3125 => index.Fail(3125, DaoErrors.InvalidName(newName)),
                3265 => index.Fail(3265, DaoErrors.ItemNotFound),
                3284 => index.Fail(3284, DaoErrors.IndexExists),
                _ => CallResult.Fail(Failure.NotImplemented("Index.Name put: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
        }
        else if (accepted.Accepted)
        {
            ClearSameWorkspacePendingDeferredCatalogCaches();
        }
        if (accepted.Error is not null || accepted.Open != MutationOpen.None)
        {
            return accepted.Error is { } error ? EditPublication.Published(error)
                : EditPublication.Open(accepted.Open, accepted.Detail);
        }
        tableDef.Refresh(preserveProperties: true);
        if (tableDef.Definition is { } updatedDef
            && updatedDef.LogicalIndexes.FirstOrDefault(li => NamesEqual(li.Name, newName)) is { } updatedLogical)
        {
            index.Rebind(updatedDef, updatedLogical);
        }
        RenameCachedIndexDistinctCount(tableDef.Entry.Id, oldName, newName);
        indexes.Relist(renamed: (oldName, newName));
        return CallResult.Nothing;
    }

    /// <summary>
    /// Attached <c>_TableDef.Attributes = value</c> (<c>r-cat-1b/tabledef-attributes-put</c>,
    /// <c>evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>,
    /// <c>evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages</c>,
    /// <c>evidence/r-enc-link/link-credentials</c>): sets <c>MSysObjects.Flags</c> and
    /// <c>DateUpdate</c> in deferred-close storage via <see cref="SchemaWriter.SetTableAttributes"/>; the held wrapper
    /// reads the requested attribute value until <c>TableDefs.Refresh</c> reloads the effective <c>MSysObjects.Flags</c>.
    /// </summary>
    internal CallResult SetTableAttributes(TableDefObject tableDef, int attributes)
    {
        if (tableDef.DroppedByPeer)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Attributes put on a TableDef dropped by another binding (not recorded)"));
        }
        if (tableDef.LocallyDropped)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Attributes put on a locally dropped TableDef (not recorded)"));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Attributes put on a read-only Database (not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDef.Attributes put");
        }
        if (tableDef.IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Attributes put on a system table (not recorded)"));
        }
        if (tableDef.IsLinked && TableDefObject.HasCatalogAttachExclusive(tableDef.Entry))
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Attributes put on a dbAttachExclusive linked table (not recorded)"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.Attributes put on '{tableDef.Name}' while a recordset of it is open (not recorded)"));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Attributes put: " + writerFailure));
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        SchemaOutcome outcome = writer.SetTableAttributes(
            workspace,
            new SetTableAttributesRequest(tableDef.Name, attributes, SchemaRoute.Dao),
            SchemaWriter.DateBits(DateTime.Now));
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return CallResult.Fail(Failure.NotImplemented("TableDef.Attributes put: " + refused.NotWritten));
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
        }
        else if (accepted.Accepted)
        {
            ClearSameWorkspacePendingDeferredCatalogCaches();
        }
        if (accepted.Error is not null || accepted.Open != MutationOpen.None)
        {
            return accepted.Error is { } error ? EditPublication.Published(error)
                : EditPublication.Open(accepted.Open, accepted.Detail);
        }
        tableDef.SetSessionAttributes(attributes);
        return CallResult.Nothing;
    }

    /// <summary>
    /// DAO <c>TableDef.ValidationRule</c> or <c>TableDef.ValidationText</c> put on a user table at depth 0
    /// (<c>evidence/r-q58-ready-gate/field-rules-and-tdef-valrule-accdb</c>, <c>evidence/r-cat-1/field-rules</c>,
    /// <c>evidence/r-cat-1b/tabledef-validation-text-in-error</c>, <c>evidence/r-q42-field-rule-and/edge-forms-*</c>):
    /// validates <c>ValidationRule</c> before touching the catalog, publishes through
    /// <see cref="SchemaWriter.SetTableValidationProperty"/>, reloads the catalog and edit contexts, and refreshes the
    /// held <see cref="TableDefObject"/>.
    /// </summary>
    internal CallResult SetTableValidationProperty(
        TableDefObject tableDef,
        TableDefinition definition,
        FieldValidationProperty property,
        string textValue)
    {
        if (property == FieldValidationProperty.ValidationRule
            && FieldValidationRuleValidator.ValidateTableRule(definition, textValue, CreateExpressionContext(ExpressionUse.ValidationRule), _workspace.Transactions.Depth == 0 ? _session.ExpressionPrograms : null) is { } validationFailure)
        {
            return CallResult.Fail(validationFailure);
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put on '{tableDef.Name}' while a recordset of it is open (not recorded)"));
        }
        if (_workspace.Transactions.PeekDeferredCloseEdits(Cache).Any(e => e.Delta is WholePage or DataPageReplaceRowDelta))
        {
            return EditPublication.Open(MutationOpen.Publication, $"TableDef.{property} put while deferred Close edits are pending is not recorded");
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put: " + writerFailure));
        }
        int tableId = tableDef.Entry.Id;
        SchemaOutcome outcome = writer.SetTableValidationProperty(
            _workspace.Transactions,
            tableDef.Name,
            property,
            textValue,
            SchemaWriter.DateBits(DateTime.Now));
        if (outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            foreach (TableDefObject held in _heldTableDefs.ToArray())
            {
                if (!held.Invalid && held.Entry.Id == tableId)
                {
                    held.Refresh();
                }
            }
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put: " + refused.NotWritten));
        }
        AcceptOutcome accepted = outcome.Accepted;
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    /// <summary>
    /// Attached <c>Field.OrdinalPosition = value</c> (<c>evidence/r-q58-ready-gate/coll-fields-ordinalposition-accdb</c>,
    /// <c>evidence/r-dao-1b/coll-fields-ordinalposition</c>): rewrites the column's <c>ColumnId</c> and sorted TableDef
    /// order in deferred-close storage via <see cref="SchemaWriter.SetFieldOrdinalPosition"/> (0 bytes written until
    /// <c>Database.Close</c>). Clears same-workspace pending deferred catalog caches so same-session
    /// <c>OpenRecordset</c> reads the new order immediately while <c>TableDef.Fields</c> preserves its initial session order.
    /// </summary>
    internal CallResult SetFieldOrdinalPosition(
        TableDefObject tableDef,
        DefinitionFieldObject field,
        ColumnDescriptor column,
        int ordinalPosition)
    {
        if (tableDef.DroppedByPeer)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.OrdinalPosition put on a TableDef dropped by another binding (not recorded)"));
        }
        if (tableDef.LocallyDropped)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.OrdinalPosition put on a locally dropped TableDef (not recorded)"));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.OrdinalPosition put on a read-only Database (not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("Field.OrdinalPosition put");
        }
        if (tableDef.IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.OrdinalPosition put on a system table (not recorded)"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.OrdinalPosition put on '{tableDef.Name}' while a recordset of it is open (not recorded)"));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.OrdinalPosition put: " + writerFailure));
        }
        SchemaOutcome outcome = writer.SetFieldOrdinalPosition(
            _workspace.Transactions,
            tableDef.Name,
            column.Name,
            ordinalPosition,
            SchemaWriter.DateBits(DateTime.Now));
        if (outcome.Refused is { } refused)
        {
            return refused.Error == 3219
                ? field.Fail(3219, DaoErrors.InvalidOperation)
                : CallResult.Fail(Failure.NotImplemented("Field.OrdinalPosition put: " + refused.NotWritten));
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
        }
        else if (accepted.Accepted)
        {
            ClearSameWorkspacePendingDeferredCatalogCaches();
        }
        if (accepted.Error is not null || accepted.Open != MutationOpen.None)
        {
            return accepted.Error is { } error ? EditPublication.Published(error)
                : EditPublication.Open(accepted.Open, accepted.Detail);
        }
        tableDef.Refresh(preserveProperties: true);
        SyncLiveCachedTableDefFields(tableDef.Entry.Id, tableDef.Definition, tableDef.Blob);
        tableDef.RefreshHeldFieldsFromDefinition();
        return CallResult.Nothing;
    }

    /// <summary>
    /// DAO <c>Field.ValidationRule</c> or <c>Field.ValidationText</c> put on a stored table's field (W-08, tasks 9dvt
    /// and nk97; qualified.md <c>r-q37</c>, <c>evidence/r-q42-field-rule-and/</c>): validates <c>ValidationRule</c>
    /// before touching the catalog, publishes the rewritten <c>LvProp</c> through
    /// <see cref="SchemaWriter.SetFieldValidationProperty"/>, reloads the catalog and edit contexts, and refreshes the
    /// held <see cref="TableDefObject"/> and <see cref="DefinitionFieldObject"/>.
    /// </summary>
    internal CallResult SetFieldValidationProperty(
        TableDefObject tableDef,
        DefinitionFieldObject field,
        ColumnDescriptor column,
        FieldValidationProperty property,
        string value) =>
        SetFieldPropertyCore(tableDef, field, column, property, textValue: value, allowZeroLength: null);

    /// <summary>
    /// DAO <c>Field.AllowZeroLength</c> put on a stored empty table's Text field (W-08, task nk97;
    /// <c>evidence/r-q42-field-rule-and/</c>): publishes the rewritten <c>LvProp</c> through
    /// <see cref="SchemaWriter.SetFieldAllowZeroLength"/>, reloads the catalog and edit contexts, and refreshes the
    /// held <see cref="TableDefObject"/> and <see cref="DefinitionFieldObject"/>.
    /// </summary>
    internal CallResult SetFieldAllowZeroLength(
        TableDefObject tableDef,
        DefinitionFieldObject field,
        ColumnDescriptor column,
        bool allowZeroLength) =>
        SetFieldPropertyCore(tableDef, field, column, FieldValidationProperty.AllowZeroLength, textValue: null, allowZeroLength);

    /// <summary>
    /// DAO <c>Field.Required</c> or <c>Field.DefaultValue</c> put on an attached table's field (W-08;
    /// <c>evidence/r-q56-dao-ddl-props/field-default-required-put-accdb</c>, <c>evidence/r-cat-1/field-rules</c>,
    /// <c>evidence/r-cat-1b/field-defaultvalue-inputs-text</c>, <c>evidence/r-q-cursor-dao/draft-setters-after-attach-txn</c>):
    /// validates <c>DefaultValue</c> before touching the catalog, publishes through
    /// <see cref="SchemaWriter.SetFieldMetadata"/>, reloads the catalog and edit contexts, and refreshes the held
    /// <see cref="TableDefObject"/> and <see cref="DefinitionFieldObject"/>.
    /// </summary>
    internal CallResult SetFieldAppendOnlyViaProperty(
        TableDefObject tableDef,
        DefinitionFieldObject field,
        ColumnDescriptor column,
        bool appendOnly,
        bool propertyValueRead)
    {
        if (PrecheckFieldLvPropWrite(tableDef, nameof(FieldMetadataProperty.AppendOnly), out _, out _) is { } precheck)
        {
            return precheck;
        }
        if (!appendOnly
            && Profile.IsAce
            && !tableDef.IsSystem
            && !tableDef.IsLinked
            && !tableDef.HasBlobFailure
            && column.TypeCode == NativeTypes.Memo
            && column.CalculatedResultType is null)
        {
            bool currentlyAppendOnly = ColumnFacts.IsAppendOnly(tableDef.Blob, column);
            // evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb (ac089f671a.a1):
            // - calls 23, 109: Properties("AppendOnly").Value = False when already False is a no-op (0 pages changed).
            // - calls 78-81: Properties("AppendOnly").Value = False on an unread Property wrapper when True is a no-op
            //   (leaving AppendOnly = True), whereas after Value has been read (r-q65 18c6720253.a1 calls 231-232,
            //   r-q-ado-misc/cx-history-appendonly-persist 22627f8f35.a1 calls 58-60) or via direct Field3.AppendOnly = False
            //   (ac089f671a.a1 call 82), ACE clears AppendOnly via ClearMemoAppendOnly.
            if (!currentlyAppendOnly || !propertyValueRead)
            {
                return CallResult.Nothing;
            }
        }
        return SetFieldMetadata(tableDef, field, column, FieldMetadataProperty.AppendOnly, required: appendOnly, defaultValue: null);
    }

    internal CallResult SetFieldMetadata(
        TableDefObject tableDef,
        DefinitionFieldObject field,
        ColumnDescriptor column,
        FieldMetadataProperty property,
        bool? required,
        string? defaultValue)
    {
        string propertyLabel = property.ToString();
        if (PrecheckFieldLvPropWrite(tableDef, propertyLabel, out TransactionCoordinator workspace, out TableDefinition? def) is { } precheck)
        {
            return precheck;
        }
        if (property == FieldMetadataProperty.DefaultValue
            && FieldValidationRuleValidator.ValidateDefaultValue(tableDef.Name, column, defaultValue!, CreateExpressionContext(ExpressionUse.DefaultValue), isAccdb: Profile.IsAce, cache: _workspace.Transactions.Depth == 0 ? _session.ExpressionPrograms : null, table: def) is { } validationFailure)
        {
            return CallResult.Fail(validationFailure);
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.{propertyLabel} put: " + writerFailure));
        }
        SchemaOutcome outcome = writer.SetFieldMetadata(
            workspace,
            tableDef.Name,
            column.Name,
            property,
            required,
            defaultValue,
            SchemaWriter.DateBits(DateTime.Now));
        return CompleteFieldLvPropOutcome(tableDef, field, propertyLabel, outcome);
    }

    private CallResult? PrecheckFieldLvPropWrite(
        TableDefObject tableDef,
        string propertyLabel,
        out TransactionCoordinator workspace,
        out TableDefinition? def)
    {
        workspace = _workspace.Transactions;
        def = null;
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.{propertyLabel} put on a read-only Database (qualified.md r-q37 Open)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal($"Field.{propertyLabel} put");
        }
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.{propertyLabel} put inside a transaction (qualified.md r-q37 Open)"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.{propertyLabel} put on '{tableDef.Name}' while a recordset of it is open (qualified.md r-q37 Open)"));
        }
        if (workspace.PeekDeferredCloseEdits(Cache).Any(e => e.Delta is WholePage or DataPageReplaceRowDelta))
        {
            return EditPublication.Open(MutationOpen.Publication, $"Field.{propertyLabel} put while deferred Close edits are pending is not recorded");
        }
        if (tableDef.Definition is not { } tableDefRead)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.{propertyLabel} put when the TableDef cannot be read"));
        }
        def = tableDefRead;
        return null;
    }

    private CallResult CompleteFieldLvPropOutcome(
        TableDefObject tableDef,
        DefinitionFieldObject field,
        string propertyLabel,
        SchemaOutcome outcome)
    {
        if (outcome.PublishedAny)
        {
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            tableDef.Refresh();
            SyncLiveCachedTableDefFields(tableDef.Entry.Id, tableDef.Definition, tableDef.Blob);
            field.InvalidateProperties();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.{propertyLabel} put: " + refused.NotWritten));
        }
        AcceptOutcome accepted = outcome.Accepted;
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    private CallResult SetFieldPropertyCore(
        TableDefObject tableDef,
        DefinitionFieldObject field,
        ColumnDescriptor column,
        FieldValidationProperty property,
        string? textValue,
        bool? allowZeroLength)
    {
        string propertyLabel = property.ToString();
        if (PrecheckFieldLvPropWrite(tableDef, propertyLabel, out TransactionCoordinator workspace, out TableDefinition? def) is { } precheck)
        {
            return precheck;
        }
        if (property == FieldValidationProperty.ValidationRule
            && FieldValidationRuleValidator.Validate(tableDef.Name, def!, column, textValue!, CreateExpressionContext(ExpressionUse.ValidationRule), _workspace.Transactions.Depth == 0 ? _session.ExpressionPrograms : null) is { } validationFailure)
        {
            return CallResult.Fail(validationFailure);
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.{propertyLabel} put: " + writerFailure));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        SchemaOutcome outcome = property == FieldValidationProperty.AllowZeroLength
            ? writer.SetFieldAllowZeroLength(workspace, tableDef.Name, column.Name, allowZeroLength!.Value, nowBits)
            : writer.SetFieldValidationProperty(workspace, tableDef.Name, column.Name, property, textValue!, nowBits);
        return CompleteFieldLvPropOutcome(tableDef, field, propertyLabel, outcome);
    }

    /// <summary>
    /// Flush a pending deferred <see cref="DeferredCatalogCommitKind.QueryDef"/> commit before an outer shared-ACCDB
    /// catalog rename so <c>CreateQueryDef</c> followed by <c>Field.Name</c> or <c>TableDef.Name</c> put matches
    /// <c>evidence/r-cat-1/rename-column</c> and <c>evidence/r-cat-1b/rename-table-dependent-query</c>
    /// (<c>evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb</c>).
    /// </summary>
    private CallResult? FlushPendingDeferredQueryDefForSchemaWrite(bool allowExclusive = false)
    {
        if (_workspace.Transactions.Depth == 0
            && (allowExclusive || !_workspace.Transactions.IsExclusiveSession(Cache))
            && Profile.IsAce
            && _workspace.Transactions.TryPeekDeferredCatalogCommit(Cache, out DeferredCatalogCommit? pending)
            && pending is { Kind: DeferredCatalogCommitKind.QueryDef })
        {
            (MutationOpen open, string? detail) = _workspace.Transactions.FlushDeferredCatalogCommitIfAny(Cache);
            if (open != MutationOpen.None)
            {
                return EditPublication.Open(open, detail);
            }
        }
        return null;
    }

    /// <summary>
    /// Rename an attached TableDef's column through <see cref="SchemaWriter.RenameColumn"/>, refresh the catalog and
    /// held TableDef metadata, update the live <see cref="DefinitionFieldObject"/> wrapper, and relist
    /// <paramref name="fields"/> preserving its held COM identity under <paramref name="newName"/>
    /// (<c>evidence/r-cat-1/rename-column</c>, <c>evidence/r-cat-1b/rename-field-in-*</c>,
    /// <c>evidence/r-q55-cat-pct/rename-col-*</c>, <c>evidence/r-q-cursor-dao/draft-setters-after-attach-txn</c>).
    /// </summary>
    internal CallResult RenameField(
        TableDefObject tableDef,
        DefinitionCollection fields,
        DefinitionFieldObject field,
        ColumnDescriptor column,
        string newName)
    {
        if (tableDef.DroppedByPeer)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.Name put on a TableDef dropped by another binding (not recorded)"));
        }
        if (tableDef.LocallyDropped)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.Name put on a locally dropped TableDef (not recorded)"));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.Name put on a read-only Database (not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("Field.Name put");
        }
        if (tableDef.IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.Name put on a system table (not recorded)"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.Name put on '{tableDef.Name}' while a recordset of it is open (not recorded)"));
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        string oldColName = column.Name;
        if (Profile.IsAce && workspace.Depth == 0 && !workspace.IsExclusiveSession(Cache))
        {
            if (newName.Length > 0 && !SchemaWriter.IsValidName(newName))
            {
                // r-q60-ready-gate/rename-variants-and-enum-mutation-accdb call 95: fb.Name("Bad.Col") -> DAO 3125 from DAO.Field.
                return CallResult.Fail(Failure.Dao(3125, "DAO.Field", DaoErrors.InvalidName(newName)));
            }
            if (tableDef.Definition is { } existingDef)
            {
                foreach (ColumnDescriptor existingCol in existingDef.Columns)
                {
                    if (!NamesEqual(existingCol.Name, oldColName)
                        && FieldNameComparison.FieldNameLookupClashOf(existingCol.Name, newName, Header.SortOrder, out _) == FieldNameClash.Duplicate)
                    {
                        // r-q60-ready-gate/rename-variants-and-enum-mutation-accdb call 91: fb.Name("ID") -> DAO 3191 from DAO.Field.
                        return CallResult.Fail(Failure.Dao(3191, "DAO.Field", DaoErrors.CannotDefineFieldMoreThanOnce));
                    }
                }
            }
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.Name put: " + writerFailure));
        }
        if (tableDef.Definition is { } preDef
            && !preDef.Columns.Any(c => c.TypeCode == 0x12)
            && SchemaWriter.IsValidName(newName)
            && newName.Length <= 64
            && !preDef.Columns.Any(c => NamesEqual(c.Name, newName))
            && FlushPendingDeferredQueryDefForSchemaWrite() is { } deferredOpen)
        {
            return deferredOpen;
        }
        SchemaOutcome outcome = writer.RenameColumn(
            workspace,
            new RenameColumnRequest(tableDef.Name, oldColName, newName, SchemaRoute.Dao),
            SchemaWriter.DateBits(DateTime.Now));
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return CallResult.Fail(Failure.NotImplemented("Field.Name put: " + refused.NotWritten));
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            tableDef.Refresh();
            tableDef.NotifyFieldRenamed(oldColName, newName);
            if (tableDef.Definition is { } updatedDef)
            {
                ColumnDescriptor? updatedCol = updatedDef.Columns.FirstOrDefault(c => NamesEqual(c.Name, newName));
                if (updatedCol is not null)
                {
                    field.UpdateColumn(updatedCol);
                    RenameCachedTableDefField(tableDef.Entry.Id, oldColName, updatedCol, tableDef.Blob);
                }
            }
            field.ClearRenamedValidationRule();
            field.InvalidateProperties();
            tableDef.RelistFieldsFromCache(renamed: (oldColName, newName));
        }
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    /// <summary>
    /// Rename an attached TableDef through <see cref="SchemaWriter.RenameTable"/>, refresh the catalog, update held
    /// <see cref="TableDefObject"/> entries in place, and relist <see cref="_tableDefs"/> immediately preserving the held
    /// COM wrapper identity under <paramref name="newName"/> (<c>evidence/r-q55-cat-pct/rename-table-qd-rel-bytes</c>,
    /// <c>evidence/r-cat-1b/rename-table-*</c>, <c>evidence/r-dao-1-err-1/id-held-rename</c>,
    /// <c>evidence/r-q-cursor-dao/draft-setters-after-attach-txn</c>, <c>evidence/r-q-fmt-sort/rename-variants-accdb</c>,
    /// <c>evidence/r-q49-dt2-draftprops/held-tabledefs-dao-mutations-accdb</c>).
    /// </summary>
    internal CallResult RenameTable(TableDefObject tableDef, string newName)
    {
        if (tableDef.DroppedByPeer)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Name put on a TableDef dropped by another binding (not recorded)"));
        }
        if (tableDef.LocallyDropped)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Name put on a locally dropped TableDef (not recorded)"));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Name put on a read-only Database (not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("TableDef.Name put");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        bool sharedAceDepth0 = Profile.IsAce && workspace.Depth == 0 && !workspace.IsExclusiveSession(Cache);
        if (tableDef.IsSystem)
        {
            return sharedAceDepth0
                // r-q60-ready-gate/rename-variants-and-enum-mutation-accdb call 60: ms.Name("MSysX") -> DAO 3033 from DAO.TableDef.
                ? CallResult.Fail(Failure.Dao(3033, "DAO.TableDef", DaoErrors.NoPermissions(tableDef.Name)))
                : CallResult.Fail(Failure.NotImplemented("TableDef.Name put on a system table (not recorded)"));
        }
        if (SharedHold(tableDef.Name) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.Name put on '{tableDef.Name}' while a recordset of it is open (not recorded)"));
        }
        string oldName = tableDef.Name;
        IEnumerable<CatalogEntry> tablesContainerEntries = Catalog.TablesContainer is int container
            ? Catalog.Entries.Where(e => e.ParentId == container && (e.Type == Format.Catalog.LocalTableType || e.Type is 4 or 6))
            : [];
        if (sharedAceDepth0)
        {
            if (newName.Length > 0 && !SchemaWriter.IsValidName(newName))
            {
                // r-q60-ready-gate/rename-variants-and-enum-mutation-accdb call 54: r4.Name("Bad.Name") -> DAO 3125 from DAO.TableDef.
                return CallResult.Fail(Failure.Dao(3125, "DAO.TableDef", DaoErrors.InvalidName(newName)));
            }
            if (!SchemaWriter.TablesContainerNamesEqual(oldName, newName)
                && tablesContainerEntries.Any(e => SchemaWriter.TablesContainerNamesEqual(e.Name, newName)))
            {
                // r-q60-ready-gate/rename-variants-and-enum-mutation-accdb call 50: r4.Name("R3_Renamed") -> DAO 3010 from DAO.TableDef.
                return CallResult.Fail(Failure.Dao(3010, "DAO.TableDef", DaoErrors.TableExists(newName)));
            }
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("TableDef.Name put: " + writerFailure));
        }
        int tableId = tableDef.Entry.Id;
        if (tableDef.Definition is { } preTableDef
            && !preTableDef.Columns.Any(c => c.TypeCode == 0x12)
            && SchemaWriter.IsValidName(newName)
            && newName.Length <= 64
            && !NamesEqual(oldName, newName)
            && !tablesContainerEntries.Any(e => NamesEqual(e.Name, newName)))
        {
            // evidence/r-q72-polish-ready-gate/rename-deferred-counts-and-mdb-interior-spill (calls 7-25):
            // exclusive CreateDatabase -> CreateQueryDef -> TableDef.Name put flushes pending deferred QueryDef.
            if (FlushPendingDeferredQueryDefForSchemaWrite(allowExclusive: true) is { } deferredOpen)
            {
                return deferredOpen;
            }
            // evidence/r-q61-ready-gate/dao-draft-setters-after-attach-txn-accdb calls 24-31:
            // TableDef.Name put immediately after TableDefs.Append flushes the pending deferred catalog count.
            if (workspace.Depth == 0
                && !preTableDef.Columns.Any(c => ScalarCodecs.IsCalculated(c, Format.Payload))
                && FlushPendingDeferredTableDefForExecute() is { } deferredTableOpen)
            {
                return deferredTableOpen;
            }
        }
        SchemaOutcome outcome = writer.RenameTable(
            workspace,
            new RenameTableRequest(oldName, newName, SchemaRoute.Dao),
            SchemaWriter.DateBits(DateTime.Now));
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return CallResult.Fail(Failure.NotImplemented("TableDef.Name put: " + refused.NotWritten));
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            CatalogEntry? updatedEntry = (Catalog.TablesContainer is int refreshedContainer
                ? Catalog.Entries.Where(e => e.ParentId == refreshedContainer && (e.Type == Format.Catalog.LocalTableType || e.Type is 4 or 6))
                : Enumerable.Empty<CatalogEntry>())
                .FirstOrDefault(e => e.Id == tableId);
            foreach (TableDefObject held in _heldTableDefs.ToArray())
            {
                if (!held.Invalid && held.Entry.Id == tableId)
                {
                    if (updatedEntry is not null)
                    {
                        held.UpdateRenamedEntry(updatedEntry);
                    }
                    else
                    {
                        held.Refresh();
                    }
                }
            }
            _tableDefs?.Relist(renamed: (oldName, updatedEntry?.Name ?? newName));
        }
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    /// <summary>
    /// A catalog change of this session was published: the extent grows to what it allocated, the catalog is read again
    /// from the committed images, and the one TableDefs collection lists its members again (r-q15-ddl-open/lv-rewrite-
    /// byte-n: the same object after the Append finds the new table; DefinitionCollection.Membership).
    /// </summary>
    private string? SchemaPublished(ulong extentPages)
    {
        CatalogSnapshot before = _session.Catalog;
        return _session.SchemaPublished(extentPages, IsTableHeld, () => OnSharedCatalogReloaded(before));
    }

    private bool IsTableHeld(string table) => SharedHold(table) != TableHold.None;

    /// <summary>
    /// The shared catalog was read again after this handle's catalog change: this handle lists its TableDefs again, and
    /// every other binding of the file forgets its queries and SQL view but keeps its TableDefs as last listed
    /// (<see cref="OnPeerCatalogReloaded"/>).
    /// </summary>
    private void OnSharedCatalogReloaded(CatalogSnapshot before)
    {
        OnCatalogReloaded();
        if (_pooled.Holders == 1)
        {
            return;
        }
        HashSet<int>? dropped = null;
        foreach (DatabaseObject d in Engine.Sessions.ToArray())
        {
            if (!ReferenceEquals(d, this) && !d.Closed && ReferenceEquals(d._pooled, _pooled))
            {
                dropped ??= [.. before.LocalTables(Format).Where(e => !Catalog.LocalTables(Format).Any(n => n.Id == e.Id)).Select(e => e.Id)];
                d.OnPeerCatalogReloaded(dropped);
            }
        }
    }

    private static bool NamesEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Another binding of the file changed the catalog (<c>evidence/r-q46-dao-ddl-multi/mh-ddl-refresh-*</c>, same and two
    /// Workspaces, ACCDB and Jet 4 MDB): this handle's TableDefs stays as it was listed until its Refresh (after
    /// <c>CREATE TABLE U</c> by db1, <c>tds2.Count</c> unchanged and <c>Item("U")</c> 3265; after <c>DROP TABLE U</c>,
    /// <c>Item("U")</c> still the held <c>_TableDef</c>), while its statements bind against the new catalog. The tables the
    /// change dropped are remembered for the held TableDefs (<see cref="DroppedByPeer"/>).
    /// </summary>
    private void OnPeerCatalogReloaded(IReadOnlySet<int> dropped)
    {
        ExternalCatalogEpoch++;
        _pendingDeferredCatalog = null;
        ClearQueryCaches();
        _sql?.Forget();
        SqlSchemaGeneration++;
        if (dropped.Count > 0)
        {
            (_peerDropped ??= []).UnionWith(dropped);
        }
    }

    /// <summary>
    /// Whether <paramref name="entry"/>'s table was dropped by another binding of the file and is not in the catalog now
    /// (<c>evidence/r-q47-bigint-expr-edges/mh-held-tdf-after-drop-*</c>). A table this handle dropped itself is not one.
    /// </summary>
    internal bool DroppedByPeer(CatalogEntry entry) =>
        _peerDropped?.Contains(entry.Id) == true
        && !Catalog.LocalTables(Format).Any(e => e.Id == entry.Id && NamesEqual(e.Name, entry.Name));

    /// <summary>Register a live <see cref="TableDefObject"/> of this Database so <see cref="TableDefsRefreshed"/> reaches it even across prior relists.</summary>
    internal void TrackTableDef(TableDefObject tableDef) => _heldTableDefs.Add(tableDef);

    /// <summary>Forget a <see cref="TableDefObject"/> at its final COM release.</summary>
    internal void UntrackTableDef(TableDefObject tableDef) => _heldTableDefs.Remove(tableDef);

    /// <summary>
    /// <c>TableDefs.Refresh</c> listed the members again: every live TableDef of this Database whose table another binding
    /// dropped is invalid from now on, with its Fields, Indexes, Index wrappers and fields (3420;
    /// <c>evidence/r-q47-bigint-expr-edges/mh-held-tdf-after-drop-accdb</c> calls 113–143: Name, RecordCount, Attributes,
    /// Fields.Count and Indexes.Count from DAO.TableDef, a field's Name and Type from DAO.Field, OpenRecordset from
    /// DAO.TableDef). Tracking all live wrappers on the Database ensures a prior <c>Refresh()</c> or self-DDL relist
    /// cannot lose a held <see cref="TableDefObject"/> before the post-drop <c>Refresh()</c>.
    /// </summary>
    internal int? TryGetCachedTableDefRowCount(int entryId) =>
        _sessionTableDefRowCounts is not null && _sessionTableDefRowCounts.TryGetValue(entryId, out int count) ? count : null;

    internal void CacheTableDefRowCount(int entryId, int rowCount) =>
        (_sessionTableDefRowCounts ??= [])[entryId] = rowCount;

    internal void InvalidateTableDefRowCount(int entryId) =>
        _sessionTableDefRowCounts?.Remove(entryId);

    /// <summary>
    /// Cached <c>Index.DistinctCount</c> remembered for this open <see cref="DatabaseObject"/> session until
    /// <c>Indexes.Refresh()</c>, <c>TableDefs.Refresh()</c>, index DDL, or <c>Database.Close()</c>
    /// (<c>r-def-cat-txn/fmt-index-growth-ladder</c> 67fe73c02a.a1 #16/#33/#50/#67/#84,
    /// <c>r-q-cursor-dao/index-distinctcount-dml</c> b37dd13cdc.a1 #13-#17).
    /// </summary>
    internal int? TryGetCachedIndexDistinctCount(int entryId, string indexName) =>
        _sessionIndexDistinctCounts is not null
        && _sessionIndexDistinctCounts.TryGetValue(entryId, out Dictionary<string, int>? tableCache)
        && tableCache.TryGetValue(indexName, out int count)
            ? count
            : null;

    internal void CacheIndexDistinctCount(int entryId, string indexName, int count)
    {
        _sessionIndexDistinctCounts ??= [];
        if (!_sessionIndexDistinctCounts.TryGetValue(entryId, out Dictionary<string, int>? tableCache))
        {
            tableCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            _sessionIndexDistinctCounts[entryId] = tableCache;
        }
        tableCache[indexName] = count;
    }

    internal void InvalidateIndexDistinctCounts(int entryId) =>
        _sessionIndexDistinctCounts?.Remove(entryId);

    /// <summary>
    /// Invalidate cached <c>Index.DistinctCount</c> entries only for tables dropped or schema-modified by SQL DDL,
    /// leaving unrelated tables' cached counts intact (<c>evidence/r-sort-3b/dao-index-flags</c> <c>2189da1c72.a1</c>
    /// seq 265 <c>208[0].6</c>: <c>CREATE TABLE DX2..DX7</c> preserves <c>DX1</c>'s cached <c>0</c> from
    /// <c>DX1.Indexes.Append</c>).
    /// </summary>
    private void InvalidateChangedIndexDistinctCounts(CatalogSnapshot before, CatalogSnapshot after)
    {
        if (_sessionIndexDistinctCounts is not { Count: > 0 })
        {
            return;
        }
        foreach (int entryId in _sessionIndexDistinctCounts.Keys.ToArray())
        {
            CatalogEntry? oldEntry = before.LocalTables(Format).FirstOrDefault(e => e.Id == entryId);
            CatalogEntry? newEntry = after.LocalTables(Format).FirstOrDefault(e => e.Id == entryId);
            if (newEntry is null
                || oldEntry is null
                || oldEntry.DateUpdateBits != newEntry.DateUpdateBits
                || !string.Equals(oldEntry.Name, newEntry.Name, StringComparison.OrdinalIgnoreCase))
            {
                _sessionIndexDistinctCounts.Remove(entryId);
            }
        }
    }

    internal void RemoveCachedIndexDistinctCount(int entryId, string indexName)
    {
        if (_sessionIndexDistinctCounts is not null
            && _sessionIndexDistinctCounts.TryGetValue(entryId, out Dictionary<string, int>? tableCache))
        {
            tableCache.Remove(indexName);
        }
    }

    internal void RenameCachedIndexDistinctCount(int entryId, string oldName, string newName)
    {
        if (_sessionIndexDistinctCounts is not null
            && _sessionIndexDistinctCounts.TryGetValue(entryId, out Dictionary<string, int>? tableCache)
            && tableCache.Remove(oldName, out int count))
        {
            tableCache[newName] = count;
        }
    }

    /// <summary>
    /// Verbatim <c>TableDef.Connect</c> string remembered for a linked table appended or refreshed on this open
    /// <see cref="DatabaseObject"/> (<c>r-def-cat-txn/link-accdb-host-mdb-source</c> #15,
    /// <c>r-def-cat-txn/link-keyless-source-updatable</c> #15/#51, <c>r-def-cat-txn/rb-compact-linked-database</c> #18):
    /// ACE persists the resolved full path in <c>MSysObjects.Database</c> (observed on reopen after compact in
    /// <c>rb-compact-linked-database</c> #35) while keeping the session's verbatim Connect string alive across
    /// <c>TableDef</c> release/re-fetch until <c>Database.Close</c>.
    /// </summary>
    internal string? SessionLinkedConnect(int entryId) =>
        _linkedSessionConnects is not null && _linkedSessionConnects.TryGetValue(entryId, out string? connect) ? connect : null;

    internal void SetSessionLinkedConnect(int entryId, string connect) =>
        (_linkedSessionConnects ??= [])[entryId] = connect;

    /// <summary>
    /// Validates the <c>FROM &lt;table&gt;</c> source of <c>SELECT @@IDENTITY AS &lt;alias&gt; FROM &lt;table&gt;</c>
    /// (<c>r-def-expr-sql/expr-nonjet-function-names</c> #546): admits a local single-row table (honoring
    /// <c>dbDenyRead</c> 3008) and refuses missing/non-local sources or row counts other than 1 by name.
    /// </summary>
    internal CallResult? ValidateIdentityFromTable(string fromTable)
    {
        CatalogEntry? entry = Catalog.LocalTables(Format)
            .FirstOrDefault(e => (e.Flags & HiddenFromTableDefs) == 0 && NamesEqual(e.Name, fromTable));
        if (entry is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.IdentityFromSource",
                $"SELECT @@IDENTITY ... FROM '{fromTable}' is only recorded for a local table"));
        }
        if (DenyReadTable(entry.Name) is { } deniedRead)
        {
            return Fail(3008, DaoErrors.TableAlreadyOpenedExclusively(deniedRead));
        }
        RefreshAllConflictInvalidatedPages();
        TableDefinition? table = Definition(entry, out string? defFailure);
        if (table is null)
        {
            return CallResult.Fail(Failure.NotImplemented("SELECT @@IDENTITY FROM table definition: " + defFailure));
        }
        PageSource source = new(Cache, _workspace.Transactions);
        using TableCursor? cursor = TableCursor.Open(source, Format, table, OverlayExtentPages, (ulong)entry.Id, out TraversalFailure? traversal);
        if (cursor is null)
        {
            return MapTraversalFailure(traversal, "OpenRecordset SELECT @@IDENTITY FROM table: ");
        }
        int rowCount = 0;
        if (!cursor.Eof)
        {
            rowCount = 1;
            if (cursor.MoveNext() == MoveOutcome.Moved)
            {
                rowCount = 2;
            }
        }
        _workspace.Transactions.EndLazyBurst(Cache);
        EnsureReadOnlyFirstView();
        if (rowCount != 1)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.IdentityFromRowCount",
                $"SELECT @@IDENTITY ... FROM '{fromTable}' with {(rowCount == 0 ? "0 rows" : "more than 1 row")} is not recorded (only single-row tables are recorded)"));
        }
        return null;
    }

    private void TableDefsRefreshed(IReadOnlyList<(string Name, DaoObject Wrapper)> held)
    {
        // qualified.md (r-q19-growth-open, r-def-cat-txn/fmt-index-growth-ladder):
        // TableDefs.Refresh clears cached TableDef.RecordCount and Index.DistinctCount so the next read sees live counts.
        _sessionTableDefRowCounts?.Clear();
        _sessionIndexDistinctCounts?.Clear();
        _sessionTableDefFields?.Clear();
        _unrefreshedAppendedComplexFields?.Clear();
        // r-fix-cat-txn/link-relink-bad-targets-own-link call 23: TableDefs.Refresh clears session linked-Connect overrides so re-fetched TableDefs read canonical catalog Connect.
        _linkedSessionConnects?.Clear();
        HashSet<TableDefObject>? visited = null;
        foreach (TableDefObject t in _heldTableDefs.ToArray())
        {
            (visited ??= new HashSet<TableDefObject>(ReferenceEqualityComparer.Instance)).Add(t);
            if (DroppedByPeer(t.Entry) || t.LocallyDropped)
            {
                t.InvalidateDropped();
            }
            else if (!t.Invalid)
            {
                t.RebindOrRefreshDefinition();
            }
        }
        foreach ((_, DaoObject wrapper) in held)
        {
            TableDefObject? t = wrapper as TableDefObject ?? (wrapper as NewTableDefObject)?.AttachedTableDef;
            if (t is not null && (visited is null || visited.Add(t)))
            {
                if (DroppedByPeer(t.Entry) || t.LocallyDropped)
                {
                    t.InvalidateDropped();
                }
                else if (!t.Invalid)
                {
                    t.RebindOrRefreshDefinition();
                }
            }
        }
    }

    private void ClearQueryCaches()
    {
        _queries = null;
        _queriesFailure = null;
        _queriesCatalog = null;
        _queryIndexCatalog = null;
        _queryEntryByKey = null;
        _queryIndexHasSpecialChars = false;
    }

    private void OnCatalogReloaded()
    {
        _pendingDeferredCatalog = null;
        ClearQueryCaches();
        // _tableDefs is intentionally not relisted here: SQL DDL (CREATE/DROP TABLE via Database.Execute) leaves a
        // previously fetched TableDefs collection stale until Refresh() (r-dao-1-err-1/coll-mutation-refresh #11-18,
        // r-q2-cursor-dao/enum-mutation-add-during-walk, r-q2-cursor-dao/enum-mutation-remove-during-walk).
        // DAO TableDefs.Append relists _tableDefs explicitly in AppendTableDef.
        // _relations is intentionally not relisted here: a previously fetched Relations stays stale across SQL DDL
        // until Refresh (r-def-cat-txn/cat-drop-table-in-relation #44-45, #140, #188-189: Count stays 3 without
        // Refresh; r-fix-cat-txn/cat-drop-table-in-relation #46-48, #159, #205-207: Refresh updates Count to 2).
        // _session.SchemaPublished clears the cached MSysRelationships list so Relations.Refresh() (or a first fetch
        // of db.Relations after DDL, r-ddl-limits/accdb-fk-alter #69-70) reads the updated Type 8 relationships.
        _sql?.Forget();
        SqlSchemaGeneration++;
    }

    /// <summary>
    /// The saved queries (II-06 §8), read from the current catalog and overlaid with any pending deferred
    /// <c>MSysObjects.Flags</c> commit queued in <see cref="TransactionCoordinator"/> so freshly created non-SELECT
    /// queries expose their true <see cref="QueryFamily"/> before the deferred 5th commit publishes.
    /// </summary>
    public QueryCatalog? Queries
    {
        get
        {
            CatalogSnapshot currentCatalog = Catalog;
            if (!ReferenceEquals(_queriesCatalog, currentCatalog))
            {
                _queries = null;
                _queriesFailure = null;
                _queriesCatalog = currentCatalog;
            }
            if (_queries is null && _queriesFailure is null)
            {
                PrivateOverlay? overlay = HasActiveOverlaySchema ? _workspace.Transactions.OverlayOf(Cache) : null;
                ulong extent = HasActiveOverlaySchema ? OverlayExtentPages : PageCount;
                QueryCatalog? read = QueryCatalog.Read(Cache, Format, currentCatalog, extent, out _queriesFailure, overlay);
                if (read is not null
                    && _workspace.Transactions.TryPeekDeferredCatalogCommit(Cache, out DeferredCatalogCommit? pending)
                    && pending is { Kind: DeferredCatalogCommitKind.QueryDef, PendingQueryObjectId: int pendingId, PendingQueryFlags: int pendingFlags })
                {
                    read = read.WithPendingFamily(pendingId, (QueryFamily)(pendingFlags & 0xF0));
                }
                _queries = read;
            }
            return _queries;
        }
    }

    /// <summary>
    /// QueryDefs: the saved queries in name order at first fetch (r-cat-1/querydefs: QAlias, QAppend, … QUpdate),
    /// with queries created later in the same session appended at the end (r-dao-1-err-1/draft-querydef [65]-[79]).
    /// One collection object per Database.
    /// </summary>
    private CallResult QueryDefsCollection()
    {
        if (EnsureQueryDefsCollection(out string? failure) is not { } queryDefs)
        {
            return failure!.StartsWith("NotModelled.SortOrder:", StringComparison.Ordinal)
                ? CallResult.Fail(Failure.NotModelled("NotModelled.SortOrder", failure["NotModelled.SortOrder:".Length..].TrimStart()))
                : CallResult.Fail(Failure.NotImplemented(failure));
        }
        return Object(queryDefs);
    }

    private DefinitionCollection? EnsureQueryDefsCollection(out string? failure)
    {
        failure = null;
        if (_queryDefs is null)
        {
            (IReadOnlyList<string> names, Func<DefinitionCollection, int, DaoObject> make, string? memberFailure) = QueryDefsMembership();
            if (memberFailure is not null)
            {
                failure = memberFailure;
                return null;
            }
            _queryOrder = [.. names];
            _queryDefs = new DefinitionCollection(DaoTypes.QueryDefs, "DAO.QueryDefs", this, names, make, holdsDatabase: false)
            {
                Appender = static (c, arg) => c.Database.AppendQueryDef(c, arg),
                Deleter = static (c, arg) => c.Database.DeleteQueryDef(c, arg),
                Membership = QueryDefsMembership,
                BeforeRead = static c => c.Database.RefreshIfPageTimeoutExpired(),
                BeforeRefresh = static c => c.Database.RefreshIfPageTimeoutExpired(),
                PreserveHeldByName = true,
                Refreshed = static (c, held) => c.Database.QueryDefsRefreshed(held),
                ClosedSource = "DAO.Database",
                ObjectIndexFailure = (3421, DaoErrors.ConversionError), // r-q-cursor-dao/errorder-dispatch-ordinal-by-collection call 18
            };
            if (_pendingCreatedQueryDefs.Count > 0)
            {
                foreach ((int _, WeakReference<QueryDefObject> weakQd) in _pendingCreatedQueryDefs)
                {
                    if (weakQd.TryGetTarget(out QueryDefObject? pendingQd)
                        && !pendingQd.IsReleased
                        && !pendingQd.Invalid
                        && pendingQd.ObjectId is not null
                        && _queryDefs.ContainsName(pendingQd.SavedName))
                    {
                        pendingQd.AttachCollectionOwner(_queryDefs);
                        _queryDefs.RegisterHeld(pendingQd.SavedName, pendingQd);
                    }
                }
                _pendingCreatedQueryDefs.Clear();
            }
        }
        return _queryDefs;
    }

    private void QueryDefsRefreshed(IReadOnlyList<(string Name, DaoObject Wrapper)> held)
    {
        if (Queries is not { } catalog)
        {
            return;
        }
        if (_pendingExternallyDeletedQueryDefs is { Count: > 0 } pendingDeleted)
        {
            foreach (WeakReference<QueryDefObject> weakQd in pendingDeleted)
            {
                if (weakQd.TryGetTarget(out QueryDefObject? qd)
                    && qd.Mode == QueryDefMode.Saved
                    && !catalog.Queries.Any(q => NamesEqual(q.Name, qd.SavedName)))
                {
                    qd.MarkDeleted();
                }
            }
            pendingDeleted.Clear();
        }
        foreach ((_, DaoObject wrapper) in held)
        {
            if (wrapper is QueryDefObject qd
                && qd.Mode == QueryDefMode.Saved
                && qd.CatalogEpoch != ExternalCatalogEpoch)
            {
                if (catalog.Queries.FirstOrDefault(q => NamesEqual(q.Name, qd.SavedName)) is { } current)
                {
                    if (qd.ObjectId is int oldId)
                    {
                        _sessionSavedSqlOverrides.Remove(oldId);
                        _sessionQueryTypeOverrides.Remove(oldId);
                    }
                    _sessionSavedSqlOverrides.Remove(current.Entry.Id);
                    _sessionQueryTypeOverrides.Remove(current.Entry.Id);
                    qd.RebindAfterRefresh(current, ExternalCatalogEpoch);
                }
                else
                {
                    qd.MarkDeleted();
                }
            }
        }
    }

    internal void ForgetPendingQueryDef(int objectId, QueryDefObject qd)
    {
        if (_pendingCreatedQueryDefs.TryGetValue(objectId, out WeakReference<QueryDefObject>? existing)
            && (!existing.TryGetTarget(out QueryDefObject? target) || ReferenceEquals(target, qd)))
        {
            _pendingCreatedQueryDefs.Remove(objectId);
        }
    }

    private (IReadOnlyList<string> Names, Func<DefinitionCollection, int, DaoObject> Make, string? Failure) QueryDefsMembership()
    {
        if (Queries is not { } catalog)
        {
            return ([], static (_, _) => throw new InvalidOperationException(), "QueryDefs when MSysQueries cannot be read: " + _queriesFailure);
        }
        if (!TrySortByNameOrder(catalog.Queries, static q => q.Name, out SavedQuery[] sortedQueries, out string? sortFailure))
        {
            return ([], static (_, _) => throw new InvalidOperationException(), sortFailure);
        }
        SavedQuery[] ordered;
        if (_queryOrder is { } existingOrder)
        {
            var byName = new Dictionary<string, SavedQuery>(catalog.Queries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (SavedQuery q in catalog.Queries)
            {
                byName.TryAdd(q.Name, q);
            }
            List<SavedQuery> list = new(catalog.Queries.Count);
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (string name in existingOrder)
            {
                if (byName.TryGetValue(name, out SavedQuery? q) && seen.Add(q.Name))
                {
                    list.Add(q);
                }
            }
            foreach (SavedQuery q in sortedQueries)
            {
                if (seen.Add(q.Name))
                {
                    list.Add(q);
                }
            }
            ordered = [.. list];
            if (_workspace.Transactions.Depth > 0)
            {
                SnapshotQueryOrderForTxn(_workspace.Transactions.Frames[^1]);
            }
            _queryOrder = [.. ordered.Select(q => q.Name)];
        }
        else
        {
            ordered = sortedQueries;
        }
        return ([.. ordered.Select(q => q.Name)], (c, i) =>
        {
            SavedQuery q = ordered[i];
            int? typeOverride = _sessionQueryTypeOverrides.TryGetValue(q.Entry.Id, out int t) ? t : null;
            string? sqlOverride = _sessionSavedSqlOverrides.TryGetValue(q.Entry.Id, out string? s) ? s : null;
            return new QueryDefObject(c, this, q, sessionTypeOverride: typeOverride, savedSqlOverride: sqlOverride);
        }, null);
    }

    /// <summary>
    /// Database.CreateQueryDef(Name, SQLText) (W-07/saved-definition, stretch 1; qualified.md R-CAT-1 CAT-Q r-q39;
    /// r-dao-1-err-1/draft-querydef, r-cat-1/temporary-querydef, r-cat-1b/qd-create-invalid-sql):
    /// omitted Name -> Draft (<c>Name=""</c>, no bytes until <c>QueryDefs.Append</c>);
    /// empty Name (<c>""</c>) -> Temporary (<c>Name="#Temporary QueryDef#"</c>, no bytes);
    /// non-empty Name -> compiles SQL, writes catalog + MSysQueries immediately, updates QueryDefs, returns saved QueryDef.
    /// </summary>
    private CallResult CreateQueryDef(nint nameArg, nint sqlArg)
    {
        bool nameOmitted = IsOmittedVariant(nameArg);
        bool sqlOmitted = IsOmittedVariant(sqlArg);
        string sql = "";
        if (!sqlOmitted && !QueryDefObject.TryReadText(sqlArg, out sql))
        {
            return Fail(3421, DaoErrors.ConversionError);
        }

        if (nameOmitted)
        {
            var draft = new QueryDefObject(this, QueryDefMode.Draft, sql);
            CallResult draftResult = Object(draft);
            draft.Release();
            return draftResult;
        }

        if (!QueryDefObject.TryReadText(nameArg, out string name))
        {
            return Fail(3421, DaoErrors.ConversionError);
        }
        int nameNul = name.IndexOf('\0', StringComparison.Ordinal);
        if (nameNul >= 0)
        {
            // evidence/r-def-expr-sql/sql-querydef-names (2af3791a03.a1 call 126): CreateQueryDef("q\0q", ...)
            // decodes the BSTR name with LPCWSTR NUL truncation -> "q" (colliding with existing "q " -> DAO 3012).
            name = name[..nameNul];
        }

        if (name.Length == 0)
        {
            int nul = sql.IndexOf('\0', StringComparison.Ordinal);
            int effectiveSqlLength = nul >= 0 ? nul : sql.Length;
            if (effectiveSqlLength >= 65534)
            {
                // r-sql-1/b-limit-length calls 116, 141, 166, 191; r-q-expr-sql/sqlb-limit-length call 40:
                // CreateQueryDef("", longSql) at >= 65534 chars fails DAO 3035 ("System resource exceeded.")
                // from DAO.Database with HelpFile=null, HelpContext=-1 (0xFFFFFFFF), and no IErrorInfo.
                return CallResult.Fail(Failure.Dao(3035, Source, DaoErrors.SystemResourceExceeded) with { HelpFile = null, HelpContext = unchecked((int)0xFFFFFFFF) });
            }
            // r-sql-13b/top-parameter-forms calls 5, 29, 53, 77, 101: temporary CreateQueryDef("", sql) validates
            // SELECT TOP <parameter> forms and fails 3141 from DAO.Database without IErrorInfo.
            if (sql.Length > 0 && sql.Contains("TOP", StringComparison.OrdinalIgnoreCase))
            {
                using SelectSyntax? parsed = SqlParser.Parse(sql, out SqlFailure? parseFailure);
                if (parsed is null && parseFailure is { IsNotModelled: false, Number: 3141 })
                {
                    return Fail(parseFailure.Number, parseFailure.Message);
                }
            }
            // r-wire/create-param #480, r-wire/param-select-money-date-bool-decimal #217,
            // r-sql-13b/params-declaration-syntax #5, #13, #21, #29, #37, #53, #93:
            // temporary CreateQueryDef("", sql) validates PARAMETERS declarations (and trailing PARAMETERS in FROM)
            // and fails 3139, 3129, or 3131 from DAO.Database without IErrorInfo.
            if (sql.Length > 0 && ContainsSqlWord(sql, "PARAMETERS"))
            {
                if (ActionParser.IsAction(sql))
                {
                    using ActionSyntax? parsedAction = ActionParser.Parse(sql, out SqlFailure? actionFailure);
                    if (parsedAction is null && actionFailure is { IsNotModelled: false, Number: 3139 or 3129 or 3131 })
                    {
                        return Fail(actionFailure.Number, actionFailure.Message);
                    }
                }
                else
                {
                    using SelectSyntax? parsed = SqlParser.Parse(sql, out SqlFailure? parseFailure);
                    if (parsed is null && parseFailure is { IsNotModelled: false, Number: 3139 or 3129 or 3131 })
                    {
                        return Fail(parseFailure.Number, parseFailure.Message);
                    }
                }
            }
            // r-sql-13b/params-positions call 197: temporary CreateQueryDef("", sql) validates JOIN ... ON expressions
            // and fails 3296 ("JOIN expression not supported.") from DAO.Database without IErrorInfo while keeping
            // missing-table binding (3078) deferred to OpenRecordset.
            if (sql.Length > 0 && ContainsSqlWord(sql, "JOIN") && !ActionParser.IsAction(sql))
            {
                using BoundSelect? bound = BoundSelect.Prepare(sql, Sql, out SqlFailure? bindFailure);
                if (bound is null && bindFailure is { IsNotModelled: false, Number: 3296 })
                {
                    return Fail(bindFailure.Number, bindFailure.Message);
                }
            }
            var temp = new QueryDefObject(this, QueryDefMode.Temporary, sql);
            CallResult tempResult = Object(temp);
            temp.Release();
            return tempResult;
        }

        if (sqlOmitted)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CreateQueryDefOmittedSql", "Database.CreateQueryDef(name) with omitted SQLText (not recorded)"));
        }

        CallResult persist = PersistQueryDef(name, sql, connect: null, existingDraft: null, out QueryDefObject? saved);
        if (persist.Failure is not null)
        {
            return persist;
        }
        CallResult result = Object(saved!);
        saved!.Release();
        return result;
    }

    /// <summary>
    /// QueryDefs.Append(Object) (W-07/saved-definition; r-dao-1-err-1/draft-querydef, r-cat-1/temporary-querydef,
    /// r-q39-querydef-bytes/draft-append-accdb, passthrough-accdb):
    /// appending a temporary QueryDef fails 3219 from DAO.QueryDefs; appending a draft writes the exact same bytes as
    /// named CreateQueryDef and transitions that exact COM instance to Saved state.
    /// </summary>
    public CallResult AppendQueryDef(DefinitionCollection queryDefs, nint arg)
    {
        if (Args.ObjectOf<QueryDefObject>(arg) is not { } qd)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDefs.Append of an argument that is not a CalcDb QueryDef"));
        }
        if (qd.Mode == QueryDefMode.Temporary)
        {
            // r-dao-1-err-1/draft-querydef [54]-[60], r-cat-1/temporary-querydef [49]: 3219 from DAO.QueryDefs.
            return queryDefs.Fail(3219, DaoErrors.InvalidOperation);
        }
        if (qd.Mode == QueryDefMode.Saved)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDefs.Append of an already-saved QueryDef (not recorded)"));
        }
        return PersistQueryDef(qd.DraftName, qd.DraftSql, string.IsNullOrEmpty(qd.DraftConnect) ? null : qd.DraftConnect, existingDraft: qd, out _);
    }

    /// <summary>
    /// QueryDef.SQL put on a saved QueryDef (W-07/saved-definition, stretch 2; qualified.md R-CAT-1 CAT-Q r-q39;
    /// evidence/r-q39-querydef-bytes/sql-put-accdb, sql-put-mdb, sql-put-type-change-accdb;
    /// r-cat-1/held-sql-replace, r-dao-1-err-1/query-sql-rewrite, r-cat-1b/qd-sql-change-type-tracking,
    /// r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb).
    /// </summary>
    internal CallResult UpdateQueryDefSql(QueryDefObject queryDef, SavedQuery existing, string sql)
    {
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.SQL put on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("QueryDef.SQL put");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.SQL put inside BeginTrans is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"));
        }
        string? compileConnect = null;
        if (existing.Family == QueryFamily.PassThrough)
        {
            if (Profile.Format == FileFormat.Jet4)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryDefSqlPutPassThroughMdb",
                    "QueryDef.SQL put on a saved Jet 4 MDB pass-through query is not recorded (only ACCDB is recorded in evidence/r-q45-querydef-stream-rollback/qd-sql-put-passthrough-accdb)"));
            }
            if (workspace.IsExclusiveSession(Cache))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryDefSqlPutPassThroughExclusive",
                    "QueryDef.SQL put on a saved pass-through query in an exclusive session is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-put-passthrough-accdb)"));
            }
            if (existing.TypeRow?.Name1 is not { Length: > 0 } existingConnect)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryDefSqlPutPassThroughConnect",
                    "QueryDef.SQL put on a saved pass-through query without a stored Connect string is not recorded"));
            }
            if (!IsLeadingSelectKeyword(sql))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryDefSqlPutPassThroughNonSelect",
                    "QueryDef.SQL put with non-SELECT SQL on a saved pass-through query is not recorded (qualified.md R-CAT-1 CAT-Q r-q45 Open; evidence/r-q45-querydef-stream-rollback/qd-sql-put-passthrough-accdb)"));
            }
            compileConnect = existingConnect;
        }
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql, connect: compileConnect);
        if (!compiled.Succeeded)
        {
            SqlFailure f = compiled.Failure!;
            return f.IsNotModelled
                ? CallResult.Fail(Failure.NotModelled(f.NotModelled!, f.Message))
                : CallResult.Fail(Failure.Dao(f.Number, "DAO.QueryDef", f.Message));
        }
        if (compiled.Rows!.Any(static r => r.Attribute == QueryAttributes.Parameter && r.Flag is 19 or 20))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefSqlPutParameterType",
                "QueryDef.SQL put with PARAMETERS BigInt (19) or DateTime2 (20) (only ACCDB CreateQueryDef is recorded in r-q47-bigint-expr-edges and r-q49-dt2-draftprops)"));
        }
        if (HasAccdbOnlyCreateQueryDefShape(compiled, out string? accdbOnlySqlPutRefusalName, out string? accdbOnlySqlPutRefusalDetail))
        {
            return CallResult.Fail(Failure.NotModelled(accdbOnlySqlPutRefusalName!, "QueryDef.SQL put: " + accdbOnlySqlPutRefusalDetail));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.SQL put: " + writerFailure));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        var request = new UpdateQueryDefSqlRequest(existing.Name, compiled.Family, compiled.Rows!);
        SchemaOutcome outcome = RunSchemaWithAutoSealRetry(workspace, writer, w => w.UpdateQueryDefSql(workspace, request, nowBits), "QueryDef.SQL put", out CallResult? autoSealFail);
        if (autoSealFail is { } sealFail)
        {
            return sealFail;
        }
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3265 => CallResult.Fail(Failure.Dao(3265, "DAO.QueryDef", DaoErrors.ItemNotFound)),
                _ => CallResult.Fail(Failure.NotImplemented("QueryDef.SQL put: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } stale)
        {
            return CallResult.Fail(Failure.NotImplemented(stale));
        }
        if (accepted.Error is { } error)
        {
            return EditPublication.Published(error);
        }
        if (accepted.Open != MutationOpen.None)
        {
            return EditPublication.Open(accepted.Open, accepted.Detail);
        }
        Engine.IdleCalledForDeferredQueryDef = false;

        if (Queries?.Queries.FirstOrDefault(q => q.Entry.Id == existing.Entry.Id) is not { } updatedQuery)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.SQL put published the query, but it could not be read back from MSysQueries: " + _queriesFailure));
        }

        int? priorType = queryDef.SessionTypeOverride ?? (existing.Family is { } oldFamily ? (int)oldFamily : null);
        if (priorType is int sessionType)
        {
            _sessionQueryTypeOverrides.TryAdd(existing.Entry.Id, sessionType);
        }
        _sessionSavedSqlOverrides[existing.Entry.Id] = sql;
        SqlSchemaGeneration++;
        queryDef.ApplySavedSqlUpdate(updatedQuery, sql);
        _queryDefs?.Relist();
        return CallResult.Nothing;
    }

    /// <summary>
    /// DAO <c>QueryDef.Name</c> put on a saved query (R-CAT-1 CAT-Q, W-07;
    /// <c>evidence/r-q56-dao-ddl-props/rename-qd-bytes-accdb</c>,
    /// <c>evidence/r-cat-1/held-querydef-lifetime</c>,
    /// <c>evidence/r-cat-1b/rename-query-dependent-query</c>): renames the MSysObjects row through
    /// <see cref="SchemaWriter.RenameQueryDef"/>, preserves held <see cref="QueryDefObject"/> identity and
    /// <c>QueryDefs</c> ordinal order, and leaves dependent query SQL text unmodified.
    /// </summary>
    internal CallResult RenameQueryDef(QueryDefObject queryDef, SavedQuery existing, string newName)
    {
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Name put on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("QueryDef.Name put");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Name put inside BeginTrans is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"));
        }
        if (Profile.IsAce && !workspace.IsExclusiveSession(Cache) && newName.Length > 0 && !SchemaWriter.IsValidName(newName))
        {
            // r-q60-ready-gate/rename-variants-and-enum-mutation-accdb call 75: qd.Name("Bad.Query") -> DAO 3125 from DAO.QueryDef.
            return CallResult.Fail(Failure.Dao(3125, "DAO.QueryDef", DaoErrors.InvalidName(newName)));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Name put: " + writerFailure));
        }
        if (SchemaWriter.IsValidName(newName)
            && newName.Length <= 64
            && !SchemaWriter.TablesContainerNamesEqual(existing.Name, newName)
            && !Catalog.Entries.Any(e => e.ParentId == Catalog.TablesContainer && SchemaWriter.TablesContainerNamesEqual(e.Name, newName))
            && FlushPendingDeferredQueryDefForSchemaWrite() is { } deferredOpen)
        {
            return deferredOpen;
        }

        ulong dateUpdateBits = existing.Entry.DateUpdateBits ?? SchemaWriter.DateBits(DateTime.Now);
        SchemaOutcome outcome = writer.RenameQueryDef(
            workspace,
            new RenameQueryDefRequest(existing.Name, newName, SchemaRoute.Dao),
            dateUpdateBits);
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Name put: " + refused.NotWritten));
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } stale)
        {
            return CallResult.Fail(Failure.NotImplemented(stale));
        }
        if (accepted.Error is { } error)
        {
            return EditPublication.Published(error);
        }
        if (accepted.Open != MutationOpen.None)
        {
            return EditPublication.Open(accepted.Open, accepted.Detail);
        }
        Engine.IdleCalledForDeferredQueryDef = false;

        if (Queries?.Queries.FirstOrDefault(q => q.Entry.Id == existing.Entry.Id) is not { } updatedQuery)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Name put published the query, but it could not be read back from MSysQueries: " + _queriesFailure));
        }

        if (_queryOrder is not null)
        {
            for (int i = 0; i < _queryOrder.Count; i++)
            {
                if (string.Equals(_queryOrder[i], existing.Name, StringComparison.OrdinalIgnoreCase))
                {
                    _queryOrder[i] = updatedQuery.Name;
                    break;
                }
            }
        }

        if (_queryDefs?.FindHeld(existing.Name) is QueryDefObject held && !ReferenceEquals(held, queryDef))
        {
            held.ApplyRename(updatedQuery);
        }
        queryDef.ApplyRename(updatedQuery);
        SqlSchemaGeneration++;
        _queryDefs?.Relist(renamed: (existing.Name, updatedQuery.Name));
        return CallResult.Nothing;
    }

    /// <summary>
    /// QueryDefs.Delete(Name) on a saved QueryDef (W-07/saved-definition, stretch 2; qualified.md R-CAT-1 CAT-Q r-q39;
    /// evidence/r-q39-querydef-bytes/delete-querydef-accdb, delete-querydef-mdb, delete-then-create-accdb;
    /// r-cat-1/held-querydef-lifetime, r-def-cursor-dao/err-held-querydef-after-delete).
    /// </summary>
    public CallResult DeleteQueryDef(DefinitionCollection queryDefs, nint arg)
    {
        if (!QueryDefObject.TryReadText(arg, out string name))
        {
            return queryDefs.Fail(3421, DaoErrors.ConversionError);
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDefs.Delete on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("QueryDefs.Delete");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 1)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDefs.Delete inside nested BeginTrans (depth > 1) is not recorded"));
        }
        CatalogEntry? entry = Catalog.Entries.FirstOrDefault(e =>
            e.Type == this.Format.Catalog.QueryObjectType
            && e.ParentId == Catalog.TablesContainer
            && SchemaWriter.TablesContainerNamesEqual(e.Name, name));
        if (entry is null)
        {
            return queryDefs.Fail(3265, DaoErrors.ItemNotFound);
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDefs.Delete: " + writerFailure));
        }
        SchemaOutcome outcome = writer.DeleteQueryDef(workspace, entry.Name, out int deletedObjectId);
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3265 => queryDefs.Fail(3265, DaoErrors.ItemNotFound),
                _ => CallResult.Fail(Failure.NotImplemented("QueryDefs.Delete: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (workspace.Depth == 0 && outcome.PublishedAny)
        {
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
        }
        else if (workspace.Depth > 0 && accepted.Accepted)
        {
            ClearSameWorkspaceOverlaySchemaCaches();
        }
        if (accepted.Error is { } error)
        {
            return EditPublication.Published(error);
        }
        if (accepted.Open != MutationOpen.None)
        {
            return EditPublication.Open(accepted.Open, accepted.Detail);
        }
        Engine.IdleCalledForDeferredQueryDef = false;

        if (queryDefs.FindHeld(entry.Name) is QueryDefObject held)
        {
            held.MarkDeleted();
        }
        int? savedTypeOverride = _sessionQueryTypeOverrides.TryGetValue(deletedObjectId, out int tov) ? tov : null;
        string? savedSqlOverride = _sessionSavedSqlOverrides.TryGetValue(deletedObjectId, out string? sov) ? sov : null;
        _sessionQueryTypeOverrides.Remove(deletedObjectId);
        _sessionSavedSqlOverrides.Remove(deletedObjectId);
        SqlSchemaGeneration++;
        if (workspace.Depth == 0)
        {
            _queryOrder?.RemoveAll(n => string.Equals(n, entry.Name, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            // BUG-CRB-059 (II-12 §§16, 20; R-TXN-1 TXN-NEST; evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb,
            // evidence/r-q60-ready-gate/querydef-delete-shared-lvprop-accdb): snapshot pre-mutation _queryOrder and session
            // overrides per ExplicitFrame so Rollback reverts uncommitted order drift cleanly before explicit Refresh().
            Isam.Transactions.ExplicitFrame txnFrame = workspace.Frames[^1];
            SnapshotQueryOrderForTxn(txnFrame);
            (_pendingTxnQueryDeletes ??= []).Add(new PendingTxnQueryDelete(
                txnFrame,
                entry.Name,
                deletedObjectId,
                savedTypeOverride,
                savedSqlOverride));
        }
        queryDefs.Relist();
        return CallResult.Nothing;
    }

    private CallResult PersistQueryDef(string name, string sql, string? connect, QueryDefObject? existingDraft, out QueryDefObject? created)
    {
        created = null;
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateQueryDef on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("CreateQueryDef");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateQueryDef inside BeginTrans is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"));
        }
        if (!SchemaWriter.IsValidName(name))
        {
            return name.Length > 0
                ? CallResult.Fail(Failure.Dao(3125, "DAO.QueryDefs", DaoErrors.InvalidName(name)))
                : CallResult.Fail(Failure.NotImplemented("CreateQueryDef / QueryDefs.Append with an empty name (not recorded)"));
        }
        if (name.Length > 64)
        {
            // evidence/r-def-expr-sql/sql-querydef-names (2af3791a03.a1 call 105): CreateQueryDef with a 65-char name
            // fails DAO 3125 from DAO.Database (not DAO.QueryDefs) with no IErrorInfo; QueryDefs.Append of a >64-char
            // draft remains unrecorded.
            return existingDraft is null
                ? Fail(3125, DaoErrors.InvalidName(name))
                : CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefNameOver64", "QueryDefs.Append with a name longer than 64 characters (not recorded for QueryDefs.Append)"));
        }
        // Check duplicate name in TablesContainer (tables or queries, trailing spaces ignored, FormC composed, case-insensitive,
        // and database collation equal such as zero-weight astral surrogate pairs matching "q ":
        // r-dao-1-err-1/draft-querydef [16]-[22], r-cat-1/names [204]/[210], r-fix-expr-sql/querydef-name-space-then-plain [43],
        // r-def-expr-sql/sql-querydef-names [119]/[122]).
        if (Catalog.Entries.Any(e => e.ParentId == Catalog.TablesContainer && TablesContainerEntryMatches(e.Name, name)))
        {
            return CallResult.Fail(Failure.Dao(3012, "DAO.QueryDefs", DaoErrors.ObjectExists(name)));
        }

        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql, connect);
        if (!compiled.Succeeded)
        {
            SqlFailure f = compiled.Failure!;
            return f.IsNotModelled
                ? CallResult.Fail(Failure.NotModelled(f.NotModelled!, f.Message))
                : CallResult.Fail(Failure.Dao(f.Number, "DAO.QueryDefs", f.Message));
        }
        if (Profile.Format == FileFormat.Jet4
            && compiled.Rows!.Any(static r => r.Attribute == QueryAttributes.Parameter && r.Flag is 19 or 20))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefParameterTypeMdb",
                "CreateQueryDef with PARAMETERS BigInt (19) or DateTime2 (20) on Jet 4 MDB (only ACCDB is recorded in r-q47-bigint-expr-edges and r-q49-dt2-draftprops)"));
        }
        if (Profile.Format == FileFormat.Jet4
            && HasAccdbOnlyCreateQueryDefShape(compiled, out string? accdbOnlyMdbRefusalName, out string? accdbOnlyMdbRefusalDetail))
        {
            return CallResult.Fail(Failure.NotModelled(accdbOnlyMdbRefusalName! + "Mdb", "CreateQueryDef on Jet 4 MDB: " + accdbOnlyMdbRefusalDetail));
        }

        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateQueryDef: " + writerFailure));
        }

        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        var request = new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!);
        int createdObjectId = 0;
        SchemaOutcome outcome = RunSchemaWithAutoSealRetry(
            workspace,
            writer,
            w => w.CreateQueryDef(workspace, request, nowBits, nowBits, out createdObjectId),
            "CreateQueryDef",
            out CallResult? autoSealFail);
        if (autoSealFail is { } sealFail)
        {
            return sealFail;
        }
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3012 => CallResult.Fail(Failure.Dao(3012, "DAO.QueryDefs", DaoErrors.ObjectExists(name))),
                3125 when name.Length > 0 => CallResult.Fail(Failure.Dao(3125, "DAO.QueryDefs", DaoErrors.InvalidName(name))),
                _ => CallResult.Fail(Failure.NotImplemented("CreateQueryDef: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } stale)
        {
            return CallResult.Fail(Failure.NotImplemented(stale));
        }
        if (accepted.Error is { } error)
        {
            return EditPublication.Published(error);
        }
        if (accepted.Open != MutationOpen.None)
        {
            return EditPublication.Open(accepted.Open, accepted.Detail);
        }
        Engine.IdleCalledForDeferredQueryDef = false;

        if (Queries?.Queries.FirstOrDefault(q => q.Entry.Id == createdObjectId) is not { } savedQuery)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateQueryDef published the query, but it could not be read back from MSysQueries: " + _queriesFailure));
        }

        // evidence/r-q-fmt-sort/query-props-accdb (06338a8d15.a1 calls 51..53, 63, 65[4].0..1):
        // The returned/appended QueryDef wrapper keeps Type = 0 via its own _sessionTypeOverride while held
        // (r-cat-1b/qd-view-*), but once released, a fresh QueryDef materialized from db.QueryDefs in the same
        // session reads the saved query's true MSysQueries family (e.g. 48 dbQUpdate for Q5).
        _sessionQueryTypeOverrides.Remove(savedQuery.Entry.Id);
        _sessionSavedSqlOverrides.Remove(savedQuery.Entry.Id);
        SqlSchemaGeneration++;
        if (_queryDefs is not null)
        {
            if (_queryOrder is not null && !_queryOrder.Contains(savedQuery.Name, StringComparer.OrdinalIgnoreCase))
            {
                _queryOrder.Add(savedQuery.Name);
            }
            _queryDefs.Relist();
        }

        if (existingDraft is not null)
        {
            existingDraft.TransitionToSaved(_queryDefs, savedQuery);
            _queryDefs?.RegisterHeld(savedQuery.Name, existingDraft);
            created = existingDraft;
        }
        else
        {
            created = new QueryDefObject(_queryDefs, this, savedQuery, createdInSession: true);
            _queryDefs?.RegisterHeld(savedQuery.Name, created);
        }
        if (_queryDefs is null)
        {
            _pendingCreatedQueryDefs[savedQuery.Entry.Id] = new WeakReference<QueryDefObject>(created);
        }
        return CallResult.Nothing;
    }

    private static bool IsOmittedVariant(nint arg)
    {
        if (arg == 0)
        {
            return true;
        }
        CalcDb.Foundation.VarType vt = Args.TypeOf(arg);
        return vt == CalcDb.Foundation.VarType.Error && unchecked((uint)Args.Cell(arg)->Int64) == 0x80020004u;
    }

    /// <summary>Containers: the catalog's container rows under the top-level parent, in name order (DAO-META: Databases, Relationships, Tables).</summary>
    private DefinitionCollection ContainersCollection()
    {
        if (_containers is null)
        {
            CatalogEntry[] containers = [.. Catalog.Entries.Where(e => e.ParentId == Format.Catalog.TopLevelParent).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
            _containers = new DefinitionCollection(DaoTypes.Containers, "DAO.Containers", this, [.. containers.Select(c => c.Name)], (c, i) => new ContainerObject(c, containers[i]), holdsDatabase: false)
            {
                ClosedSource = "DAO.Database", // 3420 after Close from the owner (r-dao-1-err-1/life-database-workspace-close)
            };
        }
        return _containers;
    }

    /// <summary>
    /// Relations: MSysRelationships in name order (r-dao-1b/relation-members-each: FK_Grand, RelMain). One collection
    /// per Database; stays as last read across SQL DDL until Refresh reloads it from the current MSysRelationships
    /// (r-def-cat-txn/cat-drop-table-in-relation #44-45, #140, #188-189;
    /// r-fix-cat-txn/cat-drop-table-in-relation #46-48, #159, #205-207), while a first fetch after DDL reads current
    /// MSysRelationships directly (r-ddl-limits/accdb-fk-alter #69-70).
    /// </summary>
    private CallResult RelationsCollection()
    {
        if (_relations is null)
        {
            (IReadOnlyList<string> names, Func<DefinitionCollection, int, DaoObject> make, string? failure) = RelationsMembership();
            if (failure is not null)
            {
                return CallResult.Fail(Failure.NotImplemented(failure));
            }
            _relations = new DefinitionCollection(DaoTypes.Relations, "DAO.Relations", this, names, make, holdsDatabase: false)
            {
                Membership = RelationsMembership,
                PreserveHeldByName = true,
                Refreshed = static (c, held) => c.Database.RelationsRefreshed(held),
                Appender = static (c, arg) => c.Database.AppendRelation(c, arg),
                Deleter = static (c, arg) => c.Database.DeleteRelation(c, arg),
                ObjectIndexFailure = (3421, DaoErrors.ConversionError), // r-q-cursor-dao/errorder-dispatch-ordinal-by-collection call 24
            };
        }
        return Object(_relations);
    }

    /// <summary>
    /// CreateRelation(Name, Table, ForeignTable, Attributes): returns a draft <see cref="NewRelationObject"/>
    /// (r-dao-1-err-1/draft-index-relation, r-q46-dao-ddl-multi/rel-*, r-q47-bigint-expr-edges/rel-*).
    /// </summary>
    private CallResult CreateRelation(nint nameArg, nint tableArg, nint foreignTableArg, nint attributesArg)
    {
        static string? OptionalText(nint arg, out bool isNull)
        {
            isNull = false;
            if (IsOmittedVariant(arg))
            {
                return "";
            }
            if (Args.TypeOf(arg) == CalcDb.Foundation.VarType.Null)
            {
                isNull = true;
                return null;
            }
            return Args.Text(arg) ?? "";
        }
        string? name = OptionalText(nameArg, out bool nameNull);
        string? table = OptionalText(tableArg, out bool tableNull);
        string? foreignTable = OptionalText(foreignTableArg, out bool foreignNull);
        if (nameNull || tableNull || foreignNull)
        {
            return Fail(3421, DaoErrors.ConversionError);
        }
        if (name!.Length > 64)
        {
            // r-q-cat-txn-lock/cat-b-names-fields-indexes-relations call 196: CreateRelation with a
            // >64-character name on ACCDB fails DAO 3001 ("Invalid argument.") from DAO.Database without IErrorInfo.
            return Profile.IsAce
                ? Fail(3001, DaoErrors.InvalidArgument)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.DaoCreateRelationNameOver64Mdb",
                    "Database.CreateRelation with a >64-character name on Jet 4 MDB is not recorded"));
        }
        int? attrs = IsOmittedVariant(attributesArg) ? 0 : Args.Int32(attributesArg, null);
        if (attrs is not int attrVal)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateRelation with an Attributes argument that does not convert to an integer"));
        }
        var draft = new NewRelationObject(this, name!, table!, foreignTable!, attrVal);
        CallResult result = Object(draft);
        draft.Release();
        return result;
    }

    /// <summary>
    /// DAO <c>Relations.Append</c> (W-07 / R-CAT-1, R-DAO-1; evidence/r-q46-dao-ddl-multi/rel-*,
    /// evidence/r-q47-bigint-expr-edges/rel-*, evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb):
    /// lowers the draft <see cref="NewRelationObject"/> via <see cref="SchemaWriter.AddForeignKey"/> on
    /// <see cref="SchemaRoute.Dao"/>, reloads the catalog and relists <paramref name="relations"/>, and maps ACE's
    /// exact refusal errors (3012, 3011, 3366, 3201, 3368, 3609).
    /// </summary>
    internal CallResult AppendRelation(DefinitionCollection relations, nint arg)
    {
        if (Args.ObjectOf<NewRelationObject>(arg) is not { } draft)
        {
            return CallResult.Fail(Failure.NotImplemented("Relations.Append of an argument that is not a CalcDb draft Relation"));
        }
        if (draft.IsAttached)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.RelationsReappendAttached",
                $"Relations.Append of an already-appended Relation '{draft.Name}' is not recorded"));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("Relations.Append on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("Relations.Append");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 1)
        {
            return CallResult.Fail(Failure.NotImplemented("Relations.Append inside nested BeginTrans (depth > 1) is not recorded (qualified.md R-TXN-1 4nfc Open)"));
        }
        if (draft.Request(out string? notWritten) is not { } request)
        {
            return CallResult.Fail(Failure.NotImplemented(notWritten!));
        }
        if (SharedHold(request.Table) != TableHold.None || SharedHold(request.ForeignKey.ReferencedTable) != TableHold.None)
        {
            return CallResult.Fail(Failure.NotImplemented($"Relations.Append while a recordset of '{request.ForeignKey.ReferencedTable}' or '{request.Table}' is open is not recorded"));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Relations.Append: " + writerFailure));
        }
        ulong createdBits = SchemaWriter.DateBits(draft.Created);
        ulong updatedBits = SchemaWriter.DateBits(DateTime.Now);
        string? missingTable = null;
        SchemaOutcome outcome = RunSchemaWithAutoSealRetry(workspace, writer, w => w.AddForeignKey(workspace, request, createdBits, updatedBits, out missingTable), "Relations.Append", out CallResult? autoSealFail);
        if (autoSealFail is { } sealFail)
        {
            return sealFail;
        }
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3012 => relations.Fail(3012, DaoErrors.ObjectExists(draft.Name)),
                3011 => relations.Fail(3011, DaoErrors.ObjectNotFound(missingTable ?? draft.ForeignTable)),
                3366 => relations.Fail(3366, DaoErrors.RelationNoFields),
                3201 => relations.Fail(3201, DaoErrors.RelatedRecordRequired(draft.PrimaryTable)),
                3368 => relations.Fail(3368, DaoErrors.RelationTypeMismatch),
                // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1 calls 186, 348):
                // Relations.Append referencing primary columns without a matching unique index fails DAO 3609 from DAO.Relations (no IErrorInfo).
                3609 => relations.Fail(3609, DaoErrors.NoUniqueReferencedIndex),
                _ => CallResult.Fail(Failure.NotImplemented("Relations.Append: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (workspace.Depth == 0 && outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            // W-08 / R-DAO-1 (evidence/r-def-cat-txn/create-rel-accdb a26b4fd7f6.a1 calls 25, 36, 47, 55-56):
            // appending to an existing Relations collection keeps prior members in place and appends the new
            // relation at the end until Refresh or a fresh Database open reloads in collation order.
            relations.Relist(appendNew: true);
            AttachAppendedRelation(relations, draft);
        }
        else if (workspace.Depth > 0 && accepted.Accepted)
        {
            ClearSameWorkspaceOverlaySchemaCaches();
            relations.Relist(appendNew: true);
            AttachAppendedRelation(relations, draft);
        }
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    private void AttachAppendedRelation(DefinitionCollection relations, NewRelationObject draft)
    {
        // evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb
        // (73424e6a1c.a1 calls 34, 40-42 ACCDB; calls 172, 178-180 MDB):
        // Relations.Append(rel) followed by Relations.Refresh() and Relations.Item(0) returns the exact appended COM identity.
        if (Relationships(out _) is { } current
            && current.FirstOrDefault(r => string.Equals(r.Name, draft.Name, StringComparison.OrdinalIgnoreCase)) is { } addedRel)
        {
            draft.Attach(relations, addedRel);
            relations.RegisterHeld(addedRel.Name, draft);
        }
    }

    /// <summary>
    /// DAO <c>Relations.Delete(Name)</c> (W-07 / R-CAT-1, R-DAO-1; evidence/r-q47-bigint-expr-edges/reldel-*,
    /// rel-multi-parent-*): deletes the named relationship through <see cref="SchemaWriter.DeleteRelation"/>, reloads
    /// the catalog, and relists <paramref name="relations"/>.
    /// </summary>
    internal CallResult DeleteRelation(DefinitionCollection relations, nint arg)
    {
        if (Args.Text(arg) is not { } name)
        {
            return CallResult.Fail(Failure.NotImplemented("Relations.Delete with a non-string Name"));
        }
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented("Relations.Delete on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("Relations.Delete");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 1)
        {
            return CallResult.Fail(Failure.NotImplemented("Relations.Delete inside nested BeginTrans (depth > 1) is not recorded (qualified.md R-TXN-1 4nfc Open)"));
        }
        string? targetName = null;
        if (RelationshipCatalog.Read(Cache, Format, Catalog, OverlayExtentPages, out _, workspace.OverlayOf(Cache)) is { } existingRels)
        {
            Relationship? existing = existingRels.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                targetName = existing.Name;
                if (SharedHold(existing.Table) != TableHold.None || SharedHold(existing.ForeignTable) != TableHold.None)
                {
                    return CallResult.Fail(Failure.NotImplemented($"Relations.Delete of '{existing.Name}' while a recordset of '{existing.Table}' or '{existing.ForeignTable}' is open is not recorded"));
                }
            }
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("Relations.Delete: " + writerFailure));
        }
        SchemaOutcome outcome = writer.DeleteRelation(workspace, new DeleteRelationRequest(name, SchemaRoute.Dao), SchemaWriter.DateBits(DateTime.Now));
        if (outcome.Refused is { } refused)
        {
            return refused.Error switch
            {
                3265 => relations.Fail(3265, DaoErrors.ItemNotFound),
                _ => CallResult.Fail(Failure.NotImplemented("Relations.Delete: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        DaoObject? heldRel = relations.FindHeld(targetName ?? name);
        static void InvalidateHeldRelation(DaoObject? wrapper)
        {
            if (wrapper is RelationObject rel)
            {
                rel.InvalidateDropped();
            }
            else if (wrapper is NewRelationObject newRel)
            {
                newRel.InvalidateDropped();
            }
        }
        if (workspace.Depth == 0 && outcome.PublishedAny)
        {
            _session.LastDeferredFieldAppendPage = null;
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            InvalidateHeldRelation(heldRel);
            relations.Relist();
        }
        else if (workspace.Depth > 0 && accepted.Accepted)
        {
            ClearSameWorkspaceOverlaySchemaCaches();
            InvalidateHeldRelation(heldRel);
            relations.Relist();
        }
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    private (IReadOnlyList<string> Names, Func<DefinitionCollection, int, DaoObject> Make, string? Failure) RelationsMembership()
    {
        if (Relationships(out string? failure) is not { } read)
        {
            return ([], static (_, _) => throw new InvalidOperationException(), "Relations when " + failure);
        }
        // BUG-HRV-174 (r-q77-lab-ready-gate 5b8e327f08.a1 seq 68-92): ACE orders Database.Relations using database
        // text collation ("_Under", "{1111...}", "A_Rel", "M_Rel"), falling back to OrdinalIgnoreCase when Collation is absent.
        if (!TrySortByNameOrder(read, static r => r.Name, out Relationship[] relations, out string? sortFailure))
        {
            return ([], static (_, _) => throw new InvalidOperationException(), sortFailure);
        }
        return ([.. relations.Select(r => r.Name)], (c, i) => new RelationObject(c, relations[i]), null);
    }

    /// <summary>A catalog object's MR2 property blob (CAT-P), or null when it stores none; a blob that does not frame is a failure.</summary>
    public PropertyBlob? Blob(CatalogEntry entry, out string? failure) => _session.Blob(entry, out failure);

    /// <summary>The object's own stored map (kind 0000), or null.</summary>
    public PropertyMap? StoredProperties(CatalogEntry entry, out string? failure) => Blob(entry, out failure)?.ObjectMap;

    /// <summary>
    /// The MSysDb row: the Databases container's document whose blob holds the Database's own stored properties
    /// (r-dao-1b rich fixture: UPText … UPMemo on MSysDb, type 2, under Databases).
    /// </summary>
    private CatalogEntry? DatabaseDocument()
    {
        CatalogEntry? container = Catalog.Entries.FirstOrDefault(e => e.ParentId == Format.Catalog.TopLevelParent && e.Name == "Databases");
        return container is null ? null : Catalog.Entries.FirstOrDefault(e => e.ParentId == container.Id && e.Name == "MSysDb");
    }

    /// <summary>The 11 built-ins and the MSysDb stored properties (R-DAO-1 DAO-PROP; r-dao-1b/db-properties-enumerated-accdb, r-q51-codecs-props-compact/prop-db-lifecycle-accdb).</summary>
    private CallResult PropertiesCollection()
    {
        if (_properties is null)
        {
            PropertyMap? stored = null;
            CatalogEntry? document = DatabaseDocument();
            if (document is not null)
            {
                stored = StoredProperties(document, out string? failure);
                if (failure is not null)
                {
                    return CallResult.Fail(Failure.NotImplemented("Database.Properties when the MSysDb property blob cannot be read: " + failure));
                }
            }
            PropertyMutationHost? host = document is null
                ? null
                : new PropertyMutationHost(
                    Append: prop => MutateUserProperty(document.Root, "Database (MSysDb)", PropertySectionKind.ObjectValues, "", prop.Name, prop, isAppend: true),
                    Update: prop => MutateUserProperty(document.Root, "Database (MSysDb)", PropertySectionKind.ObjectValues, "", prop.Name, prop, isAppend: false),
                    Delete: name => MutateUserProperty(document.Root, "Database (MSysDb)", PropertySectionKind.ObjectValues, "", name, propertyValue: null, isAppend: false),
                    Refresh: () =>
                    {
                        RefreshIfPageTimeoutExpired();
                        CatalogEntry? liveDocument = DatabaseDocument();
                        if (liveDocument is null)
                        {
                            return (BuiltInProperties.Database, null);
                        }
                        PropertyMap? refreshedStored = StoredProperties(liveDocument, out string? refreshFailure);
                        if (refreshFailure is not null)
                        {
                            return (null, CallResult.Fail(Failure.NotImplemented("Database.Properties when the MSysDb property blob cannot be read: " + refreshFailure)));
                        }
                        return (BuiltInProperties.With(BuiltInProperties.Database, refreshedStored), null);
                    });
            _properties = new PropertiesObject(this, BuiltInProperties.With(BuiltInProperties.Database, stored), host);
        }
        return Object(_properties);
    }

    /// <summary>
    /// Persist a user-defined DAO <c>Property</c> Append, Value put, or Delete into <c>MSysObjects.LvProp</c>
    /// (W-05, W-07, W-08 / R-CAT-1, R-DAO-1; <c>evidence/r-q51-codecs-props-compact/prop-db-lifecycle-accdb</c>,
    /// <c>prop-tdf-lifecycle-accdb</c>, <c>prop-fld-lifecycle-accdb</c>, and Jet 4 MDB twins).
    /// </summary>
    internal CallResult MutateUserProperty(
        RowId objectRow,
        string objectLabel,
        PropertySectionKind sectionKind,
        string mapName,
        string propertyName,
        StoredProperty? propertyValue,
        bool isAppend,
        TableDefObject? tableDef = null)
    {
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.UserPropertyReadOnly", $"mutating user property '{propertyName}' on read-only {objectLabel} is not recorded (evidence/r-q51-codecs-props-compact)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal($"Property mutation on {objectLabel}");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        bool isLargeFileDatabaseProp = string.Equals(objectLabel, "Database (MSysDb)", StringComparison.Ordinal)
            && string.Equals(propertyName, LargeFileMode.LargeFilePropertyName, StringComparison.OrdinalIgnoreCase);
        if (isLargeFileDatabaseProp)
        {
            // Gate 4 Finding #7: refresh shared Page 0 state before checking Profile.IsLargeFileSealed / PageCount
            // so a peer's 0x02 -> 0x82 seal cannot be bypassed by a stale shared handle.
            _session.RefreshBeforeWrite(allPages: false);
            // Book v1.3 Extension Addendum A-04 §§2.2, 3.1, D-LARGE-2, RC-65, Astra C1:
            // - Jet 4 MDB refuses CalcDbLargeFile opt-in/mutation with DAO 3001.
            // - Mutating CalcDbLargeFile inside BeginTrans (any depth, shared or exclusive) fails DAO 3246.
            // - Disabling or deleting CalcDbLargeFile on a LargeActive (0x80-sealed) or UnsealedOversizedRecovery file fails DAO 3219.
            if (!Profile.IsAce)
            {
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            if (workspace.Depth > 0)
            {
                return Fail(3246, DaoErrors.NotSupportedInTransactions);
            }
            bool enabling = false;
            if (propertyValue is not null)
            {
                if (propertyValue.NativeType != NativeTypes.Boolean)
                {
                    return Fail(3001, DaoErrors.InvalidArgument);
                }
                enabling = propertyValue.Payload.Length > 0 && propertyValue.Payload[0] != 0;
                propertyValue = LargeFileProperty.CreateStoredProperty(enabling);
            }
            if (Profile.IsLargeFileSealed && !enabling)
            {
                return Fail(3219, DaoErrors.InvalidOperation);
            }
            if (!Profile.IsLargeFileSealed && PageCount > LargeFileMode.StandardMaxPages)
            {
                return enabling
                    ? Fail(3001, DaoErrors.InvalidArgument)
                    : Fail(3219, DaoErrors.InvalidOperation);
            }
        }
        // evidence/r-q72-polish-ready-gate/lvprop-3page-chain-and-second-extent-accdb (calls 39-56):
        // shared ACCDB depth-1 Database (MSysDb) user-property mutations are admitted inside BeginTrans and
        // stay visible on the open handle across Rollback while disk MSysObjects.LvProp rolls back cleanly;
        // depth > 1, MDB, exclusive sessions, and non-Database objects stay refused as NotModelled.UserPropertyInTransaction.
        if (workspace.Depth > 1
            || (workspace.Depth > 0 && (workspace.IsExclusiveSession(Cache) || !Profile.IsAce || !string.Equals(objectLabel, "Database (MSysDb)", StringComparison.Ordinal))))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.UserPropertyInTransaction", $"mutating user property '{propertyName}' on {objectLabel} inside a transaction is not recorded (evidence/r-q51-codecs-props-compact, evidence/r-q72-polish-ready-gate/lvprop-3page-chain-and-second-extent-accdb)"));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented($"Property mutation on {objectLabel}: " + writerFailure));
        }
        SchemaOutcome outcome = writer.MutateUserProperty(workspace, objectRow, objectLabel, sectionKind, mapName, propertyName, propertyValue, isAppend);
        if (outcome.PublishedAny)
        {
            if (SchemaPublished(outcome.ExtentPages) is { } stale)
            {
                return CallResult.Fail(Failure.NotImplemented(stale));
            }
            if (tableDef is not null)
            {
                tableDef.Refresh(preserveProperties: true);
                SyncLiveCachedTableDefFields(tableDef.Entry.Id, tableDef.Definition, tableDef.Blob);
            }
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotImplemented($"Property mutation on {objectLabel}: " + refused.NotWritten));
        }
        AcceptOutcome accepted = outcome.Accepted;
        return accepted.Error is { } error ? EditPublication.Published(error)
            : accepted.Open != MutationOpen.None ? EditPublication.Open(accepted.Open, accepted.Detail)
            : CallResult.Nothing;
    }

    /// <summary>ReplicaID and DesignMasterID of an unreplicated database: VT_BSTR with a null pointer (r-dao-1b/db-properties-enumerated-accdb and -mdb).</summary>
    private static CallResult NullBstr() => CallResult.Of(Values.OwnedVariant.NullBstr());

    /// <summary>
    /// The stored properties a row-returning single-table query (SELECT or crosstab) inherits from its source table,
    /// listed with <c>Inherited = True</c> after the query's built-in and own stored properties (R-PRESERVE-1
    /// PRES-QUERY-PROPS; <c>r-dao-1b/querydef-properties-enumerated</c>: QCross, QParam, QSel over Parent inherit Description).
    /// </summary>
    public PropertyMap? InheritedTableProperties(SavedQuery query, out string? failure)
    {
        failure = null;
        if (query.Family is not (QueryFamily.Select or QueryFamily.Crosstab) || query.Role(QueryAttributes.Join).Any())
        {
            return null;
        }
        QueryRow[] sources = [.. query.Role(QueryAttributes.Source)];
        if (sources is not [{ Name1: { } table }])
        {
            return null;
        }
        CatalogEntry? entry = Catalog.LocalTables(Format).FirstOrDefault(e => string.Equals(e.Name, table, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return null;
        }
        return StoredProperties(entry, out failure);
    }

    internal IReadOnlyList<IDatabaseRecordset> OpenRecordsets => _recordsets;

    private RecordsetsObject RecordsetsCollection() => _recordsetsCollection ??= new RecordsetsObject(this);

    private Dictionary<IDatabaseRecordset, List<(ulong Page, ExternalTableHold Flags)>>? _externalTableLocks;

    private bool TryAcquireExternalTableLocksForRecordset(IDatabaseRecordset recordset, out CallResult failure)
    {
        failure = default;
        if (!_session.HasExternalLockFile)
        {
            return true;
        }
        // Only Table-type (1) and Dynaset (2) recordsets hold OS table-open locks (matching SharedHold TableHold.Locked,
        // evidence/w-10-readers-only/lock-ranges-shared-readonly 34110f93a8.a1 event 15,
        // evidence/r-q96-ready-gate/lock-multiprocess-laccdb-conflicts-and-timeouts-accdb-mdb 95ab69ba01.a1,
        // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb 9e1e971ea2.a1,
        // evidence/r-lock-3-4-txn/write-deny-options 01b104a62c.a1).
        // Blocking on a peer's exclusive DDL / dbDenyRead table lock fails DAO 3261; blocking on a peer's dbDenyWrite
        // fails DAO 3262 on table-type or second dbDenyWrite and downgrades a writable dynaset to read-only (Edit -> 3027).
        List<(ulong Page, ExternalTableHold Flags)>? held = null;
        if (recordset is RecordsetObject rs && rs.RecordsetType is 1 or 2 && !rs.IsLinked && rs.TableDefPage > 0)
        {
            if (rs.RecordsetType == 1 && (rs.Options & 2) != 0)
            {
                if (!_session.TryAcquireExternalTableExclusiveLock(rs.TableDefPage, Engine.LockWait, out _, out string holderUser, out string holderMachine))
                {
                    failure = Fail(3262, DaoErrors.TableLockedByUser(rs.TableName, holderUser, holderMachine));
                    return false;
                }
                held = [(rs.TableDefPage, ExternalTableHold.DenyRead)];
            }
            else if ((rs.Options & 1) != 0)
            {
                if (!_session.TryAcquireExternalTableDenyWriteLock(rs.TableDefPage, Engine.LockWait, out ExternalTableLockConflict conflict, out string holderUser, out string holderMachine))
                {
                    failure = conflict == ExternalTableLockConflict.Exclusive
                        ? Fail(3261, DaoErrors.TableExclusivelyLockedByUser(rs.TableName, holderUser, holderMachine))
                        : Fail(3262, DaoErrors.TableLockedByUser(rs.TableName, holderUser, holderMachine));
                    return false;
                }
                held = [(rs.TableDefPage, ExternalTableHold.DenyWrite)];
            }
            else
            {
                bool isReadOnly = ReadOnly || rs.IsReadOnlyOption;
                bool isTableType = rs.RecordsetType == 1;
                if (!_session.TryAcquireExternalTableOpenLock(rs.TableDefPage, Engine.LockWait, isReadOnly, isTableType, out bool downgradedReadOnly, out ExternalTableLockConflict conflict, out string holderUser, out string holderMachine))
                {
                    failure = conflict == ExternalTableLockConflict.Exclusive
                        ? Fail(3261, DaoErrors.TableExclusivelyLockedByUser(rs.TableName, holderUser, holderMachine))
                        : Fail(3262, DaoErrors.TableLockedByUser(rs.TableName, holderUser, holderMachine));
                    return false;
                }
                if (downgradedReadOnly)
                {
                    rs.ReadOnlyByExternalDenyWrite = true;
                }
                bool acquiredIntent = isTableType || (!isReadOnly && !downgradedReadOnly);
                ExternalTableHold flags = ExternalTableHold.Read | (acquiredIntent ? ExternalTableHold.Intent : ExternalTableHold.None);
                held = [(rs.TableDefPage, flags)];
            }
        }
        else if (recordset is SelectRecordsetObject srs && srs.RecordsetType == 2)
        {
            bool hasDenyWrite = (srs.Options & 1) != 0;
            bool isReadOnly = srs.IsKnownNonUpdatable;
            foreach (ulong page in srs.LocalSourceTableDefPages())
            {
                if (page == 0)
                {
                    continue;
                }
                string tableName = srs.Plan.Sources.FirstOrDefault(s => s.Table?.FirstPage == page)?.TableName ?? "";
                if (hasDenyWrite)
                {
                    if (!_session.TryAcquireExternalTableDenyWriteLock(page, Engine.LockWait, out ExternalTableLockConflict conflict, out string holderUser, out string holderMachine))
                    {
                        ReleaseExternalTableHoldList(held);
                        failure = conflict == ExternalTableLockConflict.Exclusive
                            ? Fail(3261, DaoErrors.TableExclusivelyLockedByUser(tableName, holderUser, holderMachine))
                            : Fail(3262, DaoErrors.TableLockedByUser(tableName, holderUser, holderMachine));
                        return false;
                    }
                    (held ??= []).Add((page, ExternalTableHold.DenyWrite));
                }
                else
                {
                    if (!_session.TryAcquireExternalTableOpenLock(page, Engine.LockWait, isReadOnly, isTableType: false, out bool downgradedReadOnly, out ExternalTableLockConflict conflict, out string holderUser, out string holderMachine))
                    {
                        ReleaseExternalTableHoldList(held);
                        failure = conflict == ExternalTableLockConflict.Exclusive
                            ? Fail(3261, DaoErrors.TableExclusivelyLockedByUser(tableName, holderUser, holderMachine))
                            : Fail(3262, DaoErrors.TableLockedByUser(tableName, holderUser, holderMachine));
                        return false;
                    }
                    if (downgradedReadOnly)
                    {
                        srs.ReadOnlyByExternalDenyWrite = true;
                    }
                    ExternalTableHold flags = ExternalTableHold.Read | (!isReadOnly && !downgradedReadOnly ? ExternalTableHold.Intent : ExternalTableHold.None);
                    (held ??= []).Add((page, flags));
                }
            }
        }
        if (held is { Count: > 0 })
        {
            (_externalTableLocks ??= new Dictionary<IDatabaseRecordset, List<(ulong Page, ExternalTableHold Flags)>>(ReferenceEqualityComparer.Instance))[recordset] = held;
        }
        return true;
    }

    private void ReleaseExternalTableHoldList(List<(ulong Page, ExternalTableHold Flags)>? held)
    {
        if (held is null)
        {
            return;
        }
        for (int i = held.Count - 1; i >= 0; i--)
        {
            (ulong page, ExternalTableHold flags) = held[i];
            if ((flags & ExternalTableHold.DenyRead) != 0)
            {
                _session.ReleaseExternalTableExclusiveLock(page);
            }
            if ((flags & ExternalTableHold.DenyWrite) != 0)
            {
                _session.ReleaseExternalTableDenyWriteLock(page);
            }
            if ((flags & (ExternalTableHold.Read | ExternalTableHold.Intent)) != 0)
            {
                _session.ReleaseExternalTableOpenLock(
                    page,
                    releaseRead: (flags & ExternalTableHold.Read) != 0,
                    releaseIntent: (flags & ExternalTableHold.Intent) != 0);
            }
        }
    }

    private void ReleaseExternalTableLocksForRecordset(IDatabaseRecordset recordset)
    {
        if (_externalTableLocks is not null && _externalTableLocks.Remove(recordset, out List<(ulong Page, ExternalTableHold Flags)>? held))
        {
            ReleaseExternalTableHoldList(held);
        }
    }

    private void ReleaseAllExternalTableLocks()
    {
        if (_externalTableLocks is not { Count: > 0 } map)
        {
            return;
        }
        foreach (List<(ulong Page, ExternalTableHold Flags)> held in map.Values)
        {
            ReleaseExternalTableHoldList(held);
        }
        map.Clear();
    }

    public void Forget(IDatabaseRecordset recordset)
    {
        ReleaseExternalTableLocksForRecordset(recordset);
        _recordsets.Remove(recordset);
    }

    /// <summary>Whether a recordset of this Database is open.</summary>
    internal bool HasOpenRecordsets => _recordsets.Count > 0;

    /// <summary>
    /// True when every open recordset on this Database belongs to the recorded <c>r-txn-1b/ws2-reader-after-other-rollback</c>
    /// shape: single-table SELECT dynaset/snapshot opened at depth 0 before <paramref name="frameBeginSeq"/> with no pending edit.
    /// </summary>
    internal bool AllowsOtherWorkspaceRollback(ulong frameBeginSeq)
    {
        foreach (IDatabaseRecordset r in _recordsets)
        {
            if (r is not SelectRecordsetObject sr || (!sr.AllowsOtherWorkspaceRollback(frameBeginSeq) && !sr.IsInvalidatedByRollback))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// True when every open recordset on this Database is already invalidated by its own depth-1 rollback
    /// (<c>r-q-cat-txn-lock/txn-close-recordset-close-variants</c> calls 129, 176).
    /// </summary>
    internal bool AllOpenRecordsetsInvalidatedByRollback()
    {
        foreach (IDatabaseRecordset r in _recordsets)
        {
            if (r is not SelectRecordsetObject { IsInvalidatedByRollback: true })
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Name of the first table in <paramref name="tables"/> currently blocked by an open <c>dbDenyRead</c> recordset on the same cache.</summary>
    internal string? DenyReadTable(params ReadOnlySpan<string> tables)
    {
        foreach (DatabaseObject d in Engine.Sessions)
        {
            if (d.Closed || !ReferenceEquals(d.Cache, Cache))
            {
                continue;
            }
            foreach (string table in tables)
            {
                if (table.Length > 0 && d.HasDenyRead(table))
                {
                    return table;
                }
            }
        }
        return null;
    }

    /// <summary>Name of <paramref name="table"/> if any open <c>dbDenyWrite</c> recordset on the same cache blocks writes to it.</summary>
    internal string? DenyWriteTable(string table)
    {
        if (table.Length == 0)
        {
            return null;
        }
        foreach (DatabaseObject d in Engine.Sessions)
        {
            if (!d.Closed && ReferenceEquals(d.Cache, Cache) && d.HasDenyWrite(table))
            {
                return table;
            }
        }
        return null;
    }

    private bool HasDenyRead(string table)
    {
        foreach (IDatabaseRecordset r in _recordsets)
        {
            if (r.DeniesRead(table))
            {
                return true;
            }
        }
        return false;
    }

    private bool HasDenyWrite(string table)
    {
        foreach (IDatabaseRecordset r in _recordsets)
        {
            if (r.DeniesWrite(table))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A Rollback of <paramref name="level"/> of this Database's Workspace reaches each of its recordsets (TXN-CLOSE).</summary>
    public void RolledBack(Isam.Transactions.ExplicitFrame level, bool outermost)
    {
        if (outermost)
        {
            NotifyAllSessionsTransactionSettled();
        }

        // BUG-CRB-059 (II-12 §§16, 20; R-TXN-1 TXN-NEST; evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb
        // 981030efb0.a1 calls 54-58; evidence/r-q60-ready-gate/querydef-delete-shared-lvprop-accdb 326c54db3d.a1 calls 45-47):
        // ACE leaves cached DAO collections (TableDefs, QueryDefs, Relations) stale across Rollback until explicit Refresh(),
        // so we do NOT auto-relist them here; we DO revert uncommitted _queryOrder snapshots and session overrides per
        // ExplicitFrame and clear overlay caches so explicit Refresh() restores exact post-rollback membership and order.
        if (_pendingTxnQueryDeletes is { Count: > 0 })
        {
            for (int i = _pendingTxnQueryDeletes.Count - 1; i >= 0; i--)
            {
                PendingTxnQueryDelete pending = _pendingTxnQueryDeletes[i];
                if (outermost || ReferenceEquals(pending.Frame, level))
                {
                    _pendingTxnQueryDeletes.RemoveAt(i);
                    if (pending.SavedTypeOverride is int tov)
                    {
                        _sessionQueryTypeOverrides[pending.ObjectId] = tov;
                    }
                    if (pending.SavedSqlOverride is { } sov)
                    {
                        _sessionSavedSqlOverrides[pending.ObjectId] = sov;
                    }
                }
            }
        }

        if (_txnQueryOrderSnapshots is { Count: > 0 })
        {
            if (outermost)
            {
                _queryOrder = _txnQueryOrderSnapshots[0].PriorOrder;
                _txnQueryOrderSnapshots.Clear();
            }
            else
            {
                for (int i = _txnQueryOrderSnapshots.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(_txnQueryOrderSnapshots[i].Frame, level))
                    {
                        _queryOrder = _txnQueryOrderSnapshots[i].PriorOrder;
                        _txnQueryOrderSnapshots.RemoveAt(i);
                        break;
                    }
                }
            }
        }

        ClearOverlaySchemaCache();
        _sessionTableDefFields?.Clear();
        _unrefreshedAppendedComplexFields?.Clear();
        foreach (IDatabaseRecordset r in _recordsets.ToArray())
        {
            r.RolledBack(level, outermost);
        }
        if (_txnTemporaryQueryDefs is { Count: > 0 } tempQueries)
        {
            foreach (QueryDefObject q in tempQueries.ToArray())
            {
                q.RolledBack(level, outermost);
            }
        }
    }

    internal void TrackTemporaryQueryDef(QueryDefObject query) => (_txnTemporaryQueryDefs ??= []).Add(query);

    internal void ForgetTemporaryQueryDef(QueryDefObject query) => _txnTemporaryQueryDefs?.Remove(query);

    private static bool ContainsSqlWord(string sql, string word)
    {
        int index = 0;
        while ((index = sql.IndexOf(word, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = index == 0 || !IsSqlWordChar(sql[index - 1]);
            int end = index + word.Length;
            bool rightOk = end == sql.Length || !IsSqlWordChar(sql[end]);
            if (leftOk && rightOk)
            {
                return true;
            }
            index = end;
        }
        return false;
    }

    private static bool IsSqlWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>A CommitTrans of <paramref name="level"/> of this Database's Workspace reaches each of its recordsets.</summary>
    public void Committed(Isam.Transactions.ExplicitFrame level, bool outermost, bool hadOverlay, bool hadSchemaChanges = false)
    {
        if (outermost)
        {
            _txnQueryOrderSnapshots?.Clear();
            if (_pendingTxnQueryDeletes is { Count: > 0 })
            {
                foreach (PendingTxnQueryDelete pending in _pendingTxnQueryDeletes)
                {
                    _queryOrder?.RemoveAll(n => string.Equals(n, pending.Name, StringComparison.OrdinalIgnoreCase));
                }
                _pendingTxnQueryDeletes.Clear();
            }
            NotifyAllSessionsTransactionSettled();
        }
        else if (_workspace.Transactions.Depth > 0)
        {
            Isam.Transactions.ExplicitFrame parent = _workspace.Transactions.Frames[^1];
            if (_pendingTxnQueryDeletes is { Count: > 0 })
            {
                foreach (PendingTxnQueryDelete pending in _pendingTxnQueryDeletes)
                {
                    if (ReferenceEquals(pending.Frame, level))
                    {
                        pending.Frame = parent;
                    }
                }
            }
            if (_txnQueryOrderSnapshots is { Count: > 0 })
            {
                int levelIdx = -1;
                bool parentHasSnapshot = false;
                for (int i = 0; i < _txnQueryOrderSnapshots.Count; i++)
                {
                    if (ReferenceEquals(_txnQueryOrderSnapshots[i].Frame, level))
                    {
                        levelIdx = i;
                    }
                    if (ReferenceEquals(_txnQueryOrderSnapshots[i].Frame, parent))
                    {
                        parentHasSnapshot = true;
                    }
                }
                if (levelIdx >= 0)
                {
                    List<string>? priorOrder = _txnQueryOrderSnapshots[levelIdx].PriorOrder;
                    _txnQueryOrderSnapshots.RemoveAt(levelIdx);
                    if (!parentHasSnapshot)
                    {
                        _txnQueryOrderSnapshots.Add((parent, priorOrder));
                    }
                }
            }
        }
        ClearOverlaySchemaCache();
        if (outermost && hadSchemaChanges)
        {
            SqlSchemaPublished(Cache.KnownExtentPages);
        }
        foreach (IDatabaseRecordset r in _recordsets.ToArray())
        {
            r.Committed(level, outermost, hadOverlay);
        }
    }

    private void NotifyAllSessionsTransactionSettled()
    {
        _session.NotifyTransactionSettled(_workspace.Transactions.Locker);
        foreach ((PooledFileSession linkedPooled, _) in _linkedSessions.Values)
        {
            if (!linkedPooled.Session.Closed)
            {
                linkedPooled.Session.NotifyTransactionSettled(_workspace.Transactions.Locker);
            }
        }
    }

    /// <summary>Close: every recordset of this Database closes, the file is released once the last holder closes, the Workspace forgets it.</summary>
    private CallResult Close()
    {
        foreach (ComplexChildRecordsetObject child in _complexChildren.ToArray())
        {
            child.CloseFromDatabase();
        }
        _complexChildren.Clear();
        foreach (IDatabaseRecordset r in _recordsets.ToArray())
        {
            r.CloseCursor();
        }
        ReleaseAllExternalTableLocks();
        _recordsets.Clear();
        ClearOverlaySchemaCache(forceDisposeAll: true);
        _sql?.Dispose();
        _sql = null;
        _readOnlyFirstView?.Dispose();
        _readOnlyFirstView = null;
        (PooledFileSession Pooled, bool IsOwnWriter)[] linked = [.. _linkedSessions.Values];
        CallResult closing = ReleasePooledSession(_pooled, IsOwnWriter, recordCountersOnLast: true);
        foreach ((PooledFileSession linkedPooled, bool linkedWriter) in linked)
        {
            CallResult linkedClosing = ReleasePooledSession(linkedPooled, linkedWriter, recordCountersOnLast: false);
            if (closing.Failure is null && linkedClosing.Failure is not null)
            {
                closing = linkedClosing;
            }
        }
        _linkedSessions.Clear();
        _closed = true;
        Engine.Sessions.Remove(this);
        _workspace.Forget(this);
        _tableDefs?.Release();
        _tableDefs = null;
        _queryDefs?.Release();
        _queryDefs = null;
        _pendingCreatedQueryDefs.Clear();
        _txnTemporaryQueryDefs?.Clear();
        _sessionTableDefRowCounts?.Clear();
        _sessionIndexDistinctCounts?.Clear();
        _sessionTableDefFields?.Clear();
        _unrefreshedAppendedComplexFields?.Clear();
        _linkedSessionConnects?.Clear();
        _containers?.Release();
        _containers = null;
        _relations?.Release();
        _relations = null;
        _recordsetsCollection?.DetachOwner(fromFinalRelease: IsFinalReleased);
        _recordsetsCollection?.Release();
        _recordsetsCollection = null;
        _properties?.DetachOwner();
        _properties?.Release();
        _properties = null;
        _hostContext = null;
        if (_hostExtensionSessions is { Count: > 0 } hostSessions)
        {
            for (int i = 0; i < hostSessions.Count; i++)
            {
                hostSessions[i].Dispose();
            }
            hostSessions.Clear();
            _hostExtensionSessions = null;
        }
        Engine.ReleaseHostExtensionsIfUnused();
        return closing;
    }

    private CallResult ReleasePooledSession(PooledFileSession pooled, bool isOwnWriter, bool recordCountersOnLast)
    {
        ComDatabaseSession session = pooled.Session;
        CallResult closing = CallResult.Nothing;
        bool sameWorkspaceStillOpen = Engine.Sessions.Any(d =>
            !ReferenceEquals(d, this) && !d.Closed && d.HoldsSessionCache(session.Cache, _workspace));
        bool stillParticipating = !sameWorkspaceStillOpen
            && _workspace.Transactions.Depth > 0
            && (_workspace.Transactions.HasParticipant(session.Cache)
                || _workspace.Transactions.HasPendingRollbackGuard(session.Cache));
        if (stillParticipating)
        {
            // R-LOCK-1 EX-LIFE: evidence/r-q-cat-txn-lock/ex-life-child-and-transaction-owner (a5..a7),
            // evidence/r-txn-1/exhaust-locks-close: an active Workspace transaction keeps the session's OS handle
            // and lock file alive after Database.Close / Release until CommitTrans, Rollback, or Workspace close.
            _workspace.Transactions.EndLazyBurst(session.Cache);
            _workspace.TrackClosedTransactionSession(session, pooled, isOwnWriter);
            if (recordCountersOnLast)
            {
                _openOnThread?.Remove(this);
            }
            return CallResult.Nothing;
        }
        bool lastHolder = FileSessionPool.Release(pooled, isOwnWriter);
        if (lastHolder)
        {
            session.RefreshBeforeWrite(allPages: false);
            closing = CloseCommitSession(pooled);
        }
        else
        {
            _workspace.Transactions.EndLazyBurst(session.Cache);
            if (!sameWorkspaceStillOpen)
            {
                (MutationOpen defOpen, string? defDetail) = _workspace.Transactions.FlushDeferredCatalogCommitIfAny(session.Cache);
                if (defOpen != MutationOpen.None)
                {
                    closing = EditPublication.Open(defOpen, "Database.Close could not write its closing commit: " + defDetail);
                }
                else
                {
                    _workspace.Transactions.TransferCloseObligationsTo(session.Cache, pooled.DeferredObligations);
                }
                session.FileCoordinator?.UnregisterLocker(_workspace.Transactions.Locker);
            }
        }
        bool removedFromThread = recordCountersOnLast && _openOnThread?.Remove(this) == true;
        if (lastHolder && removedFromThread)
        {
            CacheCounters c = session.Cache.Counters;
            CostCounters counters = CostCounters.Current;
            counters.CacheProbes += c.Probes;
            counters.CacheHits += c.Hits;
            counters.CacheMisses += c.Misses;
            counters.CacheLoads += c.Loads;
        }
        if (lastHolder)
        {
            session.FileCoordinator?.UnregisterLocker(_workspace.Transactions.Locker);
            session.DisposeLockFile();
            session.DisposeFile();
            session.DisposeEditContexts();
        }
        return closing;
    }

    /// <summary>The last Release frees the file (R-DAO-1 DAO-LIFE).</summary>
    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _recordsetsCollection?.DetachOwner(fromFinalRelease: true);
        _properties?.DetachOwner();
        if (!Closed)
        {
            Close();
        }
    }

    /// <summary>
    /// Release a <see cref="PooledFileSession"/> whose lifetime was extended past <see cref="DatabaseObject"/> close
    /// because its <see cref="WorkspaceObject"/> still owned an active transaction on <see cref="ComDatabaseSession.Cache"/>
    /// (R-LOCK-1 EX-LIFE: <c>evidence/r-q-cat-txn-lock/ex-life-child-and-transaction-owner</c> a5..a7;
    /// <c>evidence/r-txn-1/exhaust-locks-close</c>).
    /// </summary>
    internal static void ReleaseDeferredPooledSession(PooledFileSession pooled, bool isOwnWriter, TransactionCoordinator coordinator, bool stillHeldInWorkspace = false)
    {
        ComDatabaseSession session = pooled.Session;
        bool lastHolder = FileSessionPool.Release(pooled, isOwnWriter);
        if (lastHolder)
        {
            session.RefreshBeforeWrite(allPages: false);
            _ = CloseCommitSession(pooled, coordinator);
            session.FileCoordinator?.UnregisterLocker(coordinator.Locker);
            session.DisposeLockFile();
            session.DisposeFile();
            session.DisposeEditContexts();
        }
        else if (!stillHeldInWorkspace)
        {
            coordinator.EndLazyBurst(session.Cache);
            _ = coordinator.FlushDeferredCatalogCommitIfAny(session.Cache);
            coordinator.TransferCloseObligationsTo(session.Cache, pooled.DeferredObligations);
            session.FileCoordinator?.UnregisterLocker(coordinator.Locker);
        }
    }

    /// <summary>
    /// The closing commit of the file's last binding: ends every attached Workspace's lazy burst on this cache, flushes any
    /// remaining deferred catalog commits, and consolidates all close-commit obligations across closed Workspaces into a
    /// single closing commit (<c>evidence/r-q52-ddl-make-domain/mh-twows-both-close-commit-accdb</c>, <c>-mdb</c>).
    /// </summary>
    private CallResult CloseCommitSession(PooledFileSession pooled) => CloseCommitSession(pooled, _workspace.Transactions);

    private static CallResult CloseCommitSession(PooledFileSession pooled, TransactionCoordinator fallbackCoordinator)
    {
        ComDatabaseSession session = pooled.Session;
        List<TransactionCoordinator>? owing = null;
        foreach (TransactionCoordinator coordinator in pooled.Coordinators)
        {
            coordinator.EndLazyBurst(session.Cache);
            if (coordinator.NeedsCloseCommit(session.Cache))
            {
                (owing ??= []).Add(coordinator);
            }
        }
        if (owing is null && !pooled.DeferredObligations.HasWork)
        {
            DrainNonCommitCloseState(pooled, fallbackCoordinator);
            return CallResult.Nothing;
        }
        TransactionCoordinator primary = owing is { Count: > 0 } ? owing[0] : fallbackCoordinator;
        primary.AdoptCloseObligations(session.Cache, pooled.DeferredObligations);
        if (owing is { Count: > 1 })
        {
            var transferred = new PooledCloseObligations();
            for (int i = 1; i < owing.Count; i++)
            {
                TransactionCoordinator secondary = owing[i];
                (MutationOpen defOpen, string? defDetail) = secondary.FlushDeferredCatalogCommitIfAny(session.Cache);
                if (defOpen != MutationOpen.None)
                {
                    return EditPublication.Open(defOpen, "Database.Close could not write its closing commit: " + defDetail);
                }
                secondary.TransferCloseObligationsTo(session.Cache, transferred);
                primary.AdoptCloseObligations(session.Cache, transferred);
            }
        }
        (MutationOpen open, string? detail) = session.CloseCommit(primary);
        if (open != MutationOpen.None)
        {
            return EditPublication.Open(open, "Database.Close could not write its closing commit: " + detail);
        }
        DrainNonCommitCloseState(pooled, primary);
        return CallResult.Nothing;
    }

    private static void DrainNonCommitCloseState(PooledFileSession pooled, TransactionCoordinator primary)
    {
        PageCache cache = pooled.Session.Cache;
        var discard = new PooledCloseObligations();
        bool drainedPrimary = false;
        foreach (TransactionCoordinator coordinator in pooled.Coordinators)
        {
            if (ReferenceEquals(coordinator, primary))
            {
                drainedPrimary = true;
            }
            if (!coordinator.NeedsCloseCommit(cache))
            {
                coordinator.TransferCloseObligationsTo(cache, discard);
            }
        }
        if (!drainedPrimary && !primary.NeedsCloseCommit(cache))
        {
            primary.TransferCloseObligationsTo(cache, discard);
        }
        pooled.DeferredObligations.Clear();
    }

    internal IReadOnlyList<ComplexColumnInfo>? ResolveComplexColumns(int tableId, out string? failure) =>
        ComplexColumnsCatalog.ReadForTable(
            Cache,
            Format,
            Catalog,
            OverlayExtentPages,
            tableId,
            out failure,
            _workspace.Transactions.OverlayOf(Cache));

    /// <summary>
    /// Resolve the DAO <c>DataTypeEnum</c> (<c>101</c> <c>dbAttachment</c> or <c>102..109</c> <c>dbComplex*</c>) for a
    /// <see cref="NativeTypes.Complex"/> column on <paramref name="tableId"/> via <c>MSysComplexColumns</c> and
    /// <c>MSysComplexType_*</c> (BUG-HRV-005), returning null when catalog metadata is absent or unmapped.
    /// </summary>
    internal int? ResolveComplexColumnDaoType(int tableId, string columnName) =>
        ComDatabaseSession.ResolveComplexColumnDaoType(
            Cache,
            Format,
            Catalog,
            OverlayExtentPages,
            tableId,
            columnName,
            _workspace.Transactions.OverlayOf(Cache));

    internal int? ResolveTableComplexColumnDaoType(TableDefObject table, int tableId, string columnName)
    {
        if (!table.IsLinked)
        {
            return ResolveComplexColumnDaoType(tableId, columnName);
        }
        string? databasePath = table.Entry.Database;
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            return null;
        }
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(databasePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (string.Equals(fullPath, Name, StringComparison.OrdinalIgnoreCase))
        {
            return ResolveComplexColumnDaoType(tableId, columnName);
        }
        if (FileSessionPool.Find(fullPath, Engine.Binding.Identity) is { } pooled && !pooled.Session.Closed)
        {
            PrivateOverlay? linkedOverlay = _workspace.Transactions.OverlayOf(pooled.Session.Cache);
            ulong linkedExtent = PageAllocator.ExtentOf(pooled.Session.Cache, pooled.Session.PageCount, linkedOverlay);
            CatalogSnapshot linkedCatalog = linkedOverlay is not null && _workspace.Transactions.HasSchemaChanges(pooled.Session.Cache)
                ? CatalogBootstrap.Open(pooled.Session.Cache, pooled.Session.Format, linkedExtent, out _, readProperties: true, overlay: linkedOverlay) ?? pooled.Session.Catalog
                : pooled.Session.Catalog;
            return ComDatabaseSession.ResolveComplexColumnDaoType(
                pooled.Session.Cache,
                pooled.Session.Format,
                linkedCatalog,
                linkedExtent,
                tableId,
                columnName,
                linkedOverlay);
        }
        using LinkedTargetSession? target = LinkedTargetSession.Open(fullPath, out _, out _);
        return target is null
            ? null
            : ComDatabaseSession.ResolveComplexColumnDaoType(
                target.Cache,
                target.Format,
                target.Catalog,
                target.PageCount,
                tableId,
                columnName);
    }

    internal ColumnDescriptor[]? ResolveComplexValueColumns(TableDefObject table, int tableId, string columnName, out string? failure)
    {
        if (!table.IsLinked)
        {
            return ResolveComplexValueColumns(tableId, columnName, out failure);
        }
        string? databasePath = table.Entry.Database;
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            failure = $"ComplexType metadata for '{columnName}' on linked table '{table.Name}' has no target database path";
            return null;
        }
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(databasePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            failure = $"Linked database path '{databasePath}' is invalid";
            return null;
        }
        if (string.Equals(fullPath, Name, StringComparison.OrdinalIgnoreCase))
        {
            return ResolveComplexValueColumns(tableId, columnName, out failure);
        }
        if (FileSessionPool.Find(fullPath, Engine.Binding.Identity) is { } pooled && !pooled.Session.Closed)
        {
            PrivateOverlay? linkedOverlay = _workspace.Transactions.OverlayOf(pooled.Session.Cache);
            ulong linkedExtent = PageAllocator.ExtentOf(pooled.Session.Cache, pooled.Session.PageCount, linkedOverlay);
            CatalogSnapshot linkedCatalog = linkedOverlay is not null && _workspace.Transactions.HasSchemaChanges(pooled.Session.Cache)
                ? CatalogBootstrap.Open(pooled.Session.Cache, pooled.Session.Format, linkedExtent, out _, readProperties: true, overlay: linkedOverlay) ?? pooled.Session.Catalog
                : pooled.Session.Catalog;
            return ReadComplexValueColumnsFromSession(
                pooled.Session.Cache,
                pooled.Session.Format,
                linkedCatalog,
                linkedExtent,
                tableId,
                columnName,
                linkedOverlay,
                out failure);
        }
        using LinkedTargetSession? target = LinkedTargetSession.Open(fullPath, out _, out failure);
        if (target is null)
        {
            failure ??= $"Linked database '{fullPath}' could not be opened";
            return null;
        }
        return ReadComplexValueColumnsFromSession(target.Cache, target.Format, target.Catalog, target.PageCount, tableId, columnName, null, out failure);
    }

    internal ColumnDescriptor[]? ResolveComplexValueColumns(int tableId, string columnName, out string? failure) =>
        ReadComplexValueColumnsFromSession(Cache, Format, Catalog, OverlayExtentPages, tableId, columnName, _workspace.Transactions.OverlayOf(Cache), out failure);

    private static ColumnDescriptor[]? ReadComplexValueColumnsFromSession(
        PageCache cache,
        FormatDescriptor format,
        CatalogSnapshot catalog,
        ulong pageCount,
        int tableId,
        string columnName,
        PrivateOverlay? overlay,
        out string? failure)
    {
        IReadOnlyList<ComplexColumnInfo>? infos = ComplexColumnsCatalog.ReadForTable(cache, format, catalog, pageCount, tableId, out failure, overlay);
        if (infos is null)
        {
            return null;
        }
        ComplexColumnInfo? info = infos.FirstOrDefault(i => string.Equals(i.ColumnName, columnName, StringComparison.OrdinalIgnoreCase));
        if (info is null)
        {
            failure = $"ComplexType metadata for '{columnName}' was not found in MSysComplexColumns";
            return null;
        }
        TableDefinition? flat = ComplexColumnsCatalog.OpenFlatTable(
            cache,
            format,
            info.FlatTableId,
            out failure,
            overlay);
        if (flat is null)
        {
            return null;
        }
        return [.. flat.Columns.Where(ComplexColumnsCatalog.IsValueColumn)];
    }

    private void SnapshotQueryOrderForTxn(Isam.Transactions.ExplicitFrame frame)
    {
        _txnQueryOrderSnapshots ??= [];
        for (int i = 0; i < _txnQueryOrderSnapshots.Count; i++)
        {
            if (ReferenceEquals(_txnQueryOrderSnapshots[i].Frame, frame))
            {
                return;
            }
        }
        _txnQueryOrderSnapshots.Add((frame, _queryOrder is null ? null : [.. _queryOrder]));
    }

    private void RelationsRefreshed(IReadOnlyList<(string Name, DaoObject Wrapper)> held)
    {
        // BUG-CRB-059 (II-12 §§16, 20; R-DAO-1 DAO-META/CAT-D): invalidate held RelationObject (and transitively its
        // Fields collection and RelationFieldObject wrappers) when DROP CONSTRAINT or peer Relations.Delete removed
        // or replaced the relationship before Relations.Refresh().
        if (Relationships(out _) is not { } current)
        {
            return;
        }
        foreach ((_, DaoObject wrapper) in held)
        {
            if (wrapper is RelationObject rel && !rel.Invalid)
            {
                bool stillPresent = current.Any(r => RelationshipEquals(r, rel.Relationship));
                if (!stillPresent)
                {
                    _relations?.Released(rel);
                    rel.InvalidateDropped();
                }
            }
            else if (wrapper is NewRelationObject { AttachedRelation: { } attachedRel } newRel && !newRel.Invalid)
            {
                bool stillPresent = current.Any(r => RelationshipEquals(r, attachedRel.Relationship));
                if (!stillPresent)
                {
                    _relations?.Released(newRel);
                    newRel.InvalidateDropped();
                }
            }
        }
    }

    private static bool RelationshipEquals(Relationship a, Relationship b)
    {
        if (!string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.Table, b.Table, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.ForeignTable, b.ForeignTable, StringComparison.OrdinalIgnoreCase)
            || a.Attributes != b.Attributes
            || a.Columns.Count != b.Columns.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Columns.Count; i++)
        {
            if (!string.Equals(a.Columns[i].Referenced, b.Columns[i].Referenced, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(a.Columns[i].Foreign, b.Columns[i].Foreign, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private SchemaOutcome RunSchemaWithAutoSealRetry(
        TransactionCoordinator workspace,
        SchemaWriter writer,
        Func<SchemaWriter, SchemaOutcome> run,
        string operationName,
        out CallResult? failure)
    {
        failure = null;
        SchemaOutcome outcome = run(writer);
        if (!outcome.Succeeded
            && !outcome.PublishedAny
            && DdlExecutor.IsSchemaDatabaseSizeLimit(outcome))
        {
            var sizeErr = new MutationError(MutationError.DatabaseSizeLimit, MutationErrorSource.Database);
            if (workspace.TryAutoSealOnSizeLimit(Cache, sizeErr, out MutationError? sealErr, out MutationOpen sealOpen, out string? sealDetail))
            {
                if (OpenSchemaWriter(out string? retryWriterFailure) is { } retryWriter)
                {
                    outcome = run(retryWriter);
                    if (!outcome.Succeeded && DdlExecutor.IsSchemaDatabaseSizeLimit(outcome))
                    {
                        if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRetry)
                        {
                            failure = CallResult.Fail(Failure.NotImplemented(staleRetry));
                            return outcome;
                        }
                        failure = Fail(sizeErr.Number, sizeErr.Describe());
                    }
                    return outcome;
                }
                failure = CallResult.Fail(Failure.NotImplemented($"{operationName}: {retryWriterFailure}"));
                return outcome;
            }
            if (sealErr is { } deniedSeal)
            {
                failure = Fail(deniedSeal.Number, deniedSeal.Describe());
                return outcome;
            }
            if (sealOpen != MutationOpen.None)
            {
                failure = EditPublication.Open(sealOpen, sealDetail);
                return outcome;
            }
            failure = Fail(sizeErr.Number, sizeErr.Describe());
            return outcome;
        }
        return outcome;
    }

    private static bool HasAccdbOnlyCreateQueryDefShape(
        QueryDefinitionCompilation compiled,
        out string? refusalName,
        out string? refusalDetail)
    {
        IReadOnlyList<QueryRow> rows = compiled.Rows!;
        if (rows.Any(static r => r.Attribute == QueryAttributes.Parameter && (r.Flag ?? 0) == 0))
        {
            refusalName = "NotModelled.QueryDefValueParameter";
            refusalDetail = "PARAMETERS ... Value is only recorded for ACCDB CreateQueryDef in evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb";
            return true;
        }
        if (rows.Any(static r => r.Attribute == QueryAttributes.Parameter && r.Name1 is { } n && n.Contains('!')))
        {
            refusalName = "NotModelled.QueryDefFormPathParameter";
            refusalDetail = "form-path PARAMETERS with '!' is only recorded for ACCDB CreateQueryDef in evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb";
            return true;
        }
        if (compiled.Family == QueryFamily.Crosstab)
        {
            if (rows.Any(static r => r.Attribute == QueryAttributes.Parameter))
            {
                refusalName = "NotModelled.QueryDefCrosstabParameters";
                refusalDetail = "crosstab PARAMETERS is only recorded for ACCDB CreateQueryDef in evidence/r-sql-2-3/create-sel-accdb";
                return true;
            }
            string? pivotGroup = rows.FirstOrDefault(static r => r.Attribute == QueryAttributes.GroupBy && r.Flag == 1)?.Expression;
            string? pivotOut = rows.FirstOrDefault(static r => r.Attribute == QueryAttributes.Output && r.Flag == 1)?.Expression;
            if (pivotGroup is not null && pivotOut is not null && !string.Equals(pivotGroup, pivotOut, StringComparison.Ordinal))
            {
                refusalName = "NotModelled.QueryDefPivotIn";
                refusalDetail = "crosstab PIVOT ... In (...) is only recorded for ACCDB CreateQueryDef in evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb";
                return true;
            }
        }
        if (compiled.Family == QueryFamily.Update)
        {
            if (rows.Any(static r => r.Attribute == QueryAttributes.Join))
            {
                refusalName = "NotModelled.QueryDefJoinedUpdateDistinctRow";
                refusalDetail = "joined UPDATE DISTINCTROW is only recorded for ACCDB CreateQueryDef in evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb";
                return true;
            }
            if (rows.Any(static r => r.Attribute == QueryAttributes.Options && ((r.Flag ?? 0) & 0x0008) != 0))
            {
                refusalName = "NotModelled.QueryDefUpdateDistinctRow";
                refusalDetail = "UPDATE DISTINCTROW is only recorded for ACCDB CreateQueryDef in evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb";
                return true;
            }
        }
        if (compiled.Family == QueryFamily.Select
            && rows.Any(static r => r.Attribute == QueryAttributes.Having)
            && !rows.Any(static r => r.Attribute == QueryAttributes.GroupBy))
        {
            refusalName = "NotModelled.QueryDefHaving";
            refusalDetail = "SELECT ... HAVING without GROUP BY is only recorded for ACCDB CreateQueryDef in evidence/r-q114-engine-edges/querydef-complex-shapes-accdb";
            return true;
        }
        if (compiled.Family == QueryFamily.Union
            && rows.Any(static r => r.Attribute == QueryAttributes.Parameter))
        {
            refusalName = "NotModelled.QueryDefUnionParameters";
            refusalDetail = "UNION with PARAMETERS is only recorded for ACCDB CreateQueryDef in evidence/r-q114-engine-edges/querydef-complex-shapes-accdb";
            return true;
        }
        if (compiled.Family == QueryFamily.Select
            && ((rows.Any(static r => r.Attribute == QueryAttributes.Options && ((r.Flag ?? 0) & 0x0001) != 0)
                    && rows.Any(static r => r.Attribute == QueryAttributes.Output))
                || rows.Any(static r => r.Attribute == QueryAttributes.Output && r.Expression is { } e && e.EndsWith(".*", StringComparison.Ordinal))))
        {
            refusalName = "NotModelled.QueryDefMixedStar";
            refusalDetail = "mixed * / table.* SELECT is only recorded for ACCDB CreateQueryDef in r-q84 and r-q114";
            return true;
        }
        if (compiled.Family == QueryFamily.Select
            && rows.Any(static r => r.Attribute == QueryAttributes.Source && r.Name1 is null))
        {
            refusalName = "NotModelled.QueryDefSubquery";
            refusalDetail = "derived-table FROM is only recorded for ACCDB CreateQueryDef in r-q81 and r-q114";
            return true;
        }
        List<QueryRow> joinRows = [.. rows.Where(static r => r.Attribute == QueryAttributes.Join)];
        for (int i = 0; i < joinRows.Count; i++)
        {
            for (int j = i + 1; j < joinRows.Count; j++)
            {
                if (string.Equals(joinRows[i].Name1, joinRows[j].Name1, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(joinRows[i].Name2, joinRows[j].Name2, StringComparison.OrdinalIgnoreCase))
                {
                    refusalName = "NotModelled.QueryDefMultiPredicateJoin";
                    refusalDetail = "two-predicate equality INNER JOIN is only recorded for ACCDB CreateQueryDef in evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb";
                    return true;
                }
            }
        }
        if (compiled.Family == QueryFamily.Select && !rows.Any(static r => r.Attribute == QueryAttributes.Source))
        {
            refusalName = "NotModelled.QueryDefZeroSourceSelect";
            refusalDetail = "FROM-less SELECT QueryDef is only recorded for ACCDB CreateQueryDef in evidence/r-def-expr-sql/sql-querydef-create-texts";
            return true;
        }
        if (compiled.Family == QueryFamily.DataDefinition
            && rows.Any(static r => r.Attribute == QueryAttributes.Type && r.Expression is { } e && !e.TrimStart().StartsWith("CREATE", StringComparison.OrdinalIgnoreCase)))
        {
            refusalName = "NotModelled.QueryDefDropOrAlterDdl";
            refusalDetail = "DROP TABLE / ALTER TABLE QueryDef is only recorded for ACCDB CreateQueryDef in evidence/r-def-expr-sql/sql-querydef-create-texts";
            return true;
        }
        refusalName = null;
        refusalDetail = null;
        return false;
    }

    private SavedQuery? FindSavedQueryForDispatch(string candidate)
    {
        CatalogSnapshot catalog = Catalog;
        IReadOnlyList<CatalogEntry> queryEntries = catalog.EntriesOfType(Format.Catalog.QueryObjectType);
        if (queryEntries.Count == 0)
        {
            _queryIndexCatalog = null;
            _queryEntryByKey = null;
            _queryIndexHasSpecialChars = false;
            return null;
        }
        if (!ReferenceEquals(_queryIndexCatalog, catalog) || _queryEntryByKey is null)
        {
            var map = new Dictionary<string, CatalogEntry>(queryEntries.Count, StringComparer.OrdinalIgnoreCase);
            bool hasSpecial = false;
            for (int i = 0; i < queryEntries.Count; i++)
            {
                CatalogEntry e = queryEntries[i];
                if (QueryCatalog.IsInternalMvfHelper(e))
                {
                    continue;
                }
                string key = SchemaWriter.TablesContainerNameKey(e.Name);
                map.TryAdd(key, e);
                if (!hasSpecial && !IsPlainGeneralAscii(e.Name))
                {
                    hasSpecial = true;
                }
            }
            _queryEntryByKey = map;
            _queryIndexHasSpecialChars = hasSpecial;
            _queryIndexCatalog = catalog;
        }
        if (_queryEntryByKey.Count == 0)
        {
            return null;
        }

        // Only use direct dictionary dispatch (hits and misses) in domains where TablesContainerNameKey
        // equality is strictly equivalent to TablesContainerEntryMatches (avoiding precedence inversions
        // such as Turkish Qİ vs QI where a collation match precedes a direct OrdinalIgnoreCase hit).
        bool useDirectKeyLookup = candidate.AsSpan().TrimEnd(' ').Length > 64
            || Collation is not { } order
            || (!_queryIndexHasSpecialChars
                && order.Order.Identifier == TextSortOrder.GeneralIdentifier
                && order.Order.Version is 0 or 1
                && IsPlainGeneralAscii(candidate));
        if (useDirectKeyLookup)
        {
            string candidateKey = SchemaWriter.TablesContainerNameKey(candidate);
            return _queryEntryByKey.TryGetValue(candidateKey, out CatalogEntry? directHit)
                ? ResolveLoadedSavedQuery(directHit, candidate)
                : null;
        }
        for (int i = 0; i < queryEntries.Count; i++)
        {
            CatalogEntry e = queryEntries[i];
            if (!QueryCatalog.IsInternalMvfHelper(e) && TablesContainerEntryMatches(e.Name, candidate))
            {
                return ResolveLoadedSavedQuery(e, candidate);
            }
        }
        return null;
    }

    private SavedQuery? ResolveLoadedSavedQuery(CatalogEntry entry, string candidate)
    {
        if (Queries is not { } loaded)
        {
            return null;
        }
        if (loaded.FindById(entry.Id) is { } byId && TablesContainerEntryMatches(byId.Name, candidate))
        {
            return byId;
        }
        return loaded.Queries.FirstOrDefault(q => TablesContainerEntryMatches(q.Name, candidate));
    }

    private static bool IsPlainGeneralAscii(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x20 || c > 0x7E || c == '-' || c == '\'')
            {
                return false;
            }
        }
        return true;
    }

    private bool TablesContainerEntryMatches(string existing, string candidate)
    {
        if (SchemaWriter.TablesContainerNamesEqual(existing, candidate))
        {
            return true;
        }
        if (candidate.AsSpan().TrimEnd(' ').Length > 64)
        {
            return false;
        }
        return Collation is { } order && order.TryCompare(existing, candidate, out int cmp) && cmp == 0;
    }

    /// <summary>
    /// DAO <c>QueryDef.Connect</c> put on a saved query (W-07/saved-definition, R-CAT-1 CAT-Q;
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-mdb</c>): setting an <c>ODBC;...</c>
    /// connection string on a saved SELECT or PassThrough query rewrites <c>MSysQueries</c> + <c>MSysObjects.DateUpdate</c>
    /// immediately (+1 on page 0) and queues <c>MSysQueries</c> TableDef counts + <c>MSysObjects.Flags</c> (<c>0x00 -> 0x70</c>)
    /// for Close while preserving the pre-change session <c>Type</c>; setting <c>""</c> on a PassThrough query recompiles
    /// the stored SQL back to SELECT (<c>0x70 -> 0x00</c> at Close).
    /// </summary>
    internal CallResult UpdateQueryDefConnect(QueryDefObject queryDef, SavedQuery existing, string connect)
    {
        if (ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectPutReadOnly",
                "QueryDef.Connect put on a read-only Database (ACE's refusal is not recorded)"));
        }
        if (InheritedWritable)
        {
            return InheritedWriteRefusal("QueryDef.Connect put");
        }
        TransactionCoordinator workspace = _workspace.Transactions;
        if (workspace.Depth > 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectPutInTxn",
                "QueryDef.Connect put inside BeginTrans is not recorded (evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb)"));
        }
        if (workspace.IsExclusiveSession(Cache))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectPutExclusive",
                "QueryDef.Connect put in an exclusive session is not recorded (evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-put-connect-returns-mdb)"));
        }
        if (existing.Family is not (QueryFamily.Select or QueryFamily.PassThrough))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectPutFamily",
                $"QueryDef.Connect put on saved {existing.Family?.ToString() ?? $"flag 0x{existing.FlagClass:X2}"} query is not recorded (only SELECT and PassThrough are recorded in evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-put-connect-returns-mdb)"));
        }
        bool clearingConnect = connect.Length == 0;
        if (clearingConnect)
        {
            if (existing.Family != QueryFamily.PassThrough)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryDefConnectClearOnNonPassThrough",
                    "QueryDef.Connect = '' on a saved non-PassThrough query is not recorded (evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb)"));
            }
        }
        else if (!connect.StartsWith("ODBC;", StringComparison.OrdinalIgnoreCase))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectPutNonOdbc",
                "QueryDef.Connect put with a non-ODBC connect string on a saved QueryDef is not recorded (only 'ODBC;...' and '' are recorded in evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-put-connect-returns-mdb)"));
        }

        RenderedSql rendered = QueryDefinitionCompiler.RenderSql(existing);
        if (rendered.Text is not { Length: > 0 } currentSql)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectPutSqlShape",
                $"QueryDef.Connect put on '{existing.Name}': {rendered.NotModelled ?? "stored SQL could not be rendered"}"));
        }
        if (existing.Family == QueryFamily.PassThrough && !IsLeadingSelectKeyword(currentSql))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectPutPassThroughNonSelect",
                "QueryDef.Connect put on a saved pass-through query with non-SELECT SQL is not recorded (qualified.md R-CAT-1 CAT-Q r-q45 Open; evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-put-connect-returns-mdb)"));
        }

        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(
            currentSql,
            connect: clearingConnect ? null : connect);
        if (!compiled.Succeeded)
        {
            SqlFailure f = compiled.Failure!;
            return f.IsNotModelled
                ? CallResult.Fail(Failure.NotModelled(f.NotModelled!, f.Message))
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryDefConnectClearInvalidJetSql",
                    $"QueryDef.Connect = '' on stored SQL failing Jet parse ({f.Number}: {f.Message}) is not recorded (evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-put-connect-returns-mdb)"));
        }
        if (clearingConnect && compiled.Family != QueryFamily.Select)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectClearTargetFamily",
                $"QueryDef.Connect = '' recompiling to {compiled.Family} is not recorded (only PassThrough -> SELECT is recorded in evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-put-connect-returns-mdb)"));
        }
        if (compiled.Rows!.Any(static r => r.Attribute == QueryAttributes.Parameter && r.Flag is 19 or 20))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefConnectPutParameterType",
                "QueryDef.Connect put with PARAMETERS BigInt (19) or DateTime2 (20) is not recorded"));
        }
        if (HasAccdbOnlyCreateQueryDefShape(compiled, out string? accdbOnlyConnRefusalName, out string? accdbOnlyConnRefusalDetail))
        {
            return CallResult.Fail(Failure.NotModelled(accdbOnlyConnRefusalName!, "QueryDef.Connect put: " + accdbOnlyConnRefusalDetail));
        }
        if (OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Connect put: " + writerFailure));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        var request = new UpdateQueryDefSqlRequest(existing.Name, compiled.Family, compiled.Rows!);
        SchemaOutcome outcome = RunSchemaWithAutoSealRetry(workspace, writer, w => w.UpdateQueryDefSql(workspace, request, nowBits), "QueryDef.Connect put", out CallResult? autoSealFail);
        if (autoSealFail is { } sealFail)
        {
            return sealFail;
        }
        if (outcome.Refused is { } refused)
        {
            if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } staleRefused)
            {
                return CallResult.Fail(Failure.NotImplemented(staleRefused));
            }
            return refused.Error switch
            {
                3265 => CallResult.Fail(Failure.Dao(3265, "DAO.QueryDef", DaoErrors.ItemNotFound)),
                _ => CallResult.Fail(Failure.NotImplemented("QueryDef.Connect put: " + refused.NotWritten)),
            };
        }
        AcceptOutcome accepted = outcome.Accepted;
        if (outcome.PublishedAny && SchemaPublished(outcome.ExtentPages) is { } stale)
        {
            return CallResult.Fail(Failure.NotImplemented(stale));
        }
        if (accepted.Error is { } error)
        {
            return EditPublication.Published(error);
        }
        if (accepted.Open != MutationOpen.None)
        {
            return EditPublication.Open(accepted.Open, accepted.Detail);
        }
        Engine.IdleCalledForDeferredQueryDef = false;

        if (Queries?.Queries.FirstOrDefault(q => q.Entry.Id == existing.Entry.Id) is not { } updatedQuery)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Connect put published the query, but it could not be read back from MSysQueries: " + _queriesFailure));
        }

        int? priorType = queryDef.SessionTypeOverride ?? (existing.Family is { } oldFamily ? (int)oldFamily : null);
        if (priorType is int sessionType)
        {
            _sessionQueryTypeOverrides.TryAdd(existing.Entry.Id, sessionType);
        }
        _sessionSavedSqlOverrides.Remove(existing.Entry.Id);
        SqlSchemaGeneration++;
        queryDef.ApplySavedSqlUpdate(updatedQuery, verbatimSql: null);
        _queryDefs?.Relist();
        return CallResult.Nothing;
    }

    private static bool IsLeadingSelectKeyword(string sql)
    {
        ReadOnlySpan<char> trimmed = sql.AsSpan().TrimStart();
        return trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            && (trimmed.Length == 6 || (!char.IsLetterOrDigit(trimmed[6]) && trimmed[6] != '_'));
    }

    internal void ForgetSqlCache() => _sql?.Forget();

    internal bool HasTableTypeHold(string table)
    {
        foreach (IDatabaseRecordset r in _recordsets)
        {
            if (r is RecordsetObject { RecordsetType: 1 } && r.Holds(table) == TableHold.Locked)
            {
                return true;
            }
        }
        foreach (DatabaseObject d in Engine.Sessions)
        {
            if (d.Closed || ReferenceEquals(d, this) || !ReferenceEquals(d._pooled, _pooled))
            {
                continue;
            }
            foreach (IDatabaseRecordset r in d._recordsets)
            {
                if (r is RecordsetObject { RecordsetType: 1 } && r.Holds(table) == TableHold.Locked)
                {
                    return true;
                }
            }
        }
        return false;
    }
}

/// <summary>
/// <c>Database.Recordsets</c> (<c>r-dao-1b/db-members-accdb</c>, <c>r-dao-1b/db-members-mdb</c>,
/// <c>r-dao-1b/querydef-state-after-execute</c>): the live list of open Recordsets of this Database.
/// </summary>
internal sealed unsafe class RecordsetsObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Recordsets;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => Live(self, r => Int16(r._database!.OpenRecordsets.Count)))
        .Get("Item", (self, args) => Live(self, _ => CallResult.Fail(Failure.NotModelled("NotModelled.RecordsetsItem", "Database.Recordsets.Item is not recorded (r-dao-1b/db-members-* and querydef-state-after-execute only read Count)"))))
        .Method("Refresh", (self, args) => Live(self, _ => CallResult.Fail(Failure.NotModelled("NotModelled.RecordsetsRefresh", "Database.Recordsets.Refresh is not recorded"))));

    private DatabaseObject? _database;
    private bool _ownerReleased;

    public RecordsetsObject(DatabaseObject database) : base(Decl, Vtable, database.Engine, "DAO.Recordsets")
    {
        _database = database;
    }

    internal void DetachOwner(bool fromFinalRelease = false)
    {
        _database = null;
        _ownerReleased |= fromFinalRelease;
    }

    public override bool Invalid => _ownerReleased || _database is null || _database.Closed;

    protected override OperationTable Table => Operations;

    private static CallResult Live(ComObject self, Func<RecordsetsObject, CallResult> op)
    {
        var r = (RecordsetsObject)self;
        if (r._ownerReleased)
        {
            return r.Fail(3420, DaoErrors.ObjectInvalid);
        }
        return r._database is null || r._database.Closed
            ? CallResult.Fail(Failure.NotModelled("NotModelled.RecordsetsClosed", "Database.Recordsets after Database.Close is not recorded"))
            : op(r);
    }
}