using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Sql.Planning;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Odbc;

/// <summary>
/// <see cref="ComSqlDatabase"/> subclass exposing <see cref="OdbcOpenDatabase.ActivePlanCache"/> and
/// <see cref="ISqlDatabase.SchemaGeneration"/> without modifying unowned <c>CalcDb.Com.Core</c> (Perf-7, W-L6, W-14).
/// </summary>
internal sealed class OdbcSqlDatabase(OdbcOpenDatabase db) : ComSqlDatabase(db), ISqlDatabase
{
    public override PreparedPlanCache? PlanCache => db.ActivePlanCache;

    public override long SchemaGeneration => db.Transactions.Depth == 0 ? db.PlanCache.CurrentSchemaGeneration : 0;
}

/// <summary>
/// Owned open database handle held by a connected <see cref="OdbcConnectionHandle"/> directly over shared
/// <c>CalcDb.Storage</c> / <c>CalcDb.Format</c> / <c>CalcDb.Catalog</c> / <c>CalcDb.Isam</c> / <c>CalcDb.Sql</c>
/// (<see cref="ComDatabaseSession"/>, <see cref="TransactionCoordinator"/>, <see cref="ComSqlDatabase"/>;
/// II-14 §§31–36; II-16 §23: never forwarding through DAO, ADO, or OLE DB).
/// </summary>
internal sealed class OdbcOpenDatabase : ISqlSessionHost, IDisposable
{
    private const int DefaultCachePages = 16_384;

    /// <summary>
    /// Process-local lock, committed-page, and schema-change refresh coordinator shared across simultaneously open
    /// <see cref="OdbcOpenDatabase"/> connections to the same canonical file path, enforcing genuine
    /// <c>SQL_TXN_READ_COMMITTED</c> visibility between sibling ODBC connections without coupling to DAO/ADO.
    /// </summary>
    private sealed class OdbcPathCoordinator
    {
        private static readonly Lock RegistryGate = new();
        private static readonly Dictionary<string, OdbcPathCoordinator> Active = new(StringComparer.OrdinalIgnoreCase);

        private readonly Lock _gate = new();
        private readonly string _fullPath;
        private readonly HashSet<OdbcOpenDatabase> _sessions = [];
        private int _refs;

        private OdbcPathCoordinator(string fullPath)
        {
            _fullPath = fullPath;
        }

        public LocalLockManager Locks { get; } = new();

        public static OdbcPathCoordinator Acquire(string fullPath)
        {
            lock (RegistryGate)
            {
                if (!Active.TryGetValue(fullPath, out OdbcPathCoordinator? coord))
                {
                    coord = new OdbcPathCoordinator(fullPath);
                    Active.Add(fullPath, coord);
                }
                coord._refs++;
                return coord;
            }
        }

        public void Register(OdbcOpenDatabase db)
        {
            lock (_gate)
            {
                _sessions.Add(db);
            }
        }

        public void UnregisterAndRelease(OdbcOpenDatabase? db)
        {
            if (db is not null)
            {
                lock (_gate)
                {
                    _sessions.Remove(db);
                }
            }
            lock (RegistryGate)
            {
                _refs--;
                if (_refs <= 0)
                {
                    Active.Remove(_fullPath);
                }
            }
        }

        public void NotifyDiskWrite(OdbcOpenDatabase writer, IReadOnlyCollection<ulong> pages, ulong extentPages)
        {
            OdbcOpenDatabase[] peers;
            lock (_gate)
            {
                if (_sessions.Count <= 1)
                {
                    return;
                }
                peers = [.. _sessions];
            }

            foreach (OdbcOpenDatabase peer in peers)
            {
                if (ReferenceEquals(peer, writer))
                {
                    continue;
                }
                peer.RecordExternalDiskWrite(pages, extentPages);
            }
        }

        public void NotifySchemaChanged(OdbcOpenDatabase writer)
        {
            OdbcOpenDatabase[] peers;
            lock (_gate)
            {
                if (_sessions.Count <= 1)
                {
                    return;
                }
                peers = [.. _sessions];
            }

            foreach (OdbcOpenDatabase peer in peers)
            {
                if (ReferenceEquals(peer, writer))
                {
                    continue;
                }
                peer.RecordExternalSchemaChange();
            }
        }
    }

