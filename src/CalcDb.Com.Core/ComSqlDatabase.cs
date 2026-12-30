using System.Text;
using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values.Scalar;
using CalcDb.Sql.Planning;

namespace CalcDb.Com;

/// <summary>
/// Session surface shared by DAO and ADO to back the single <see cref="ComSqlDatabase"/> implementation of
/// <see cref="ISqlSchemaDatabase"/>.
/// </summary>
public interface ISqlSessionHost
{
    CatalogSnapshot Catalog { get; }

    FormatDescriptor Format { get; }

    PageCache Cache { get; }

    ulong PageCount { get; }

    bool ReadOnly { get; }

    TransactionCoordinator Transactions { get; }

    QueryCatalog? Queries { get; }

    ExpressionContext CreateExpressionContext(ExpressionUse use);

    TableDefinition? Definition(CatalogEntry entry, out string? failure);

    TableEditContext? EditContext(CatalogEntry entry, out string? failure);

    SchemaWriter? OpenSchemaWriter(out string? failure);

    void SqlSchemaPublished(ulong extentPages);

    IReadOnlyList<Relationship>? Relationships(out string? failure);

    bool IsTableInUse(string tableName);

    TextSortOrder? SortOrder => null;

    string? HostDatabasePath => null;

    ComDatabaseSession? AcquireLinkedSession(string databasePath, out LinkedTargetError error, out string? failure, out string fullPath, string? connect = null, bool exclusive = false)
    {
        error = LinkedTargetError.None;
        failure = null;
        fullPath = "";
        return null;
    }
}

/// <summary>Result of inspecting or opening an external ACCDB/MDB file referenced by an Access linked table.</summary>
public enum LinkedTargetError : byte
{
    None,
    FileNotFound,
    ObjectNotFound,
    UnrecognizedFormat,
    ReadFailure,
    FileInUse,
    LockedExclusively,
    InvalidPassword,
    OdbcLinkedTable,
    AttachExclusiveUnsupported,
}

/// <summary>
/// Read-only view of a linked external Access database file (type 6 <c>dbAttachedTable</c>;
/// <c>evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb</c> f814d88706.a1).
/// </summary>
public sealed class LinkedTargetSession : IDisposable
{
    private const int DefaultCachePages = 16_384;

    private SessionFile? _file;
    private EncryptedDatabaseFile? _encryptedFile;

    internal LinkedTargetSession(
        SessionFile file,
        PageCache cache,
        FormatDescriptor format,
        DatabaseHeader header,
        ulong pageCount,
        CatalogSnapshot catalog,
        EncryptedDatabaseFile? encryptedFile = null)
    {
        _file = file;
        _encryptedFile = encryptedFile;
        Cache = cache;
        Format = format;
        Header = header;
        PageCount = pageCount;
        Catalog = catalog;
        Source = new PageSource(cache);
    }

    public PageCache Cache { get; }

    public FormatDescriptor Format { get; }

    public DatabaseHeader Header { get; }

    public ulong PageCount { get; }

    public CatalogSnapshot Catalog { get; }

    public PageSource Source { get; }