    private readonly OdbcPathCoordinator _pathCoordinator;
    private readonly ComDatabaseSession _session;
    private readonly PreparedPlanCache _planCache = new();
    private readonly ComSqlDatabase _sqlDatabase;
    private readonly Func<string, bool>? _isTableInUse;
    private readonly Lock _externalRefreshGate = new();
    private readonly Lock _txnLockGate = new();
    private List<ulong>? _txnExternalDdlLocks;
    private List<ulong>? _txnExternalPageLocks;
    private readonly HashSet<ulong> _pendingExternalPages = [];
    private ulong _pendingExternalExtent;
    private bool _pendingExternalSchemaReload;

    // Overlay-scoped schema caches for uncommitted depth-1 manual-transaction DDL (Gate 4 Finding 1).
    private CatalogSnapshot? _overlayCatalog;
    private IReadOnlyList<Relationship>? _overlayRelationships;
    private Dictionary<int, TableEditContext>? _overlayEditContexts;
    private List<MutationSemantics>? _retiredOverlaySemantics;
    private CatalogRelationshipContext? _overlayRelationshipContext;
    private ExpressionRuleBinder? _overlayRuleBinder;

    private QueryCatalog? _queries;
    private bool _queriesLoaded;
    private bool _disposed;

    private OdbcOpenDatabase(
        string fullPath,
        bool isReadOnly,
        OdbcPathCoordinator pathCoordinator,
        ComDatabaseSession session,
        SessionFile file,
        TransactionCoordinator transactions,
        Func<string, bool>? isTableInUse)
    {
        FullPath = fullPath;
        IsReadOnly = isReadOnly;
        _pathCoordinator = pathCoordinator;
        _session = session;
        Transactions = transactions;
        _isTableInUse = isTableInUse;
        _sqlDatabase = new OdbcSqlDatabase(this);

        file.OnPagesWritten = (pages, extentPages) => _pathCoordinator.NotifyDiskWrite(this, pages, extentPages);
        _pathCoordinator.Register(this);
    }

    public string FullPath { get; }
    public bool IsReadOnly { get; }
    public ComDatabaseSession Session => _session;
    public TransactionCoordinator Transactions { get; }
    public PageCache Cache => _session.Cache;
    public FileProfile Profile => _session.Profile;
    public FormatDescriptor Format => _session.Format;
    public DatabaseHeader Header => _session.Header;
    public TextSortOrder? SortOrder => _session.Header.SortOrder;

    private bool HasActiveOverlaySchema =>
        Transactions.HasSchemaChanges(_session.Cache) && Transactions.OverlayOf(_session.Cache) is not null;

    public CatalogSnapshot Catalog => HasActiveOverlaySchema
        ? _overlayCatalog ??= CatalogBootstrap.Open(
            Cache,
            Format,
            PageCount,
            out _,
            readProperties: true,
            overlay: Transactions.OverlayOf(Cache)) ?? _session.Catalog
        : _session.Catalog;

    public ulong PageCount => Transactions.OverlayOf(_session.Cache) is { } overlay
        ? PageAllocator.ExtentOf(_session.Cache, _session.PageCount, overlay)
        : _session.PageCount;

    public bool ReadOnly => IsReadOnly;
    public ISqlDatabase SqlDatabase => _sqlDatabase;
    public ISqlSchemaDatabase SqlSchemaDatabase => _sqlDatabase;
    internal ComSqlDatabase ComSql => _sqlDatabase;
    internal PreparedPlanCache PlanCache => _planCache;
    internal PreparedPlanCache? ActivePlanCache => Transactions.Depth == 0 ? _planCache : null;

    public QueryCatalog? Queries
    {
        get
        {
            if (!_queriesLoaded)
            {
                _queriesLoaded = true;
                _queries = QueryCatalog.Read(Cache, Format, Catalog, PageCount, out _, HasActiveOverlaySchema ? Transactions.OverlayOf(Cache) : null);
            }
            return _queries;
        }
    }

    public static bool TryOpen(
        string dbqPath,
        string databasePassword,
        bool isReadOnly,
        Func<string, bool>? isTableInUse,
        out OdbcOpenDatabase? database,
        out string sqlState,
        out int nativeError,
        out string message,
        out string? refusalReason)
    {
        database = null;
        refusalReason = null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(dbqPath);
        }
        catch (Exception ex)
        {
            sqlState = "HY000";
            nativeError = -1811;
            message = $"Invalid database path '{dbqPath}': {ex.Message}";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            // r-oledb-odbc/odbc-path-free-connections: nonexistent Dbq fails with invalid path diagnostic.
            sqlState = "HY000";
            nativeError = -1811;
            message = $"Could not find file '{fullPath}'.";
            return false;
        }

        if (FileSessionPool.FindCoordinator(fullPath) is { } existingCoord
            && existingCoord.HasExclusiveConflict(EngineKind.Dao, exclusive: false, readOnly: isReadOnly, out _, out _, out _, out _))
        {
            sqlState = "HY000";
            nativeError = -1032;
            message = $"Could not use '{fullPath}'; file already in use.";
            return false;
        }

        Admission admission = isReadOnly ? Admission.SharedReadOnly : Admission.SharedReadWrite;
        if (SessionFile.Open(fullPath, admission, out var openResult) is not { } file)
        {
            sqlState = "HY000";
            nativeError = -1032;
            message = $"Could not open file '{fullPath}' ({openResult}).";
            return false;
        }

        bool kept = false;
        LockFile? lockFile = null;
        EncryptedDatabaseFile? encryptedFile = null;
        OdbcPathCoordinator? coordinator = null;
        ComDatabaseSession? session = null;
        TransactionCoordinator? transactions = null;
        try
        {
            byte[] headerBytes = new byte[4096];
            if (file.GetExtent() < (ulong)headerBytes.Length ||
                file.ReadAt(0, headerBytes).Status != TransferStatus.Complete)
            {
                sqlState = "HY000";
                nativeError = -1028;
                message = $"Unrecognized database format '{fullPath}'.";
                return false;
            }

            ProfileRefusal refusal = ProfileSelector.Select(headerBytes, out FileProfile? profile);
            if (profile is null)
            {
                refusalReason = $"NotModelled.OdbcFileProfile({refusal})";
                sqlState = "HY000";
                nativeError = -1028;
                message = $"Unrecognized or unsupported database format ({refusal}) for '{fullPath}'.";
                return false;
            }

            FormatDescriptor format = profile.Descriptor;
            if (!DatabaseProtection.TryAuthenticate(
                    headerBytes,
                    databasePassword,
                    out DatabaseProtectionInfo? protInfo,
                    out IFormatPageCipher cipher,
                    out string? authFailure,
                    format))
            {
                if (protInfo?.Kind == DatabaseProtectionKind.UnsupportedProvider)
                {
                    refusalReason = "NotModelled.UnsupportedCryptoProvider";
                    sqlState = "HY000";
                    nativeError = -1905;
                    message = authFailure ?? "Unsupported database encryption provider.";
                    return false;
                }
                sqlState = "28000";
                nativeError = -1905;
                message = authFailure ?? "Not a valid password.";
                return false;
            }

            ulong pageCount = file.GetExtent() / (ulong)format.PageSize;
            if (pageCount > LargeFileMode.LargeFileMaxPages)
            {
                sqlState = "HY000";
                nativeError = -1028;
                message = $"Database '{fullPath}' ({pageCount} pages) exceeds the 64 GiB RowLocator ceiling.";
                return false;
            }
            if (!profile.IsLargeFileSealed && pageCount > LargeFileMode.StandardMaxPages && !isReadOnly)
            {
                // Astra C1 (LFM-OVER2G): never admit an unsealed oversized file for ordinary shared RW mutation.
                refusalReason = "Refused.UnsealedOversizedRecovery";
                sqlState = "HY000";
                nativeError = -1028;
                message = $"Cannot open unsealed oversized database '{fullPath}' ({pageCount} pages > {LargeFileMode.StandardMaxPages} without Page 0 0x80 seal; Astra C1 UnsealedOversizedRecovery) for shared read-write access.";
                return false;
            }

            // BUG-PEER-LOCK-ADMISSION (W-11/W-12/W-L6): shared writable ODBC opens MUST acquire a companion
            // .laccdb/.ldb lock slot before catalog bootstrap; shared read-only opens join when permitted and
            // continue without a lock file only when the directory/lock file is access-denied or write-protected.
            lockFile = LockFile.Join(fullPath, Environment.MachineName, "Admin", out int? lockError);
            if (lockFile is null && (!isReadOnly || lockError is not (5 or 19)))
            {
                sqlState = "HY000";
                nativeError = -1032;
                message = $"Could not lock file '{LockFile.PathFor(fullPath)}' (Win32 {lockError}).";
                return false;
            }

            DatabaseHeader header = DatabaseHeader.Decode(headerBytes, format);
            ulong initialExtentLimit = profile.IsAce && (profile.IsLargeFileSealed || pageCount > LargeFileMode.StandardMaxPages)
                ? LargeFileMode.LargeFileMaxExtentBytes
                : LargeFileMode.StandardMaxExtentBytes;
            coordinator = OdbcPathCoordinator.Acquire(fullPath);
            PageCache cache = file.CreateCache(
                format.PageSize,
                DefaultCachePages,
                coordinator.Locks,
                cipher,
                out encryptedFile,
                extentPolicy: new FileExtentPolicy(initialExtentLimit));
            CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pageCount, out CatalogFailure? catFail, readProperties: true);
            if (catalog is null)
            {
                sqlState = "HY000";
                nativeError = -1028;
                message = catFail?.Detail ?? $"Failed to read system catalog from '{fullPath}'.";
                return false;
            }