    public static LinkedTargetSession? Open(
        string fullPath,
        out LinkedTargetError error,
        out string? detail,
        string? password = null)
    {
        error = LinkedTargetError.None;
        detail = null;
        if (!File.Exists(fullPath))
        {
            error = LinkedTargetError.FileNotFound;
            detail = $"Could not find file '{fullPath}'.";
            return null;
        }
        // evidence/r-q50-jk44-ddl-vis/vis-dao-ado-admit-accdb, vis-dao-ado-admit-mdb, evidence/r-def-cat-txn/link-xproc-attach-exclusive-source:
        // refuse opening a linked target file held exclusively in-process (DAO exclusive or ADO Mode=12) rather than bypassing exclusion.
        if (FileSessionPool.FindCoordinator(fullPath) is { } existingCoord
            && existingCoord.HasExclusiveConflict(EngineKind.Dao, exclusive: false, readOnly: true, out _, out _, out _, out _))
        {
            error = LinkedTargetError.FileInUse;
            detail = $"Could not use '{fullPath}'; file already in use.";
            return null;
        }
        if (SessionFile.Open(fullPath, Admission.SharedReadOnly, out OpenResult opened) is not { } file)
        {
            error = opened.PathNotFound
                ? LinkedTargetError.FileNotFound
                : opened.SharingViolation
                    ? LinkedTargetError.LockedExclusively
                    : LinkedTargetError.ReadFailure;
            detail = opened.SharingViolation
                ? $"Could not use '{fullPath}'; file already in use."
                : $"cannot open linked database '{fullPath}' for reading (Win32 {opened.NativeError})";
            return null;
        }
        bool kept = false;
        EncryptedDatabaseFile? encryptedFile = null;
        try
        {
            byte[] headerBytes = new byte[4096];
            if (file.GetExtent() < (ulong)headerBytes.Length || file.ReadAt(0, headerBytes).Status != TransferStatus.Complete)
            {
                error = LinkedTargetError.UnrecognizedFormat;
                detail = $"linked database '{fullPath}' is shorter than one page or unreadable";
                return null;
            }
            ProfileRefusal refusal = ProfileSelector.Select(headerBytes, out FileProfile? profile);
            if (profile is null)
            {
                error = LinkedTargetError.UnrecognizedFormat;
                detail = $"linked database '{fullPath}' has an unrecorded file profile ({refusal})";
                return null;
            }
            FormatDescriptor format = profile.Descriptor;
            if (!DatabaseProtection.TryAuthenticate(headerBytes, password, out DatabaseProtectionInfo? protInfo, out IFormatPageCipher cipher, out _, format))
            {
                if (protInfo is null)
                {
                    error = LinkedTargetError.UnrecognizedFormat;
                    detail = $"linked database '{fullPath}' has an unrecognized database header";
                }
                else if (protInfo.Kind == DatabaseProtectionKind.UnsupportedProvider)
                {
                    error = LinkedTargetError.ReadFailure;
                    detail = protInfo.FailureDetail ?? $"linked database '{fullPath}' uses an unsupported encryption provider";
                }
                else if (protInfo.Kind is DatabaseProtectionKind.Jet4PasswordOnly or DatabaseProtectionKind.Jet4Encrypted or DatabaseProtectionKind.AccdbAgileEncrypted)
                {
                    error = LinkedTargetError.InvalidPassword;
                    detail = "Not a valid password.";
                }
                else
                {
                    error = LinkedTargetError.ReadFailure;
                    detail = protInfo.FailureDetail ?? $"linked database '{fullPath}' could not be authenticated ({protInfo.Kind})";
                }
                return null;
            }
            ulong pageCount = file.GetExtent() / (ulong)format.PageSize;
            if (pageCount > LargeFileMode.LargeFileMaxPages)
            {
                error = LinkedTargetError.ReadFailure;
                detail = $"linked database '{fullPath}' extent ({pageCount} pages) exceeds the 64 GiB RowLocator ceiling";
                return null;
            }
            ulong initialExtentLimit = profile.IsAce && (profile.IsLargeFileSealed || pageCount > LargeFileMode.StandardMaxPages)
                ? LargeFileMode.LargeFileMaxExtentBytes
                : LargeFileMode.StandardMaxExtentBytes;
            PageCache cache = file.CreateCache(
                format.PageSize,
                DefaultCachePages,
                locks: null,
                cipher,
                out encryptedFile,
                extentPolicy: new FileExtentPolicy(initialExtentLimit));
            CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pageCount, out CatalogFailure? catFail, readProperties: true);
            if (catalog is null)
            {
                error = LinkedTargetError.ReadFailure;
                detail = $"linked database '{fullPath}' catalog cannot be read ({catFail})";
                return null;
            }
            // Re-check exclusive conflict under coordinator after opening in case a concurrent exclusive open completed mid-read
            // (evidence/r-q50-jk44-ddl-vis/vis-dao-ado-admit-accdb, vis-dao-ado-admit-mdb, evidence/r-def-cat-txn/link-xproc-attach-exclusive-source).
            if (FileSessionPool.FindCoordinator(fullPath) is { } racedCoord
                && racedCoord.HasExclusiveConflict(EngineKind.Dao, exclusive: false, readOnly: true, out _, out _, out _, out _))
            {
                error = LinkedTargetError.FileInUse;
                detail = $"Could not use '{fullPath}'; file already in use.";
                return null;
            }
            kept = true;
            return new LinkedTargetSession(file, cache, format, DatabaseHeader.Decode(headerBytes, format), pageCount, catalog, encryptedFile);
        }
        finally
        {
            if (!kept)
            {
                encryptedFile?.Dispose();
                file.Dispose();
            }
        }
    }

    public bool TryResolveTable(
        string sourceTableName,
        out CatalogEntry? entry,
        out TableDefinition? definition,
        out PropertyBlob? blob,
        out string? failure)
    {
        entry = Catalog.LocalTables(Format).FirstOrDefault(e =>
            string.Equals(e.Name, sourceTableName, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            definition = null;
            blob = null;
            failure = $"target table '{sourceTableName}' not found";
            return false;
        }
        TableDefSegmentView? view = TableDefSegmentView.Open((uint)entry.Id, p => Cache.Pin(p).Pin is { } pin ? Copy(pin) : null, Format, 64, out failure);
        TableDefinition? raw = view is null ? null : TableDefDecoder.Decode(view, (uint)entry.Id, Format, out failure);
        if (raw is null)
        {
            definition = null;
            blob = null;
            return false;
        }
        blob = ReadBlob(entry, out _);
        definition = raw.Columns.Any(c => ScalarCodecs.IsCalculated(c, Format.Payload))
            ? ScalarCodecs.BindCalculatedResults(raw, blob, Format.Payload)
            : raw;
        return true;
    }

    private PropertyBlob? ReadBlob(CatalogEntry entry, out string? failure)
    {
        if (entry.Properties is { Length: > 0 } cached)
        {
            failure = null;
            return cached.Length == 0 ? null : PropertyBlob.Read(cached, out failure);
        }
        failure = null;
        return null;
    }

    private static ReadOnlyMemory<byte> Copy(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    public void Dispose()
    {
        _encryptedFile?.Dispose();
        _encryptedFile = null;
        _file?.Dispose();
        _file = null;
    }
}

/// <summary>
/// Shared <see cref="ISqlSchemaDatabase"/> view over an open COM database session (DAO or ADO; II-11 §1):
/// exposes decoded local TableDefs (with calculated columns bound), Access linked TableDefs (read-only over
/// external target files), saved queries, ISAM row/index readers and cursors over the session's overlay,
/// edit contexts, schema publication, relationship checks, and table holds.
/// </summary>
public class ComSqlDatabase(ISqlSessionHost host) : ISqlSchemaDatabase, IDisposable
{
    private readonly record struct LinkedTargetKey(string FullPath, string? Password);

    private sealed class LinkedTargetKeyComparer : IEqualityComparer<LinkedTargetKey>
    {
        public static readonly LinkedTargetKeyComparer Instance = new();

        public bool Equals(LinkedTargetKey x, LinkedTargetKey y) =>
            string.Equals(x.FullPath, y.FullPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Password, y.Password, StringComparison.Ordinal);

        public int GetHashCode(LinkedTargetKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FullPath),
                obj.Password is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.Password));
    }

    private readonly Dictionary<string, TableDefinition?> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (LinkedTargetError Error, string FullPath, string? Detail)> _linkedErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<LinkedTargetKey, LinkedTargetSession> _linkedTargets = new(LinkedTargetKeyComparer.Instance);
    private readonly Dictionary<TableDefinition, LinkedTargetSession> _linkedTableTargets = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TableDefinition, (ComDatabaseSession Session, CatalogEntry? Entry)> _linkedTableSessions = new(ReferenceEqualityComparer.Instance);
    private sealed class CatalogNameIndex(
        CatalogSnapshot snapshot,
        Dictionary<string, CatalogEntry>? localTablesByName,
        Dictionary<string, CatalogEntry>? linkedAccessByNormName,
        Dictionary<string, CatalogEntry>? linkedOdbcByNormName,
        HashSet<string>? catalogQueryKeys)
    {
        public CatalogSnapshot Snapshot { get; } = snapshot;
        public Dictionary<string, CatalogEntry>? LocalTablesByName { get; } = localTablesByName;
        public Dictionary<string, CatalogEntry>? LinkedAccessByNormName { get; } = linkedAccessByNormName;
        public Dictionary<string, CatalogEntry>? LinkedOdbcByNormName { get; } = linkedOdbcByNormName;
        public HashSet<string>? CatalogQueryKeys { get; } = catalogQueryKeys;
    }

    private sealed class QueryNameIndex(
        QueryCatalog snapshot,
        HashSet<string>? containerKeys,
        Dictionary<string, SavedQuery>? byName)
    {
        public QueryCatalog Snapshot { get; } = snapshot;
        public HashSet<string>? ContainerKeys { get; } = containerKeys;
        public Dictionary<string, SavedQuery>? ByName { get; } = byName;
    }

    private readonly Dictionary<int, (int RealFlatTableId, ComDatabaseSession? Session, LinkedTargetSession? Target)> _linkedComplexFlatTokens = [];
    private readonly Dictionary<(ComDatabaseSession? Session, LinkedTargetSession? Target, int RealFlatTableId), int> _linkedComplexFlatTokenByTarget = [];
    private (LinkedTargetError Error, string FullPath, string? Detail)? _lastLinkedError;
    private CatalogNameIndex? _catalogIndex;
    private QueryNameIndex? _queryIndex;

    public (LinkedTargetError Error, string FullPath, string? Detail)? LastLinkedError => _lastLinkedError;

    /// <summary>
    /// Reset transient linked-target errors and drop cached failed linked-table lookups before a new statement
    /// binds or executes (single-active-operation STA invariant shared with <see cref="ComSqlDatabase"/>).
    /// </summary>
    public void ClearLastLinkedError()
    {
        _lastLinkedError = null;
        if (_linkedErrors.Count > 0)
        {
            foreach (string failedTable in _linkedErrors.Keys)
            {
                _tables.Remove(failedTable);
            }
            _linkedErrors.Clear();
        }
    }

    public bool TryGetLinkedTarget(TableDefinition table, out ComDatabaseSession? session, out CatalogEntry? entry)
    {
        if (_linkedTableSessions.TryGetValue(table, out var linked))
        {
            session = linked.Session;
            entry = linked.Entry;
            return true;
        }
        session = null;
        entry = null;
        return false;
    }

    /// <summary>
    /// Drop cached decoded TableDefs and close cached external linked target handles after a catalog change or session close.
    /// </summary>
    public void Forget()
    {
        _tables.Clear();
        _linkedErrors.Clear();
        _lastLinkedError = null;
        _linkedTableTargets.Clear();
        _linkedTableSessions.Clear();
        _linkedComplexFlatTokens.Clear();
        _linkedComplexFlatTokenByTarget.Clear();
        Volatile.Write(ref _catalogIndex, null);
        Volatile.Write(ref _queryIndex, null);
        foreach (LinkedTargetSession target in _linkedTargets.Values)
        {
            target.Dispose();
        }
        _linkedTargets.Clear();
    }

    public void Dispose()
    {
        Forget();
        GC.SuppressFinalize(this);
    }

    public ExpressionContext Context { get; } = host.CreateExpressionContext(ExpressionUse.Query);

    public TextSortOrder? SchemaSortOrder => host.SortOrder;

    public TableDefinition? Table(string name)
    {
        if (_tables.TryGetValue(name, out TableDefinition? known))
        {
            if (known is null && _linkedErrors.TryGetValue(name, out var cachedErr))
            {
                _lastLinkedError = cachedErr;
            }
            return known;
        }
        CatalogEntry? entry = LocalTable(name);
        if (entry is not null)
        {
            TableDefinition? table = host.Definition(entry, out _);
            _tables[name] = table;
            return table;
        }
        if (LinkedAccessTable(name) is { } linkedEntry
            && !string.IsNullOrWhiteSpace(linkedEntry.Database)
            && !string.IsNullOrWhiteSpace(linkedEntry.ForeignName))
        {
            // MSysObjects.Flags bit 0x40000000 marks dbAttachExclusive linked Access tables (Type == 6;
            // evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb 316ee3e8e7.a1,
            // evidence/r-def-cat-txn/link-xproc-attach-exclusive-source 1280b0fb68.a1).
            bool attachExclusive = (linkedEntry.Flags & 0x40000000) != 0;
            if (host.AcquireLinkedSession(linkedEntry.Database, out LinkedTargetError hostErr, out string? hostDetail, out string hostFullPath, linkedEntry.Connect, exclusive: attachExclusive) is { } pooledSession)
            {
                CatalogEntry? targetEntry = pooledSession.Catalog.LocalTables(pooledSession.Format)
                    .FirstOrDefault(e => string.Equals(e.Name, linkedEntry.ForeignName, StringComparison.OrdinalIgnoreCase));
                if (targetEntry is not null && pooledSession.Definition(targetEntry, out _) is { } pooledDef)
                {
                    _tables[name] = pooledDef;
                    _linkedTableSessions[pooledDef] = (pooledSession, targetEntry);
                    return pooledDef;
                }
                _tables[name] = null;
                return null;
            }
            if (hostErr != LinkedTargetError.None)
            {
                var errInfo = (hostErr, hostFullPath, hostDetail);
                _lastLinkedError = errInfo;
                if (hostErr is not (LinkedTargetError.FileInUse or LinkedTargetError.LockedExclusively))
                {
                    _linkedErrors[name] = errInfo;
                    _tables[name] = null;
                }
                return null;
            }
            if (attachExclusive)
            {
                var exclErr = (LinkedTargetError.AttachExclusiveUnsupported, linkedEntry.Database, $"dbAttachExclusive linked table '{linkedEntry.Name}' on a non-DAO route is not recorded");
                _linkedErrors[name] = exclErr;
                _lastLinkedError = exclErr;
                _tables[name] = null;
                return null;
            }
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(linkedEntry.Database);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                var errInfo = (LinkedTargetError.FileNotFound, linkedEntry.Database, (string?)ex.Message);
                _linkedErrors[name] = errInfo;
                _lastLinkedError = errInfo;
                _tables[name] = null;
                return null;
            }
            if (host.HostDatabasePath is { } hostPath
                && string.Equals(fullPath, hostPath, StringComparison.OrdinalIgnoreCase))
            {
                CatalogEntry? selfEntry = LocalTable(linkedEntry.ForeignName);
                if (selfEntry is not null && host.Definition(selfEntry, out _) is { } selfDef)
                {
                    _tables[name] = selfDef;
                    return selfDef;
                }
                _tables[name] = null;
                return null;
            }
            string? connectPassword = ExtractPasswordFromConnect(linkedEntry.Connect);
            var targetKey = new LinkedTargetKey(fullPath, connectPassword);
            if (!_linkedTargets.TryGetValue(targetKey, out LinkedTargetSession? target))
            {
                target = LinkedTargetSession.Open(fullPath, out LinkedTargetError openErr, out string? openDetail, connectPassword);
                if (target is null)
                {
                    if (openErr != LinkedTargetError.None)
                    {
                        var errInfo = (openErr, fullPath, openDetail);
                        _lastLinkedError = errInfo;
                        if (openErr is not (LinkedTargetError.FileInUse or LinkedTargetError.LockedExclusively))
                        {
                            _linkedErrors[name] = errInfo;
                            _tables[name] = null;
                        }
                    }
                    else
                    {
                        _tables[name] = null;
                    }
                    return null;
                }
                _linkedTargets[targetKey] = target;
            }
            if (target.TryResolveTable(linkedEntry.ForeignName, out _, out TableDefinition? targetDef, out _, out _)
                && targetDef is not null)
            {
                _tables[name] = targetDef;
                _linkedTableTargets[targetDef] = target;
                return targetDef;
            }
        }
        if (LinkedOdbcTable(name) is { } odbcEntry)
        {
            // W-08 / R-LINK-1 (BUG-CRB-042): ODBC linked tables (MSysObjects Type = 4) must not fall through
            // as missing-table 3078; record OdbcLinkedTable so DAO and ADO refuse honestly as NotModelled.LinkedTable.
            var odbcErr = (LinkedTargetError.OdbcLinkedTable, odbcEntry.Connect ?? "", $"ODBC linked table '{odbcEntry.Name}' is not modelled");
            _linkedErrors[name] = odbcErr;
            _lastLinkedError = odbcErr;
            _tables[name] = null;
            return null;
        }
        _tables[name] = null;
        return null;
    }

    /// <summary>
    /// Whether <paramref name="name"/> names a saved query (MSysObjects Type 5 under TablesContainer, compared with
    /// <see cref="SchemaWriter.TablesContainerNamesEqual"/>; BUG-CRB-037). Falls back to <see cref="ISqlSessionHost.Catalog"/>
    /// when <see cref="ISqlSessionHost.Queries"/> is unavailable instead of treating every unknown name as a query.
    /// </summary>
    public bool IsQuery(string name)
    {
        if (IsLinkedTable(name))
        {
            return false;
        }
        if (host.Queries is { } catalog)
        {
            QueryNameIndex queryIndex = GetQueryIndex(catalog);
            return queryIndex.ContainerKeys is not null && queryIndex.ContainerKeys.Contains(SchemaWriter.TablesContainerNameKey(name));
        }
        CatalogNameIndex catalogIndex = GetCatalogIndex(host.Catalog);
        return catalogIndex.CatalogQueryKeys is not null && catalogIndex.CatalogQueryKeys.Contains(SchemaWriter.TablesContainerNameKey(name));
    }

    /// <summary>
    /// SQL text of a parameterless saved SELECT query without <c>WITH OWNERACCESS OPTION</c>, used when expanding
    /// a saved query/view named in a <c>FROM</c> or <c>JOIN</c> clause (r-cat-1/nested-querydef, wildcard-mode;
    /// r-cat-1b/rename-query-dependent-query; r-q50-jk44-ddl-vis/ddl-view-create-drop-*).
    /// </summary>
    public virtual string? SavedSelectSql(string name)
    {
        if (host.Queries is { } catalog)
        {
            QueryNameIndex queryIndex = GetQueryIndex(catalog);
            if (queryIndex.ByName is not null
                && queryIndex.ByName.TryGetValue(name, out SavedQuery? q)
                && q.Family == QueryFamily.Select
                && !q.Role(QueryAttributes.Parameter).Any()
                && !q.Role(QueryAttributes.Options).Any(r => (r.Flag & 0x0004) != 0))
            {
                RenderedSql rendered = QueryDefinitionCompiler.RenderSql(q);
                return rendered.Text;
            }
        }
        return null;
    }

    public PageCache? SchemaCache => host.Cache;

    /// <summary>
    /// The pages a statement reads: the Workspace/session overlay of the file when it has one, so a statement sees
    /// unpublished rows and keys, else the committed images.
    /// </summary>
    public PageSource Source => new(host.Cache, host.Transactions.OverlayOf(host.Cache));

    public bool IsLinkedTargetTable(TableDefinition table) =>
        _linkedTableSessions.ContainsKey(table) || _linkedTableTargets.ContainsKey(table);

    private ulong LocalExtent =>
        PageAllocator.ExtentOf(host.Cache, host.PageCount, host.Transactions.OverlayOf(host.Cache));

    private (PageSource Source, FormatDescriptor Format, ulong PageCount) SourceFor(TableDefinition table)
    {
        if (_linkedTableSessions.TryGetValue(table, out var pooled))
        {
            PageCache cache = pooled.Session.Cache;
            return (
                new PageSource(cache, host.Transactions.OverlayOf(cache)),
                pooled.Session.Format,
                PageAllocator.ExtentOf(cache, pooled.Session.PageCount, host.Transactions.OverlayOf(cache)));
        }
        if (_linkedTableTargets.TryGetValue(table, out LinkedTargetSession? linked))
        {
            return (linked.Source, linked.Format, linked.PageCount);
        }
        return (Source, host.Format, LocalExtent);
    }

    public RowReader? OpenRows(TableDefinition table, out string? failure)
    {
        (PageSource src, FormatDescriptor fmt, ulong pages) = SourceFor(table);
        RowReader? reader = RowReader.Open(src, fmt, table, pages, out TraversalFailure? f);
        failure = f?.Predicate;
        return reader;
    }

    /// <summary>A navigator over one physical index of the table, for a join's indexed inner side (R-SQL-1 SQL-J).</summary>
    public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure)
    {
        failure = null;
        (PageSource src, FormatDescriptor fmt, _) = SourceFor(table);
        return new IndexNavigator(src, fmt, index, table.FirstPage);
    }

    public bool ReadOnly => host.ReadOnly;

    public TransactionCoordinator Workspace => host.Transactions;

    public TableEditContext? EditContext(string tableName, out string? failure)
    {
        CatalogEntry? entry = LocalTable(tableName);
        if (entry is not null)
        {
            return host.EditContext(entry, out failure);
        }
        if (Table(tableName) is { } linkedTable && _linkedTableSessions.TryGetValue(linkedTable, out var linked) && linked.Entry is { } linkedEntry)
        {
            return linked.Session.EditContext(linkedEntry, out failure);
        }
        failure = $"no local table '{tableName}'";
        return null;
    }

    public TableCursor? OpenCursor(TableDefinition table, out string? failure)
    {
        (PageSource src, FormatDescriptor fmt, ulong pages) = SourceFor(table);
        TableCursor? cursor = TableCursor.Open(src, fmt, table, pages, table.FirstPage, out TraversalFailure? f);
        failure = f?.Predicate;
        return cursor;
    }

    public ulong PageCount => LocalExtent;

    public SchemaWriter? OpenSchemaWriter(out string? failure) => host.OpenSchemaWriter(out failure);

    public void OnSchemaPublished(ulong extentPages) => host.SqlSchemaPublished(extentPages);

    public ulong NowDateBits() => SchemaWriter.DateBits(DateTime.Now);

    /// <summary>
    /// Whether local table <paramref name="name"/> is a system table whose rows SQL <c>SELECT</c> refuses under
    /// default Admin (ACE 3112; <c>r-cat-1/catalog-accdb</c>, <c>r-cat-1/catalog-mdb</c>,
    /// <c>r-cat-1b/rel-msys-rows</c>): combines the base <see cref="ISqlSchemaDatabase.IsSystemTable"/> checks with
    /// <c>MSysObjects.Flags &amp; 0x80000002</c> (<c>dbSystemObject</c> / system-hidden bits; <c>r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>).
    /// </summary>
    public virtual bool IsSystemTable(string name, TableDefinition table) =>
        table.TableType == 0x53
        || CatalogObjectClassifier.IsRestrictedComplexSystemTableName(name)
        || (LocalTable(name) is { } entry && (entry.Flags & unchecked((int)0x80000002)) != 0);

    /// <summary>A linked table: an MSysObjects row of type 4 (ODBC) or 6 (Access) under Tables.</summary>
    public bool IsLinkedTable(string name)
    {
        CatalogNameIndex index = GetCatalogIndex(host.Catalog);
        if (index.LinkedAccessByNormName is null && index.LinkedOdbcByNormName is null)
        {
            return false;
        }
        string normalized = SchemaWriter.SafeNormalizeFormC(name);
        return (index.LinkedAccessByNormName is not null && index.LinkedAccessByNormName.ContainsKey(normalized))
            || (index.LinkedOdbcByNormName is not null && index.LinkedOdbcByNormName.ContainsKey(normalized));
    }

    public bool IsTableInRelationship(string tableName) =>
        Relationships.Any(r => NamesEqual(r.Table, tableName) || NamesEqual(r.ForeignTable, tableName));

    public bool IsColumnInRelationship(string tableName, string columnName) =>
        Relationships.Any(r =>
            (NamesEqual(r.Table, tableName) && r.Columns.Any(c => NamesEqual(c.Referenced, columnName)))
            || (NamesEqual(r.ForeignTable, tableName) && r.Columns.Any(c => NamesEqual(c.Foreign, columnName))));

    /// <summary>
    /// Whether the index backs a relationship: a relationship's own Foreign index (type 2), or an index whose columns,
    /// in order, are the relationship's columns on that side (the binder's 3281 for DROP INDEX and DROP CONSTRAINT).
    /// </summary>
    public bool IsIndexInRelationship(string tableName, string indexName)
    {
        if (Table(tableName) is not { } table || table.LogicalIndexes.FirstOrDefault(x => NamesEqual(x.Name, indexName)) is not { } logical)
        {
            return false;
        }
        if (logical.IndexType == 2)
        {
            return true;
        }
        if (table.PhysicalIndexes.FirstOrDefault(x => x.Number == logical.PhysicalNumber) is not { } physical)
        {
            return false;
        }
        string[] columns = [.. physical.Columns.Select(ic => table.Columns.FirstOrDefault(c => c.PhysicalNumber == ic.PhysicalNumber)?.Name ?? "")];
        return Relationships.Any(r => r.Columns.Count == columns.Length
            && ((NamesEqual(r.Table, tableName) && Enumerable.Range(0, columns.Length).All(i => NamesEqual(r.Columns[i].Referenced, columns[i])))
                || (NamesEqual(r.ForeignTable, tableName) && Enumerable.Range(0, columns.Length).All(i => NamesEqual(r.Columns[i].Foreign, columns[i])))));
    }

    public bool HasRelationshipNamed(string tableName, string constraintName) =>
        Relationships.Any(r => NamesEqual(r.Name, constraintName) && (NamesEqual(r.Table, tableName) || NamesEqual(r.ForeignTable, tableName)));

    public bool IsTableInUse(string tableName) => host.IsTableInUse(tableName);

    public IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure)
    {
        if (_linkedTableSessions.TryGetValue(table, out var linked))
        {
            ComDatabaseSession s = linked.Session;
            PrivateOverlay? linkedOverlay = host.Transactions.OverlayOf(s.Cache);
            ulong linkedExtent = PageAllocator.ExtentOf(s.Cache, s.PageCount, linkedOverlay);
            CatalogSnapshot catalog = linkedOverlay is not null && host.Transactions.HasSchemaChanges(s.Cache)
                ? CatalogBootstrap.Open(s.Cache, s.Format, linkedExtent, out _, readProperties: true, overlay: linkedOverlay) ?? s.Catalog
                : s.Catalog;
            IReadOnlyList<ComplexColumnInfo>? linkedInfos = ComplexColumnsCatalog.ReadForTable(s.Cache, s.Format, catalog, linkedExtent, (int)table.FirstPage, out failure, linkedOverlay);
            return TokenizeLinkedComplexColumns(linkedInfos, session: s, target: null);
        }
        if (_linkedTableTargets.TryGetValue(table, out LinkedTargetSession? target))
        {
            IReadOnlyList<ComplexColumnInfo>? targetInfos = ComplexColumnsCatalog.ReadForTable(target.Cache, target.Format, target.Catalog, target.PageCount, (int)table.FirstPage, out failure, overlay: null);
            return TokenizeLinkedComplexColumns(targetInfos, session: null, target: target);
        }
        return ComplexColumnsCatalog.ReadForTable(
            host.Cache,
            host.Format,
            host.Catalog,
            LocalExtent,
            (int)table.FirstPage,
            out failure,
            host.Transactions.OverlayOf(host.Cache));
    }

    public TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure)
    {
        if (flatTableId < 0)
        {
            if (!_linkedComplexFlatTokens.TryGetValue(flatTableId, out var linkedFlat))
            {
                failure = $"Unknown or stale linked complex flat table token {flatTableId}.";
                return null;
            }
            if (linkedFlat.Session is { } s)
            {
                PrivateOverlay? linkedOverlay = host.Transactions.OverlayOf(s.Cache);
                ulong linkedExtent = PageAllocator.ExtentOf(s.Cache, s.PageCount, linkedOverlay);
                CatalogSnapshot linkedCatalog = linkedOverlay is not null && host.Transactions.HasSchemaChanges(s.Cache)
                    ? CatalogBootstrap.Open(s.Cache, s.Format, linkedExtent, out _, readProperties: true, overlay: linkedOverlay) ?? s.Catalog
                    : s.Catalog;
                TableDefinition? flat = ComplexColumnsCatalog.OpenFlatTable(s.Cache, s.Format, linkedFlat.RealFlatTableId, out failure, linkedOverlay);
                if (flat is not null)
                {
                    CatalogEntry? flatEntry = linkedCatalog.Entries.FirstOrDefault(e => e.Id == linkedFlat.RealFlatTableId);
                    _linkedTableSessions[flat] = (s, flatEntry);
                }
                return flat;
            }
            if (linkedFlat.Target is { } t)
            {
                TableDefinition? flat = ComplexColumnsCatalog.OpenFlatTable(t.Cache, t.Format, linkedFlat.RealFlatTableId, out failure, overlay: null);
                if (flat is not null)
                {
                    _linkedTableTargets[flat] = t;
                }
                return flat;
            }
            failure = $"Linked complex flat table token {flatTableId} has no target session.";
            return null;
        }
        return ComplexColumnsCatalog.OpenFlatTable(
            host.Cache,
            host.Format,
            flatTableId,
            out failure,
            host.Transactions.OverlayOf(host.Cache));
    }

    private IReadOnlyList<Relationship> Relationships => host.Relationships(out _) ?? [];

    private CatalogNameIndex GetCatalogIndex(CatalogSnapshot catalog)
    {
        CatalogNameIndex? current = Volatile.Read(ref _catalogIndex);
        if (current is not null && ReferenceEquals(current.Snapshot, catalog))
        {
            return current;
        }
        Dictionary<string, CatalogEntry>? localTablesByName = null;
        Dictionary<string, CatalogEntry>? linkedAccessByNormName = null;
        Dictionary<string, CatalogEntry>? linkedOdbcByNormName = null;
        HashSet<string>? catalogQueryKeys = null;
        if (catalog.TablesContainer is int container)
        {
            short localTableType = host.Format.Catalog.LocalTableType;
            short queryObjectType = host.Format.Catalog.QueryObjectType;
            IReadOnlyList<CatalogEntry> entries = catalog.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                CatalogEntry e = entries[i];
                if (e.ParentId != container)
                {
                    continue;
                }
                if (e.Type == localTableType)
                {
                    (localTablesByName ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(e.Name, e);
                }
                else if (e.Type == 6)
                {
                    (linkedAccessByNormName ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(SchemaWriter.SafeNormalizeFormC(e.Name), e);
                }
                else if (e.Type == 4)
                {
                    (linkedOdbcByNormName ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(SchemaWriter.SafeNormalizeFormC(e.Name), e);
                }
                else if (e.Type == queryObjectType)
                {
                    (catalogQueryKeys ??= new(StringComparer.OrdinalIgnoreCase)).Add(SchemaWriter.TablesContainerNameKey(e.Name));
                }
            }
        }
        var built = new CatalogNameIndex(catalog, localTablesByName, linkedAccessByNormName, linkedOdbcByNormName, catalogQueryKeys);
        Volatile.Write(ref _catalogIndex, built);
        return built;
    }

    private QueryNameIndex GetQueryIndex(QueryCatalog catalog)
    {
        QueryNameIndex? current = Volatile.Read(ref _queryIndex);
        if (current is not null && ReferenceEquals(current.Snapshot, catalog))
        {
            return current;
        }
        IReadOnlyList<SavedQuery> queries = catalog.Queries;
        int count = queries.Count;
        HashSet<string>? containerKeys = null;
        Dictionary<string, SavedQuery>? byName = null;
        if (count > 0)
        {
            containerKeys = new HashSet<string>(count, StringComparer.OrdinalIgnoreCase);
            byName = new Dictionary<string, SavedQuery>(count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                SavedQuery q = queries[i];
                containerKeys.Add(SchemaWriter.TablesContainerNameKey(q.Name));
                byName.TryAdd(q.Name, q);
            }
        }
        var built = new QueryNameIndex(catalog, containerKeys, byName);
        Volatile.Write(ref _queryIndex, built);
        return built;
    }

    private CatalogEntry? LocalTable(string name)
    {
        CatalogNameIndex index = GetCatalogIndex(host.Catalog);
        return index.LocalTablesByName is not null && index.LocalTablesByName.TryGetValue(name, out CatalogEntry? entry) ? entry : null;
    }

    private CatalogEntry? LinkedAccessTable(string name)
    {
        CatalogNameIndex index = GetCatalogIndex(host.Catalog);
        return index.LinkedAccessByNormName is not null && index.LinkedAccessByNormName.TryGetValue(SchemaWriter.SafeNormalizeFormC(name), out CatalogEntry? entry) ? entry : null;
    }

    private CatalogEntry? LinkedOdbcTable(string name)
    {
        CatalogNameIndex index = GetCatalogIndex(host.Catalog);
        return index.LinkedOdbcByNormName is not null && index.LinkedOdbcByNormName.TryGetValue(SchemaWriter.SafeNormalizeFormC(name), out CatalogEntry? entry) ? entry : null;
    }

    private static string? ExtractPasswordFromConnect(string? connect)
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

    private static bool NamesEqual(string a, string b) =>
        string.Equals(SchemaWriter.SafeNormalizeFormC(a), SchemaWriter.SafeNormalizeFormC(b), StringComparison.OrdinalIgnoreCase);

    private IReadOnlyList<ComplexColumnInfo>? TokenizeLinkedComplexColumns(
        IReadOnlyList<ComplexColumnInfo>? infos,
        ComDatabaseSession? session,
        LinkedTargetSession? target)
    {
        if (infos is null || infos.Count == 0)
        {
            return infos;
        }
        var mapped = new ComplexColumnInfo[infos.Count];
        for (int i = 0; i < infos.Count; i++)
        {
            ComplexColumnInfo info = infos[i];
            var key = (session, target, info.FlatTableId);
            if (!_linkedComplexFlatTokenByTarget.TryGetValue(key, out int token))
            {
                // BUG-CRB-072 item 2: mint a negative token so linked backend flat table IDs never collide with
                // front-end local flat table page IDs (> 0), even when both files allocate flat tables on the same page.
                token = -(_linkedComplexFlatTokens.Count + 1);
                _linkedComplexFlatTokens[token] = (info.FlatTableId, session, target);
                _linkedComplexFlatTokenByTarget[key] = token;
            }
            mapped[i] = info with { FlatTableId = token };
        }
        return mapped;
    }

    public bool HasLinkedTargetSessions => _linkedTableSessions.Count > 0;

    /// <summary>True when this database has resolved any external Access linked table (pooled or read-only target).</summary>
    public bool HasAnyLinkedTables => _linkedTableSessions.Count > 0 || _linkedTableTargets.Count > 0;

    /// <summary>Optional session-scoped bounded LRU <see cref="PreparedPlanCache"/> for this database host (Perf-7).</summary>
    public virtual PreparedPlanCache? PlanCache => null;

    /// <summary>Monotonic catalog schema generation backing <see cref="PlanCache"/> invalidation (Perf-7).</summary>
    public virtual long SchemaGeneration => PlanCache?.CurrentSchemaGeneration ?? 0;

    public IEnumerable<ComDatabaseSession> ActiveLinkedSessions =>
        _linkedTableSessions.Values.Select(static v => v.Session).Distinct();
}