            session = new ComDatabaseSession(
                file,
                lockFile,
                cache,
                profile,
                header,
                pageCount,
                catalog,
                readOnly: isReadOnly,
                ownerLabel: "ODBC connection",
                exclusive: false,
                encryptedFile: encryptedFile);
            if (lockFile is not null)
            {
                session.ConfigureDatabaseLockMode(preferRowLevel: false);
            }

            LockerId locker = ComDatabaseSession.NextLocker();
            transactions = new TransactionCoordinator(locker)
            {
                Publisher = isReadOnly ? null : new PoolCoordinatedPublicationTarget(fullPath, new LockerAttributedPublicationTarget(session, locker), "ODBC"),
                WaitPolicy = LockWaitPolicy.Default,
            };

            database = new OdbcOpenDatabase(fullPath, isReadOnly, coordinator, session, file, transactions, isTableInUse);
            kept = true;
            sqlState = "00000";
            nativeError = 0;
            message = string.Empty;
            return true;
        }
        finally
        {
            if (!kept)
            {
                transactions?.Dispose();
                if (session is not null)
                {
                    session.DisposeAll();
                }
                else
                {
                    lockFile?.Dispose();
                    file.Dispose();
                }
                encryptedFile?.Dispose();
                if (coordinator is not null)
                {
                    coordinator.UnregisterAndRelease(null);
                }
            }
        }
    }

    public ExpressionContext CreateExpressionContext(ExpressionUse use) => _session.CreateExpressionContext(use);

    public TableDefinition? Definition(CatalogEntry entry, out string? failure)
    {
        if (HasActiveOverlaySchema && Transactions.OverlayOf(Cache) is { } overlay)
        {
            return ComDatabaseSession.DecodeTableDefinition(
                new PageSource(Cache, overlay),
                Format,
                entry,
                () => _session.Blob(entry, out _),
                out failure);
        }
        return _session.Definition(entry, out failure);
    }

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
        PropertyBlob? blob = _session.Blob(entry, out failure);
        if (failure is not null)
        {
            return null;
        }
        if (Relationships(out failure) is not { } relationships)
        {
            return null;
        }
        if (_session.CheckConstraints(out failure, Transactions.OverlayOf(Cache), Catalog, PageCount) is not { } checkConstraints)
        {
            return null;
        }

        ulong extent = PageCount;
        _overlayRuleBinder ??= new ExpressionRuleBinder(CreateExpressionContext(ExpressionUse.Query));
        MutationSemantics semantics = MutationSemantics.Compile(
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
            TableEditContext context = new(
                semantics,
                new StoredUniqueProbe(Cache, Format, table, extent),
                SessionLocale.Lcid,
                relProbe is not null,
                new TableFootprints(Cache, Format, table, extent),
                relProbe);
            if (semantics.HasAppendOnlyColumns)
            {
                IMutationRuleBinder binder = _overlayRuleBinder;
                int tableId = entry.Id;
                CatalogSnapshot snap = Catalog;
                ulong ext = extent;
                context.AfterRowMutation = (ws, kind, newVals, oldVals) =>
                    ComplexVersionHistory.RecordIfNeeded(Cache, Format, snap, ext, SessionLocale.Lcid, semantics, tableId, binder, ws, kind, newVals, oldVals);
            }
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
        CatalogEntry? entry = Catalog.LocalTables(Format).FirstOrDefault(e =>
            CatalogRelationshipContext.NamesEqual(e.Name, tableName));
        return entry is null ? null : EditContext(entry, out _);
    }

    public SchemaWriter? OpenSchemaWriter(out string? failure)
    {
        if (Transactions.OverlayOf(Cache) is { } overlay)
        {
            if (_session.SchemaFailure is { } stale)
            {
                failure = stale;
                return null;
            }
            failure = null;
            return new SchemaWriter(Cache, Format, Catalog, PageCount, Header.SortOrder, overlay);
        }
        return _session.OpenSchemaWriter(out failure);
    }

    public void SqlSchemaPublished(ulong extentPages)
    {
        // Inside an uncommitted manual transaction: refresh only overlay schema caches without inflating
        // committed _session._extentPages or broadcasting uncommitted DDL to sibling connections (Gate 4 Finding 1).
        if (Transactions.Depth > 0)
        {
            InvalidateSqlCache();
            return;
        }

        _session.SqlSchemaPublished(
            extentPages,
            IsTableInUse,
            onCatalogReloaded: InvalidateSqlCache);
        _pathCoordinator.NotifySchemaChanged(this);
    }

    public void OnCommittedSchemaChanges()
    {
        ClearOverlaySchemaCache();
        SqlSchemaPublished(Cache.KnownExtentPages);
    }

    public void ClearOverlaySchemaCache(bool forceDisposeAll = false)
    {
        _overlayCatalog = null;
        _overlayRelationships = null;
        _queries = null;
        _queriesLoaded = false;

        if (_overlayEditContexts is not null)
        {
            foreach (TableEditContext ctx in _overlayEditContexts.Values)
            {
                if (!forceDisposeAll && IsTableInUse(ctx.Semantics.TableName))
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
    }

    public void InvalidateSqlCache()
    {
        ClearOverlaySchemaCache();
        _sqlDatabase.Forget();
        _planCache.InvalidateSchema();
    }

    public IReadOnlyList<Relationship>? Relationships(out string? failure)
    {
        if (!HasActiveOverlaySchema)
        {
            return _session.Relationships(out failure);
        }
        failure = null;
        if (_overlayRelationships is null)
        {
            _overlayRelationships = RelationshipCatalog.Read(Cache, Format, Catalog, PageCount, out failure, Transactions.OverlayOf(Cache));
            if (_overlayRelationships is null)
            {
                failure = "MSysRelationships cannot be read: " + failure;
            }
        }
        return _overlayRelationships;
    }

    public bool IsTableInUse(string tableName) =>
        _isTableInUse is not null && _isTableInUse(tableName);

    /// <summary>
    /// Refreshes clean cached pages and schema snapshots written to disk by sibling ODBC connections so each
    /// connection observes committed updates immediately (<c>SQL_TXN_READ_COMMITTED</c>) without seeing uncommitted overlays.
    /// </summary>
    public void RefreshExternalCommittedWrites()
    {
        ulong[] pages;
        ulong extent;
        bool schemaReload;
        lock (_externalRefreshGate)
        {
            if (_pendingExternalPages.Count == 0 && _pendingExternalExtent == 0 && !_pendingExternalSchemaReload)
            {
                return;
            }
            pages = [.. _pendingExternalPages];
            extent = _pendingExternalExtent;
            schemaReload = _pendingExternalSchemaReload;
            _pendingExternalPages.Clear();
            _pendingExternalExtent = 0;
            _pendingExternalSchemaReload = false;
        }

        if (!schemaReload)
        {
            foreach (ulong pg in pages)
            {
                if (pg <= 2)
                {
                    schemaReload = true;
                    break;
                }
            }
        }

        if (extent > Cache.KnownExtentPages)
        {
            Cache.NoteExtent(extent);
        }

        if (pages.Length > 0)
        {
            ExternalInvalidationReceipt receipt = Cache.RefreshFromFile(pages);
            if (receipt.SessionClosed)
            {
                return;
            }
            if (receipt.SkippedActiveLoadPages.Count > 0)
            {
                lock (_externalRefreshGate)
                {
                    foreach (ulong skipped in receipt.SkippedActiveLoadPages)
                    {
                        _pendingExternalPages.Add(skipped);
                    }
                    if (extent > _pendingExternalExtent)
                    {
                        _pendingExternalExtent = extent;
                    }
                    if (schemaReload)
                    {
                        _pendingExternalSchemaReload = true;
                    }
                }
            }
        }

        if (schemaReload)
        {
            _session.ReloadCatalogFromCache(IsTableInUse, InvalidateSqlCache);
        }
        else if (pages.Length > 0)
        {
            InvalidateSqlCache();
        }
    }

    public void RefreshBeforeWrite(bool allPages)
    {
        RefreshExternalCommittedWrites();
        _session.RefreshBeforeWrite(allPages);
    }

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
        ExternalSqlLockGuard.ReleasePageLocks(_session, pageLocks);
        ExternalSqlLockGuard.ReleaseDdlLocks(_session, ddlLocks);
    }

    internal void RecordExternalDiskWrite(IReadOnlyCollection<ulong> pages, ulong extentPages)
    {
        lock (_externalRefreshGate)
        {
            foreach (ulong p in pages)
            {
                _pendingExternalPages.Add(p);
            }
            if (extentPages > _pendingExternalExtent)
            {
                _pendingExternalExtent = extentPages;
            }
        }
    }

    private void RecordExternalSchemaChange()
    {
        lock (_externalRefreshGate)
        {
            _pendingExternalSchemaReload = true;
        }
    }

    /// <summary>
    /// Resolves a local user table definition directly over shared <c>CalcDb.Catalog</c>/<c>CalcDb.Format</c>.
    /// </summary>
    public bool TryResolveTable(string tableName, out CatalogEntry? entry, out TableDefinition? definition, out string? failure)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RefreshExternalCommittedWrites();
        entry = Catalog.LocalTables(Format).FirstOrDefault(e =>
            string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            definition = null;
            failure = $"Table '{tableName}' not found.";
            return false;
        }
        definition = Definition(entry, out failure);
        return definition is not null;
    }

    public void Dispose() => Dispose(skipCloseCommit: false);

    public void Dispose(bool skipCloseCommit)
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            if (!IsReadOnly && !skipCloseCommit && Transactions.UnresolvedAttempts.Count == 0 && Transactions.Depth == 0)
            {
                _session.CloseCommit(Transactions);
            }
        }
        catch (Exception)
        {
            // Never throw across SQLDisconnect/Dispose cleanup.
        }
        finally
        {
            ReleaseAllTxnExternalLocks();
            ClearOverlaySchemaCache(forceDisposeAll: true);
            _planCache.Clear();
            _sqlDatabase.Dispose();
            Transactions.Dispose();
            _session.DisposeAll();
            _session.EncryptedFile?.Dispose();
            _pathCoordinator.UnregisterAndRelease(this);
        }
    }

    internal bool HasPendingExternalPage(ulong page)
    {
        lock (_externalRefreshGate)
        {
            return _pendingExternalPages.Contains(page);
        }
    }

    internal static OdbcOpenDatabase CreateFromSession(string fullPath, ComDatabaseSession session, SessionFile file, bool isReadOnly = true)
    {
        OdbcPathCoordinator coordinator = OdbcPathCoordinator.Acquire(fullPath);
        try
        {
            var transactions = new TransactionCoordinator(ComDatabaseSession.NextLocker())
            {
                Publisher = null,
                WaitPolicy = LockWaitPolicy.Default,
            };
            return new OdbcOpenDatabase(fullPath, isReadOnly, coordinator, session, file, transactions, isTableInUse: null);
        }
        catch
        {
            coordinator.UnregisterAndRelease(null);
            throw;
        }
    }
}
