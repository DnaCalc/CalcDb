using System.Globalization;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;
using CalcDb.Sql.Planning;

namespace CalcDb.Com.Ado;

/// <summary>
/// One key occurrence of a connection string, in order (II-12 §16): the key and the value as written (quotes kept, as
/// the Provider getter shows them before Open) and decoded (the surrounding quotes and whitespace removed).
/// </summary>
internal readonly record struct ConnectionKey(string Key, string Raw, string Value, bool HasEquals = true);

/// <summary>
/// The parsed connection text (II-12 §16, R-ADO-1 ADO-CONN): semicolon-separated <c>key=value</c> occurrences, a
/// semicolon inside a quoted value kept, whitespace around keys and values dropped (r-str-ado-act/ado-connstring-keys:
/// "  Mode = Read " is accepted). A fragment without '=' (a bare path) is recorded with <see cref="ConnectionKey.HasEquals"/>
/// false: without an assigned ACE Provider property it falls through to ADO's default provider, and with ACE assigned it
/// names the Data Source (r-ado-1b/conn-cs-bare-path, r-str-ado-act/ado-open-alt-orders).
/// </summary>
internal sealed class ConnectionText
{
    private ConnectionText(IReadOnlyList<ConnectionKey> keys) => Keys = keys;

    public IReadOnlyList<ConnectionKey> Keys { get; }

    public static ConnectionText Parse(string text)
    {
        var keys = new List<ConnectionKey>();
        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            char quote = '\0';
            int equals = -1;
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0')
                {
                    if (c == quote)
                    {
                        quote = '\0';
                    }
                }
                else if (c == ';')
                {
                    break;
                }
                else if (c == '=' && equals < 0)
                {
                    equals = i;
                }
                else if (equals >= 0 && (c == '"' || c == '\'') && text.AsSpan(equals + 1, i - equals - 1).Trim().IsEmpty)
                {
                    quote = c;
                }
            }
            int end = i;
            i++; // the separator
            string fragment = text[start..end];
            if (fragment.Trim().Length == 0)
            {
                continue;
            }
            if (equals < 0)
            {
                keys.Add(new ConnectionKey(fragment.Trim(), "", "", HasEquals: false));
                continue;
            }
            string raw = text[(equals + 1)..end].Trim();
            keys.Add(new ConnectionKey(text[start..equals].Trim(), raw, Unquote(raw), HasEquals: true));
        }
        return new ConnectionText(keys);
    }

    private static string Unquote(string raw) =>
        raw.Length >= 2 && (raw[0] == '"' || raw[0] == '\'') && raw[^1] == raw[0] ? raw[1..^1] : raw;

    /// <summary>
    /// The occurrences of <paramref name="key"/> (case-insensitive key match per
    /// evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 calls 24..27 <c>provider=</c>).
    /// </summary>
    public ConnectionKey[] Named(string key, out bool caseVariant)
    {
        caseVariant = false;
        return [.. Keys.Where(k => k.HasEquals && string.Equals(k.Key, key, StringComparison.OrdinalIgnoreCase))];
    }
}

/// <summary>The effective-provider routes of II-12 §16's table (R-ADO-1 ADO-PROVIDER, R-ACT-1 ACT-ADO-SCOPE).</summary>
internal enum ProviderRoute
{
    /// <summary>An ACE provider name of the captured inventory: the Access-file adapter.</summary>
    Ace,

    /// <summary><c>Provider=MSPersist</c>: the connectionless persistence adapter.</summary>
    Persistence,

    /// <summary>Any other effective database provider, including the omitted/default one (MSDASQL): NotModelled.AdoProvider.</summary>
    Refused,

    /// <summary>Inputs the records do not decide (conflicting settings, a case variant of a name or key): a named gap.</summary>
    Unresolved,
}

/// <summary>The effective provider of a Connection's accepted inputs, and the route it selects.</summary>
internal readonly record struct EffectiveProvider(ProviderRoute Route, string Name, string Why)
{
    /// <summary>
    /// The public ACE provider names CalcDb admits (II-12 §16: the captured inventory; a name merely resembling ACE does
    /// not establish that identity). Both 12.0 and 16.0 (<c>r-q74-lab-ready-gate</c> <c>8cfe58fbd6.a1</c> / <c>09ce34c140.a1</c>) are recorded.
    /// </summary>
    public static readonly string[] AceNames = ["Microsoft.ACE.OLEDB.12.0", "Microsoft.ACE.OLEDB.16.0"];

    /// <summary>ADO's default provider when none is named (ADO-CONN: a new Connection reports "MSDASQL").</summary>
    public const string Default = "MSDASQL";

    /// <summary>Versioned MSDASQL ProgID pinned once Connection.Properties is accessed (r-str-ado-act/ado-open-provider-property #17, r-fix-wire-ado/ado-provider-pin-isolated #29).</summary>
    public const string DefaultPinned = "MSDASQL.1";

    public static EffectiveProvider Classify(string name, string why)
    {
        if (AceNames.Contains(name, StringComparer.Ordinal))
        {
            return new(ProviderRoute.Ace, name, why);
        }
        if (string.Equals(name, "MSPersist", StringComparison.Ordinal))
        {
            return new(ProviderRoute.Persistence, name, why);
        }
        if (AceNames.Contains(name, StringComparer.OrdinalIgnoreCase) || string.Equals(name, "MSPersist", StringComparison.OrdinalIgnoreCase))
        {
            return new(ProviderRoute.Unresolved, name, why + " (another case of an admitted name was not asked)");
        }
        return new(ProviderRoute.Refused, name, why);
    }

    public Failure Refusal(string member)
    {
        CostCounters.Current.AdoProviderRefusals++;
        return Failure.NotModelled("NotModelled.AdoProvider",
            $"{member} needs the provider '{Name}' ({Why}); CalcDb's ADO serves the ACE provider, MSPersist and connectionless objects only, and never forwards to system ADO.");
    }
}

/// <summary>
/// Per-connection native <see cref="ComDatabaseSession"/> holder (R-LOCK-3 / R-TXN-1;
/// <c>evidence/r-q50-jk44-ddl-vis/vis-*</c>): each open ADO <see cref="ConnectionObject"/> owns its own
/// <see cref="ComDatabaseSession"/> (own <c>.laccdb</c>/<c>.ldb</c> slot, own <see cref="PageCache"/>, own
/// <see cref="CatalogSnapshot"/>, own <see cref="TableEditContext"/>s), while coordinating cross-session page locks,
/// exclusive admission, and disk-flush notifications through <see cref="FileSessionPool"/>'s
/// <see cref="InProcessFileCoordinator"/>.
/// </summary>
internal sealed class SharedComSession
{
    private readonly List<AdoOpenSession> _attached = [];

    public SharedComSession(string fullPath, ComDatabaseSession core)
    {
        FullPath = fullPath;
        Core = core;
    }

    public string FullPath { get; }

    public ComDatabaseSession Core { get; }

    public int RefCount { get; set; }

    public void Attach(AdoOpenSession session)
    {
        if (!_attached.Contains(session))
        {
            _attached.Add(session);
        }
    }

    public void Detach(AdoOpenSession session) => _attached.Remove(session);

    public bool IsTableHeldByAnyServerCursor(string tableName)
    {
        foreach (AdoOpenSession session in _attached)
        {
            if (session.IsTableHeldByServerCursor(tableName))
            {
                return true;
            }
        }
        return false;
    }

    public bool IsTableHeldByAnyOpenRecordset(string tableName)
    {
        foreach (AdoOpenSession session in _attached)
        {
            if (session.IsTableHeldByOpenRecordset(tableName))
            {
                return true;
            }
        }
        return false;
    }

    public void InvalidateAllSql()
    {
        foreach (AdoOpenSession session in _attached)
        {
            session.InvalidateSql();
        }
    }
}

/// <summary>
/// Process-local tracking for open ADO <see cref="SharedComSession"/> instances keyed by canonical path
/// (R-LOCK-3 / R-TXN-1; <c>evidence/r-q50-jk44-ddl-vis/vis-two-ado-txn-*</c>, <c>vis-dao-ado-admit-*</c>):
/// each ADO Connection owns its own <see cref="ComDatabaseSession"/> and <c>.laccdb</c>/<c>.ldb</c> slot (128 B
/// across 2 Connections), sharing page locks and exclusive-admission checks via <see cref="FileSessionPool"/>.
/// </summary>
internal static class AdoFilePool
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, List<SharedComSession>> Sessions = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetFormat(string fullPath, out FileFormat format)
    {
        if (FileSessionPool.FindCoordinator(fullPath) is { } coordinator && coordinator.TryGetFormat(out format))
        {
            return true;
        }
        lock (Gate)
        {
            if (Sessions.TryGetValue(fullPath, out List<SharedComSession>? list) && list.Count > 0)
            {
                format = list[0].Core.Profile.Format;
                return true;
            }
            format = default;
            return false;
        }
    }

    public static SharedComSession Register(string fullPath, ComDatabaseSession core)
    {
        var created = new SharedComSession(fullPath, core) { RefCount = 1 };
        lock (Gate)
        {
            if (!Sessions.TryGetValue(fullPath, out List<SharedComSession>? list))
            {
                list = [];
                Sessions[fullPath] = list;
            }
            list.Add(created);
        }
        return created;
    }

    public static void CancelAcquire(SharedComSession shared)
    {
        Remove(shared);
        shared.Core.DisposeAll();
    }

    public static void Release(SharedComSession shared, AdoOpenSession session)
    {
        shared.Detach(session);
        Remove(shared);
        shared.Core.DisposeAll();
    }

    private static void Remove(SharedComSession shared)
    {
        lock (Gate)
        {
            if (Sessions.TryGetValue(shared.FullPath, out List<SharedComSession>? list))
            {
                list.Remove(shared);
                if (list.Count == 0)
                {
                    Sessions.Remove(shared.FullPath);
                }
            }
        }
    }
}

/// <summary>
/// Live native ISAM session held by an open ACE <see cref="ConnectionObject"/> (W-09/native-read-query,
/// W-09/immediate-edit): wraps a pooled <see cref="SharedComSession"/> alongside this connection's own read-only flag,
/// <see cref="TransactionCoordinator"/>, <see cref="ComSqlDatabase"/> view, open server recordset tracking,
/// <c>@@IDENTITY</c>, and resolved open-phase initialization values for lazy <see cref="PropertiesObject"/> expansion.
/// </summary>
internal sealed class AdoOpenSession : ISqlSessionHost
{
    private readonly SharedComSession _shared;
    private readonly List<RecordsetObject> _openRecordsets = [];
    private readonly List<CommandObject> _boundCommands = [];
    private readonly PreparedPlanCache _planCache = new();
    private ComSqlDatabase? _sql;
    private AdoSqlViewDatabase? _sqlWithViews;
    private QueryCatalog? _queries;
    private string? _queriesFailure;
    private CatalogSnapshot? _overlayCatalog;
    private IReadOnlyList<Relationship>? _overlayRelationships;
    private IReadOnlyList<CheckConstraintCatalogEntry>? _overlayCheckConstraints;
    private Dictionary<int, TableEditContext>? _overlayEditContexts;
    private List<MutationSemantics>? _retiredOverlaySemantics;
    private CatalogRelationshipContext? _overlayRelationshipContext;
    private ExpressionRuleBinder? _overlayRuleBinder;
    private Dictionary<ExplicitFrame, List<(ulong Page, int RowSlot)>>? _txnExternalPageLocksByFrame;
    private bool _released;

    public AdoOpenSession(
        SharedComSession shared,
        bool readOnly,
        string dataSource,
        string fullPath,
        int effectiveMode,
        int engineType,
        int? lockingMode,
        Dictionary<string, OwnedVariant> openInitValues)
    {
        _shared = shared;
        ReadOnly = readOnly;
        DataSource = dataSource;
        FullPath = fullPath;
        EffectiveMode = effectiveMode;
        EngineType = engineType;
        LockingMode = lockingMode;
        OpenInitValues = openInitValues;
        LockerId locker = ComDatabaseSession.NextLocker();
        Transactions = new TransactionCoordinator(locker)
        {
            Publisher = readOnly ? null : new LockerAttributedPublicationTarget(shared.Core, locker),
            WaitPolicy = LockWaitPolicy.Default,
        };
        shared.Core.FileCoordinator?.RegisterLocker(Transactions.Locker, EngineKind.Ado, "Admin", shared.Core);
        shared.Attach(this);
    }

    public ComDatabaseSession Core => _shared.Core;

    public PageCache Cache => _shared.Core.Cache;

    public FileProfile Profile => _shared.Core.Profile;

    public FormatDescriptor Format => _shared.Core.Format;

    public DatabaseHeader Header => _shared.Core.Header;

    public TextSortOrder? SortOrder => Header.SortOrder;

    private bool HasActiveOverlaySchema =>
        Transactions.HasSchemaChanges(_shared.Core.Cache) && Transactions.OverlayOf(_shared.Core.Cache) is not null;

    private ulong OverlayExtentPages =>
        PageAllocator.ExtentOf(_shared.Core.Cache, _shared.Core.PageCount, Transactions.OverlayOf(_shared.Core.Cache));

    public CatalogSnapshot Catalog => HasActiveOverlaySchema
        ? _overlayCatalog ??= CatalogBootstrap.Open(
            Cache,
            Format,
            PageCount,
            out _,
            readProperties: true,
            overlay: Transactions.OverlayOf(Cache)) ?? _shared.Core.Catalog
        : _shared.Core.Catalog;

    public ulong PageCount =>
        PageAllocator.ExtentOf(_shared.Core.Cache, _shared.Core.PageCount, Transactions.OverlayOf(_shared.Core.Cache));

    public bool ReadOnly { get; }

    public string DataSource { get; }

    public string FullPath { get; }

    public string? HostDatabasePath => FullPath;

    public int EffectiveMode { get; }

    public int EngineType { get; }

    public int? LockingMode { get; }

    public Dictionary<string, OwnedVariant> OpenInitValues { get; }

    public TransactionCoordinator Transactions { get; }

    /// <summary>Session-scoped bounded LRU SQL plan cache (Perf-7, II-11 §32).</summary>
    internal PreparedPlanCache PlanCache => _planCache;

    /// <summary>Active plan cache at depth 0; bypassed inside explicit transactions so uncommitted overlays never pollute committed plans.</summary>
    internal PreparedPlanCache? ActivePlanCache => Transactions.Depth == 0 ? _planCache : null;

    public ComSqlDatabase Sql => _sql ??= new AdoSqlDatabase(this);

    /// <summary>
    /// Map a linked-table bind/open/execute failure (recorded in <see cref="ComSqlDatabase.LastLinkedError"/>)
    /// to an honest refusal so ADO never falsely reports 3078 ("cannot find input table") for broken Access links
    /// or ODBC linked tables (W-08 / R-LINK-1 / BUG-CRB-042).
    /// </summary>
    internal bool TryLinkedTargetRefusal(SqlFailure failure, out Failure? refusal)
    {
        if (failure.Number == 3078 && Sql.LastLinkedError is { } linked)
        {
            refusal = linked.Error switch
            {
                LinkedTargetError.FileInUse => Failure.NotModelled(
                    "NotModelled.LinkedTargetExclusiveConflict",
                    $"SQL query over linked table targeting '{linked.FullPath}' while held exclusively in-process is not recorded"),
                LinkedTargetError.OdbcLinkedTable => Failure.NotModelled(
                    "NotModelled.LinkedTable",
                    linked.Detail ?? "ODBC linked table is not modelled"),
                LinkedTargetError.AttachExclusiveUnsupported => Failure.NotModelled(
                    "NotModelled.AttachExclusiveLinkedTable",
                    linked.Detail ?? "dbAttachExclusive linked table on ADO route is not recorded"),
                LinkedTargetError.FileNotFound => Failure.NotModelled(
                    "NotModelled.AdoLinkedTargetError",
                    $"ADO SQL linked-table target error 3024 (Could not find file '{linked.FullPath}') has no retained ACE OLE DB record"),
                LinkedTargetError.UnrecognizedFormat => Failure.NotModelled(
                    "NotModelled.AdoLinkedTargetError",
                    $"ADO SQL linked-table target error 3343 (Unrecognized database format '{linked.FullPath}') has no retained ACE OLE DB record"),
                LinkedTargetError.LockedExclusively => Failure.NotModelled(
                    "NotModelled.AdoLinkedTargetError",
                    $"ADO SQL linked-table target error 3045 (Could not use '{linked.FullPath}'; file already in use) has no retained ACE OLE DB record"),
                LinkedTargetError.InvalidPassword => Failure.NotModelled(
                    "NotModelled.AdoLinkedTargetError",
                    $"ADO SQL linked-table target error 3031 (Not a valid password for '{linked.FullPath}') has no retained ACE OLE DB record"),
                _ => null,
            };
            return refusal is not null;
        }
        refusal = null;
        return false;
    }

    /// <summary><see cref="ISqlDatabase"/> view over <see cref="Sql"/> that also exposes saved SELECT views for <c>SELECT ... FROM V1</c> (r-q50-jk44-ddl-vis/ddl-view-create-drop-*).</summary>
    public ISqlDatabase SqlWithViews => _sqlWithViews ??= new AdoSqlViewDatabase(this);

    /// <summary>Last AutoNumber generated by an INSERT or AddNew+Update executed on this Connection (<c>SELECT @@IDENTITY</c>; r-str-ado-act/ado-execute-action).</summary>
    public int LastIdentity { get; set; }

    public string? SchemaFailure => _shared.Core.SchemaFailure;

    public QueryCatalog? Queries
    {
        get
        {
            if (_queries is null && _queriesFailure is null)
            {
                _queries = QueryCatalog.Read(Cache, Format, Catalog, PageCount, out _queriesFailure, HasActiveOverlaySchema ? Transactions.OverlayOf(Cache) : null);
            }
            return _queries;
        }
    }

    public SavedQuery? FindSavedQuery(string name) =>
        Queries?.Queries.FirstOrDefault(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase));

    public ExpressionContext CreateExpressionContext(ExpressionUse use)
    {
        ExpressionContext ctx = _shared.Core.CreateExpressionContext(use);
        return use == ExpressionUse.Query ? ctx.WithAnsi92Like(true) : ctx;
    }

    public TableDefinition? Definition(CatalogEntry entry, out string? failure) =>
        HasActiveOverlaySchema
            ? ComDatabaseSession.DecodeTableDefinition(new PageSource(Cache, Transactions.OverlayOf(Cache)), Format, entry, () => Blob(entry, out _), out failure)
            : _shared.Core.Definition(entry, out failure);

    public PropertyBlob? Blob(CatalogEntry entry, out string? failure)
    {
        if (!HasActiveOverlaySchema)
        {
            return _shared.Core.Blob(entry, out failure);
        }
        failure = null;
        return entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out failure) : null;
    }

    public IReadOnlyList<Relationship>? Relationships(out string? failure)
    {
        if (!HasActiveOverlaySchema)
        {
            return _shared.Core.Relationships(out failure);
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

    public IReadOnlyList<CheckConstraintCatalogEntry>? CheckConstraints(out string? failure)
    {
        if (!HasActiveOverlaySchema)
        {
            return _shared.Core.CheckConstraints(out failure);
        }
        failure = null;
        if (_overlayCheckConstraints is null)
        {
            _overlayCheckConstraints = CheckConstraintCatalog.Read(Cache, Format, Catalog, PageCount, out failure, Transactions.OverlayOf(Cache));
            if (_overlayCheckConstraints is null)
            {
                failure = "MSysObjects CHECK constraints cannot be read: " + failure;
            }
        }
        return _overlayCheckConstraints;
    }

    public TableEditContext? EditContext(CatalogEntry entry, out string? failure)
    {
        if (!HasActiveOverlaySchema)
        {
            return _shared.Core.EditContext(entry, out failure);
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
        if (CheckConstraints(out failure) is not { } checkConstraints)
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

    public SchemaWriter? OpenSchemaWriter(out string? failure)
    {
        if (Transactions.OverlayOf(Cache) is { } overlay)
        {
            if (SchemaFailure is { } stale)
            {
                failure = stale;
                return null;
            }
            failure = null;
            return new SchemaWriter(Cache, Format, Catalog, PageCount, Header.SortOrder, overlay);
        }
        return _shared.Core.OpenSchemaWriter(out failure);
    }

    internal bool IsTableHeldByOpenRecordset(string tableName)
    {
        foreach (RecordsetObject rs in _openRecordsets)
        {
            if (rs.HoldsSemanticsForTable(tableName))
            {
                return true;
            }
        }
        return false;
    }

    public void ClearOverlaySchemaCache(bool forceDisposeAll = false)
    {
        _overlayCatalog = null;
        _overlayRelationships = null;
        _overlayCheckConstraints = null;
        _queries = null;
        _queriesFailure = null;
        if (_overlayEditContexts is not null)
        {
            foreach (TableEditContext ctx in _overlayEditContexts.Values)
            {
                if (!forceDisposeAll && IsTableHeldByOpenRecordset(ctx.Semantics.TableName))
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

    public void InvalidateSql()
    {
        _sql?.Forget();
        _sqlWithViews = null;
        _queries = null;
        _queriesFailure = null;
        _planCache.InvalidateSchema();
    }

    public void SqlSchemaPublished(ulong extentPages)
    {
        if (Transactions.Depth > 0)
        {
            ClearOverlaySchemaCache();
            _shared.InvalidateAllSql();
            return;
        }
        _shared.Core.SqlSchemaPublished(extentPages, _shared.IsTableHeldByAnyOpenRecordset, onCatalogReloaded: _shared.InvalidateAllSql);
    }

    /// <summary>Default ACE OLE DB <c>Jet OLEDB:Page Timeout</c> refresh window in milliseconds (5000 ms).</summary>
    internal const int DefaultPageTimeoutMs = 5000;

    private int _configuredPageTimeoutMs;

    /// <summary>
    /// Effective <c>Jet OLEDB:Page Timeout</c> refresh window in milliseconds for this open connection
    /// (Perf-1, v1.3.1-master-plan.md §4.2): honors a positive configured value and translates <c>&lt;= 0</c> /
    /// unset (matching ACE's initial open-session readback value <c>0</c>,
    /// <c>evidence/r-oledb-odbc/prop-connection-inventory</c>) to <see cref="DefaultPageTimeoutMs"/> (5000 ms).
    /// </summary>
    internal int EffectivePageTimeoutMs => _configuredPageTimeoutMs > 0 ? _configuredPageTimeoutMs : DefaultPageTimeoutMs;

    internal void SetConfiguredPageTimeoutMs(int pageTimeoutMs) =>
        _configuredPageTimeoutMs = pageTimeoutMs > 0 ? pageTimeoutMs : 0;

    /// <summary>
    /// Refresh clean cached pages modified on disk by another in-process session and reload the catalog snapshot
    /// (used for Jet 4 MDB cross-session DDL without explicit cache-refresh; <c>r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb</c> calls 120-131).
    /// </summary>
    public string? RefreshFromDisk() =>
        _shared.Core.RefreshExternallyModifiedPages(filterPages: null)
            ? _shared.Core.ReloadCatalogFromCache(_shared.IsTableHeldByAnyOpenRecordset, onCatalogReloaded: _shared.InvalidateAllSql)
            : null;

    /// <summary>
    /// Refresh clean cached pages modified by an external OS process (e.g., cross-process DAO DDL) and reload the
    /// catalog snapshot (<c>evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb</c>
    /// <c>41c3afcc2c.a1</c> calls a:27-35, a:47-55, a:150-158, a:170-178).
    /// </summary>
    public string? RefreshIfExternalOsWrite() =>
        _shared.Core.RefreshIfExternalOsWrite()
            ? _shared.Core.ReloadCatalogFromCache(_shared.IsTableHeldByAnyOpenRecordset, onCatalogReloaded: _shared.InvalidateAllSql)
            : null;

    /// <summary>
    /// Refresh only catalog and TableDef metadata pages when an external OS process modified the file, preserving
    /// cached user-table data pages within <c>Jet OLEDB:Page Timeout</c> (<c>evidence/r-oledb-odbc/txn-two-process</c>
    /// <c>6a3d7f3f3d.a1</c>, <c>evidence/r-oledb-odbc/update-others-visible</c> <c>f1d10465be.a1</c>, and
    /// <c>evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb</c> <c>41c3afcc2c.a1</c>).
    /// </summary>
    public string? RefreshCatalogOnlyIfExternalOsWrite() =>
        _shared.Core.RefreshCatalogOnlyIfExternalOsWrite()
            ? _shared.Core.ReloadCatalogFromCache(_shared.IsTableHeldByAnyOpenRecordset, onCatalogReloaded: _shared.InvalidateAllSql)
            : null;

    /// <summary>
    /// Refresh clean cached pages modified on disk by another session when depth-0 <c>Jet OLEDB:Page Timeout</c>
    /// (5000 ms) has elapsed (<c>evidence/r-q-ado-misc/cursor-external-visibility</c> <c>2f25fa0c3d.a1</c> calls 68-104, 128-164;
    /// stays stale within the window per <c>evidence/r-oledb-odbc/update-others-visible</c> <c>dd3de677e8.a1</c>).
    /// Format-agnostic across ACCDB and Jet 4 MDB matching DAO <c>Database.RefreshIfPageTimeoutExpired()</c>;
    /// skipped inside an explicit transaction (<c>Transactions.Depth &gt; 0</c>) and on exclusive sessions.
    /// </summary>
    public string? RefreshIfPageTimeoutExpired() =>
        Transactions.Depth == 0 && _shared.Core.IsPageTimeoutExpired(EffectivePageTimeoutMs)
            ? RefreshFromDisk()
            : null;

    public void RegisterRecordset(RecordsetObject recordset)
    {
        if (!_openRecordsets.Contains(recordset))
        {
            _openRecordsets.Add(recordset);
        }
    }

    public void UnregisterRecordset(RecordsetObject recordset) => _openRecordsets.Remove(recordset);

    public void RegisterCommand(CommandObject command)
    {
        if (!_boundCommands.Contains(command))
        {
            _boundCommands.Add(command);
        }
    }

    public void UnregisterCommand(CommandObject command) => _boundCommands.Remove(command);

    public void NotifyTransactionCommitted(int newDepth)
    {
        foreach (RecordsetObject rs in _openRecordsets.ToArray())
        {
            rs.OnTransactionCommitted(newDepth);
        }
    }

    public void NotifyTransactionRolledBack(int newDepth)
    {
        foreach (RecordsetObject rs in _openRecordsets.ToArray())
        {
            rs.OnTransactionRolledBack(newDepth);
        }
    }

    public void TrackTxnExternalPageLock(ulong page) => TrackTxnExternalLock(page, rowSlot: -1);

    public void TrackTxnExternalRowLock(ulong page, int rowSlot) => TrackTxnExternalLock(page, rowSlot);

    public void TrackTxnExternalTableExclusiveLock(ulong tableDefPage) => TrackTxnExternalLock(tableDefPage, rowSlot: -2);

    private void TrackTxnExternalLock(ulong page, int rowSlot)
    {
        if (Transactions.Depth == 0)
        {
            ReleaseTrackedExternalLock(page, rowSlot);
            return;
        }
        ExplicitFrame frame = Transactions.Frames[^1];
        _txnExternalPageLocksByFrame ??= [];
        if (!_txnExternalPageLocksByFrame.TryGetValue(frame, out List<(ulong Page, int RowSlot)>? list))
        {
            _txnExternalPageLocksByFrame[frame] = list = [];
        }
        list.Add((page, rowSlot));
    }

    private void ReleaseTrackedExternalLock(ulong page, int rowSlot)
    {
        if (rowSlot >= 0)
        {
            _shared.Core.ReleaseExternalRowLock(page, rowSlot);
        }
        else if (rowSlot == -2)
        {
            _shared.Core.ReleaseExternalTableExclusiveLock(page);
        }
        else
        {
            _shared.Core.ReleaseExternalPageLock(page);
        }
    }

    public void CommitInnerTxnExternalPageLocks(ExplicitFrame inner)
    {
        ExplicitFrame? parent = Transactions.Depth > 0 ? Transactions.Frames[^1] : null;
        if (parent is null)
        {
            ReleaseAllTxnExternalPageLocks();
            return;
        }
        if (_txnExternalPageLocksByFrame is not null
            && _txnExternalPageLocksByFrame.Remove(inner, out List<(ulong Page, int RowSlot)>? innerExt)
            && innerExt.Count > 0)
        {
            if (!_txnExternalPageLocksByFrame.TryGetValue(parent, out List<(ulong Page, int RowSlot)>? parentExt))
            {
                _txnExternalPageLocksByFrame[parent] = innerExt;
            }
            else
            {
                parentExt.AddRange(innerExt);
            }
        }
    }

    public void RollbackInnerTxnExternalPageLocks(ExplicitFrame inner)
    {
        if (_txnExternalPageLocksByFrame is not null
            && _txnExternalPageLocksByFrame.Remove(inner, out List<(ulong Page, int RowSlot)>? innerExt))
        {
            for (int i = innerExt.Count - 1; i >= 0; i--)
            {
                ReleaseTrackedExternalLock(innerExt[i].Page, innerExt[i].RowSlot);
            }
        }
    }

    public void ReleaseAllTxnExternalPageLocks()
    {
        if (_txnExternalPageLocksByFrame is null)
        {
            return;
        }
        foreach (List<(ulong Page, int RowSlot)> list in _txnExternalPageLocksByFrame.Values)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                ReleaseTrackedExternalLock(list[i].Page, list[i].RowSlot);
            }
        }
        _txnExternalPageLocksByFrame.Clear();
    }

    public bool HasActiveChunkState()
    {
        foreach (RecordsetObject rs in _openRecordsets)
        {
            if (rs.HasActiveChunkState)
            {
                return true;
            }
        }
        return false;
    }

    public bool HasClonedServerKeysets()
    {
        foreach (RecordsetObject rs in _openRecordsets)
        {
            if (rs.HasClonedServerKeyset)
            {
                return true;
            }
        }
        return false;
    }

    public bool IsTableInUse(string tableName) => _shared.IsTableHeldByAnyServerCursor(tableName);

    public bool IsTableHeldByServerCursor(string tableName)
    {
        foreach (RecordsetObject rs in _openRecordsets)
        {
            if (rs.HoldsTable(tableName))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Close all open recordsets, notify bound commands, flush closing commit if needed, and release file/lock/edit resources.</summary>
    public CallResult CloseSession()
    {
        foreach (RecordsetObject rs in _openRecordsets.ToArray())
        {
            rs.CloseFromConnection();
        }
        _openRecordsets.Clear();
        foreach (CommandObject cmd in _boundCommands.ToArray())
        {
            cmd.OnConnectionClosed();
        }
        _boundCommands.Clear();

        CallResult closing = CallResult.Nothing;
        if (!ReadOnly)
        {
            _shared.Core.RefreshBeforeWrite(allPages: false);
            (MutationOpen open, string? detail) = _shared.Core.CloseCommit(Transactions);
            if (open != MutationOpen.None)
            {
                closing = CallResult.Fail(Failure.NotImplemented("Connection.Close could not write its closing commit: " + detail));
            }
        }
        ReleaseResources();
        return closing;
    }

    /// <summary>
    /// Final-release teardown for an open <see cref="ConnectionObject"/> (II-08, II-12 §16, R-ADO-1, R-TXN-1, BUG-CRB-046):
    /// physically rolls back any live uncommitted <c>BeginTrans</c> frames, flushes any pending closing commit once depth
    /// reaches 0, drives any unresolved rollback receipt before releasing locks and file handles, and never throws across COM.
    /// </summary>
    public void CloseOnFinalRelease()
    {
        if (_released)
        {
            return;
        }
        try
        {
            foreach (RecordsetObject rs in _openRecordsets.ToArray())
            {
                rs.CloseFromConnection();
            }
            _openRecordsets.Clear();
            foreach (CommandObject cmd in _boundCommands.ToArray())
            {
                cmd.OnConnectionClosed();
            }
            _boundCommands.Clear();

            if (!ReadOnly)
            {
                bool rolledBack = false;
                while (Transactions.Depth > 0)
                {
                    ResolutionOutcome rb = Transactions.Rollback();
                    rolledBack = true;
                    if (rb.Error is not null || rb.Open != MutationOpen.None)
                    {
                        break;
                    }
                }
                if (rolledBack)
                {
                    ClearOverlaySchemaCache();
                    if (Transactions.Depth == 0)
                    {
                        ReleaseAllTxnExternalPageLocks();
                        _shared.Core.NotifyTransactionSettled(Transactions.Locker);
                    }
                }
                if (Transactions.Depth == 0)
                {
                    _shared.Core.RefreshBeforeWrite(allPages: false);
                    _ = _shared.Core.CloseCommit(Transactions);
                }
            }
            _ = Transactions.CloseWithResolution();
        }
        catch
        {
            // OnFinalRelease is invoked across [UnmanagedCallersOnly] IUnknown::Release and must never throw.
        }
        finally
        {
            try
            {
                ReleaseResources();
            }
            catch
            {
                // Never propagate file-close I/O faults across [UnmanagedCallersOnly] IUnknown::Release.
            }
        }
    }

    public void ReleaseResources()
    {
        if (_released)
        {
            return;
        }
        _released = true;
        foreach (RecordsetObject rs in _openRecordsets.ToArray())
        {
            rs.CloseFromConnection();
        }
        _openRecordsets.Clear();
        foreach (CommandObject cmd in _boundCommands.ToArray())
        {
            cmd.OnConnectionClosed();
        }
        _boundCommands.Clear();
        _planCache.Clear();
        _sql?.Dispose();
        _sql = null;
        ReleaseAllTxnExternalPageLocks();
        _shared.Core.FileCoordinator?.UnregisterLocker(Transactions.Locker);
        ClearOverlaySchemaCache(forceDisposeAll: true);
        Transactions.Dispose();
        AdoFilePool.Release(_shared, this);
        foreach (OwnedVariant value in OpenInitValues.Values)
        {
            value.Dispose();
        }
        OpenInitValues.Clear();
    }
}

/// <summary>
/// <see cref="ComSqlDatabase"/> subclass exposing <see cref="AdoOpenSession.ActivePlanCache"/> and
/// <see cref="ISqlDatabase.SchemaGeneration"/> without modifying unowned <c>CalcDb.Com.Core</c> (Perf-7, W-09, W-14).
/// </summary>
internal sealed class AdoSqlDatabase(AdoOpenSession session) : ComSqlDatabase(session), ISqlDatabase
{
    public override PreparedPlanCache? PlanCache => session.ActivePlanCache;

    public override long SchemaGeneration => session.Transactions.Depth == 0 ? session.PlanCache.CurrentSchemaGeneration : 0;
}

/// <summary>
/// Thin <see cref="ISqlDatabase"/> wrapper over <see cref="AdoOpenSession.Sql"/> that exposes saved SELECT queries/views
/// to <see cref="BoundSelect.Prepare"/> without modifying unowned <c>CalcDb.Com.Core</c>
/// (r-q50-jk44-ddl-vis/ddl-view-create-drop-*: <c>SELECT ID, A FROM V1 ORDER BY ID</c>).
/// </summary>
internal sealed class AdoSqlViewDatabase(AdoOpenSession session) : ISqlDatabase
{
    public TableDefinition? Table(string name) => session.Sql.Table(name);

    public bool IsQuery(string name) => session.Sql.IsQuery(name);

    public string? SavedSelectSql(string name) => session.Sql.SavedSelectSql(name);

    public RowReader? OpenRows(TableDefinition table, out string? failure) => session.Sql.OpenRows(table, out failure);

    public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => session.Sql.OpenIndex(table, index, out failure);

    public ExpressionContext Context => session.Sql.Context;

    public bool IsSystemTable(string name, TableDefinition table) => ((ISqlDatabase)session.Sql).IsSystemTable(name, table);

    public IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure) =>
        session.Sql.ComplexColumns(tableName, table, out failure);

    public TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure) =>
        session.Sql.OpenComplexFlatTable(flatTableId, out failure);

    public PreparedPlanCache? PlanCache => session.ActivePlanCache;

    public long SchemaGeneration => session.Transactions.Depth == 0 ? session.PlanCache.CurrentSchemaGeneration : 0;
}

/// <summary>
/// ADODB.Connection (_Connection, dual) covering closed construction/policy and ACE Open/Close/Execute/Transactions
/// over CalcDb's native ISAM and shared SQL executor (W-09/construction-policy, W-09/native-read-query,
/// W-09/immediate-edit; II-12 §16, R-ADO-1 ADO-CONN, ADO-PROVIDER, ADO-PROPS, ADO-TXN; R-ACT-1 ACT-ADO-SCOPE).
/// Non-ACE routes are refused with NotModelled.AdoProvider.
/// </summary>
internal sealed unsafe class ConnectionObject : AdoObject
{
    private const int CachePages = 16_384;

    /// <summary>Connection.Version on the reference build (r-str-ado-act/act-ado-classes: "10.0").</summary>
    public const string AdoVersion = "10.0";

    private static readonly InterfaceDecl Decl = AdoTypes.Connection;

    // r-q2-wire/act-ado-clsctx-iids #2 & r-q64-ready-gate/dao-ado-event-sinks-and-activation-accdb #2:
    // ADODB.Connection answers QueryInterface / CoCreateInstance for Connection15_Deprecated ({00000515-0000-0010-8000-00AA006D2EA4}),
    // whose vtable slots 0..288 match Connection15 at the primary head.
    // II-13 §18 (AdoApartment, BUG-REV-013): ADODB.Connection is registered ThreadingModel="Apartment" over unsynchronized
    // engine state, so IID_IMarshal stays E_NOINTERFACE to preserve standard STA proxy marshaling.
    protected override bool SupportsExtraInterface(in Guid iid) => iid == AdoTypes.Connection15_Deprecated.Iid;
    private const int DynamicRollbackDispId = 1000;
    private static delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int> _baseGetIDsOfNames;
    private static delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int> _baseInvoke;
    private static readonly nint Vtable = BuildVtable();

    private static nint BuildVtable()
    {
        nint* table = (nint*)DualEntries.Build(Decl);
        _baseGetIDsOfNames = (delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)table[5];
        _baseInvoke = (delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)table[6];
        table[5] = (nint)(delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)&GetIDsOfNamesConnection;
        table[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&InvokeConnection;
        return (nint)table;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static int GetIDsOfNamesConnection(nint self, Guid* iid, char** names, uint count, uint lcid, int* ids)
    {
        int hr = _baseGetIDsOfNames(self, iid, names, count, lcid, ids);
        if (hr == HResults.DISP_E_UNKNOWNNAME && count == 1 && names is not null && names[0] is not null && ids is not null)
        {
            ConnectionObject cn = Recover<ConnectionObject>(self);
            cn.PollAsyncConnect(out _, out _);
            if (cn.IsOpen && !cn.IsPersistenceOpen && cn.OpenSession is { } open && open.Profile.Format != FileFormat.Jet4)
            {
                string name = System.Runtime.InteropServices.Marshal.PtrToStringUni((nint)names[0]) ?? "";
                if (string.Equals(name, "Rollback", StringComparison.OrdinalIgnoreCase))
                {
                    // r-q2-cat-txn-lock/txn-local-two-ado-connections-events #28,
                    // txn-support-ado-rollback-control-events #18/#19/#20/#37/#40/#41:
                    // ADODB.Connection dynamic-command dispatch resolves "Rollback" on an open ACCDB Connection.
                    ids[0] = DynamicRollbackDispId;
                    return HResults.S_OK;
                }
            }
        }
        return hr;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static int InvokeConnection(
        nint self,
        int dispId,
        Guid* iid,
        uint lcid,
        ushort flags,
        DispParams* parameters,
        NativeVariant* result,
        ExcepInfo* info,
        uint* argError)
    {
        if (dispId == DynamicRollbackDispId && (flags & 1) != 0)
        {
            if (iid is not null && *iid != Guid.Empty)
            {
                return HResults.DISP_E_UNKNOWNINTERFACE;
            }
            if (parameters is not null && parameters->NamedArgCount != 0)
            {
                return unchecked((int)0x80020007); // DISP_E_NONAMEDARGS
            }
            ConnectionObject cn = Recover<ConnectionObject>(self);
            cn.PollAsyncConnect(out _, out _);
            if (cn.IsOpen && !cn.IsPersistenceOpen && cn.OpenSession is { } open && open.Profile.Format != FileFormat.Jet4
                && (parameters is null || parameters->ArgCount == 0))
            {
                return cn.InvokeDynamicRollback(info);
            }
        }
        return _baseInvoke(self, dispId, iid, lcid, flags, parameters, result, info, argError);
    }

    private int InvokeDynamicRollback(ExcepInfo* info)
    {
        // r-q2-cat-txn-lock/txn-local-two-ado-connections-events #28,
        // txn-support-ado-rollback-control-events #18/#19/#20/#37/#40/#41:
        // calling cn.Rollback() (instead of RollbackTrans) emits WillExecute("Rollback", -1, -1, -1, adStatusOK, syntheticCmd, null, cn)
        // and fails 0x800A0BB9 (ADODB.Connection) without emitting ExecuteComplete or altering transaction depth.
        CommandObject synthetic = CommandObject.CreateSynthetic();
        try
        {
            AdoEvents.WillExecute(_events, "Rollback", -1, -1, -1, synthetic, null, this);
        }
        finally
        {
            synthetic.Release();
        }
        Failure f = AdoFailure(AdoErrors.ArgumentsWrongType, Source, Declaration.Iid, publishesErrorInfo: true);
        return ErrorPublication.ToExcepInfo(f, info);
    }

    /// <summary>Mode values accepted on a closed Connection in the records (prop-modes, error-open-failures, r-q41-create-session-counter/excl-open-ado-*, evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb 41c3afcc2c.a1 calls b:61, b:188, evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb 8efbd67ea8.a1 calls b:80, b:91, b:186, b:197); 99 is refused 0x800A0C93.</summary>
    private static readonly int[] AskedModes = [1, 2, 3, 4, 5, 8, 11, 12, 15, 16, 19];

    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("State", (self, args) => ((ConnectionObject)self).GetState())
        .Get("Version", (self, args) => Text(AdoVersion))
        .Get("Provider", (self, args) => ((ConnectionObject)self).GetProvider())
        .Put("Provider", (self, args) => ((ConnectionObject)self).PutProvider(args[0]))
        .Get("ConnectionString", (self, args) => ((ConnectionObject)self).GetConnectionString())
        .Put("ConnectionString", (self, args) => ((ConnectionObject)self).PutConnectionString(args[0]))
        .Get("Mode", (self, args) => ((ConnectionObject)self).GetMode())
        .Put("Mode", (self, args) => ((ConnectionObject)self).PutMode(args[0]))
        .Get("CursorLocation", (self, args) => ((ConnectionObject)self).GetCursorLocation())
        .Put("CursorLocation", (self, args) => ((ConnectionObject)self).PutCursorLocation(args[0]))
        .Get("CommandTimeout", (self, args) => ((ConnectionObject)self).GetCommandTimeout())
        .Put("CommandTimeout", (self, args) => ((ConnectionObject)self).PutCommandTimeout(args[0]))
        .Get("ConnectionTimeout", (self, args) => ((ConnectionObject)self).GetConnectionTimeout())
        .Get("IsolationLevel", (self, args) => ((ConnectionObject)self).GetIsolationLevel())
        .Put("IsolationLevel", (self, args) => ((ConnectionObject)self).PutIsolationLevel(args[0]))
        .Get("Attributes", (self, args) => ((ConnectionObject)self).GetAttributes())
        .Put("Attributes", (self, args) => ((ConnectionObject)self).PutAttributes(args[0]))
        .Get("DefaultDatabase", (self, args) => ((ConnectionObject)self).GetDefaultDatabase())
        .Put("DefaultDatabase", (self, args) => ((ConnectionObject)self).PutDefaultDatabase(args[0]))
        .Get("Errors", (self, args) => Object(((ConnectionObject)self).ErrorsCollection))
        .Get("Properties", (self, args) => ((ConnectionObject)self).GetProperties())
        .Method("Open", (self, args) => ((ConnectionObject)self).Open(args))
        .Method("Close", (self, args) => ((ConnectionObject)self).Close())
        .Method("BeginTrans", (self, args) => ((ConnectionObject)self).BeginTrans())
        .Method("CommitTrans", (self, args) => ((ConnectionObject)self).CommitTrans())
        .Method("RollbackTrans", (self, args) => ((ConnectionObject)self).RollbackTrans())
        .Method("Execute", (self, args) => ((ConnectionObject)self).Execute(args))
        .Method("Cancel", (self, args) => ((ConnectionObject)self).Cancel())
        .Method("OpenSchema", (self, args) => ((ConnectionObject)self).OpenSchema(args));

    /// <summary>The assigned text; null until one is assigned, which ADO reads as a null BSTR (r-str-ado-act/ado-open-provider-property).</summary>
    private string? _connectionString;
    private string? _providerProperty;
    private EffectiveProvider? _pinned;
    private int _mode;
    private int _cursorLocation = 2; // adUseServer
    private int _commandTimeout = 30;
    private int _isolationLevel = 4096; // adXactReadCommitted
    private int _attributes;
    private bool _failedOpenModeRefreshPending;
    private bool _unrecordedFailedOpenModeStringPending;
    private bool _connectionStringFromFailedOpen;
    private bool _isPersistenceOpen;
    internal interface IConnectionAsyncOperation
    {
        bool TryPoll(out bool stillExecuting, out Failure? failure);
        void Cancel(out Failure? failure);
    }

    private sealed record AsyncActionOutcome(ActionOutcome Outcome, bool Canceled, MappedProviderError? ExternalLockError = null);

    private sealed class AsyncActionOperation(
        ConnectionObject connection,
        AdoOpenSession session,
        string effectiveSql,
        TableEditContext? editContext,
        CancellationTokenSource cts) : IConnectionAsyncOperation
    {
        public long StartTimestamp { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
        public CancellationTokenSource Cts { get; } = cts;
        public Task<AsyncActionOutcome> Task { get; set; } = null!;
        public bool IsCanceled { get; set; }
        public bool Resolved { get; set; }
        public bool EventsEmitted { get; set; }
        public bool SettledAsCanceled { get; set; }
        public bool SettledFailed { get; set; }
        public int SettledRecordsAffected { get; set; }

        public bool TryPoll(out bool stillExecuting, out Failure? failure) =>
            TryPoll(out stillExecuting, out failure, emitExecuteComplete: false, ignoreMinPendingWindow: false);

        internal bool TryPoll(out bool stillExecuting, out Failure? failure, bool emitExecuteComplete, bool ignoreMinPendingWindow)
        {
            stillExecuting = false;
            failure = null;
            if (Resolved)
            {
                connection.ClearAsyncExecuteIfSame(this);
                return true;
            }
            if (!Task.IsCompleted || (!IsCanceled && !ignoreMinPendingWindow && ElapsedMs(StartTimestamp) < 80.0))
            {
                stillExecuting = true;
                return false;
            }
            AsyncActionOutcome result = Task.GetAwaiter().GetResult();
            Resolved = true;
            connection.ClearAsyncExecuteIfSame(this);
            Cts.Dispose();
            if (IsCanceled || result.Canceled)
            {
                SettledAsCanceled = true;
                connection.ClearErrors();
                if (emitExecuteComplete && !EventsEmitted)
                {
                    EventsEmitted = true;
                    // evidence/r-ado-async-pumped/async-lock-wait-cancel-pumped-nopoll-accdb (c18b1393d4.a1 seq 34-35)
                    // & polled (325b7b8ef3.a1): on a pumping STA, Connection.Cancel() delivers ExecuteComplete(5)
                    // with adStatusErrorsOccurred(2) and a transient Error object synchronously before returning,
                    // while leaving Connection.Errors empty.
                    connection.EmitCanceledActionExecuteComplete();
                }
                return true;
            }
            if (result.ExternalLockError is { } extLockErr)
            {
                SettledFailed = true;
                connection.SetProviderError(extLockErr.ErrorEntry);
                if (emitExecuteComplete && !EventsEmitted)
                {
                    EventsEmitted = true;
                    connection.EmitFailedExecuteComplete(noRecords: true, explicitCommand: null);
                }
                failure = extLockErr.ComFailure;
                return false;
            }
            bool ok = connection.ApplyAsyncActionOutcome(session, effectiveSql, editContext, result.Outcome, emitExecuteComplete && !EventsEmitted, out int affected, out failure);
            SettledFailed = !ok;
            SettledRecordsAffected = affected;
            if (emitExecuteComplete)
            {
                EventsEmitted = true;
            }
            return ok;
        }

        public void Cancel(out Failure? failure)
        {
            IsCanceled = true;
            Cts.Cancel();
            Task.GetAwaiter().GetResult();
            TryPoll(out _, out failure, emitExecuteComplete: connection.HasPumpedStaMessages, ignoreMinPendingWindow: true);
        }
    }

    private AdoOpenSession? _session;
    private AdoErrorsObject? _errors;
    private PropertiesObject? _properties;
    private HashSet<string>? _deletedRecordCommandTables;
    private readonly ConnectionPoint _events;
    private StaEventDispatcher? _staDispatcher;
    private AsyncConnectOperation? _asyncConnect;
    private CallResult? _pendingAsyncConnectFailure;
    private IConnectionAsyncOperation? _asyncExecute;
    private Failure? _pendingAsyncExecuteFailure;
    private readonly List<IConnectionAsyncOperation> _activeAsyncRecordsets = [];
    private bool _pendingConnectComplete;

    private ConnectionObject() : this(new ConnectionPoint(AdoTypes.ConnectionEventsMeta.Guid))
    {
    }

    private ConnectionObject(ConnectionPoint events) : base(Decl, Vtable, "ADODB.Connection", new ConnectionPointHub(events))
    {
        _events = events;
    }

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) =>
        member.Name is "Errors" or "Properties";

    public bool IsOpen => _session is not null || _isPersistenceOpen;

    public bool IsPersistenceOpen => _isPersistenceOpen;

    private int _ddlGeneration;

    public AdoOpenSession? OpenSession => _session;

    /// <summary>Effective depth-0 <c>Jet OLEDB:Page Timeout</c> in milliseconds (Perf-1, v1.3.1-master-plan.md §4.2).</summary>
    internal int EffectivePageTimeoutMs => _session?.EffectivePageTimeoutMs ?? AdoOpenSession.DefaultPageTimeoutMs;

    internal int DdlGeneration => _ddlGeneration;

    internal void IncrementDdlGeneration() => _ddlGeneration++;

    public int CursorLocationValue => _cursorLocation;

    internal AdoErrorObject? FirstErrorObject => _errors?.FirstErrorObject;

    internal void ClearAsyncExecuteIfSame(IConnectionAsyncOperation op)
    {
        if (ReferenceEquals(_asyncExecute, op))
        {
            _asyncExecute = null;
        }
    }

    internal StaEventDispatcher? EnsureStaDispatcher()
    {
        if (!_events.HasSinks)
        {
            return null;
        }
        return _staDispatcher ??= StaEventDispatcher.TryCreateForCurrentThread();
    }

    internal bool HasPumpedStaMessages => _staDispatcher?.HasPumpedMessages ?? false;

    private void DisposeStaDispatcher()
    {
        StaEventDispatcher? dispatcher = _staDispatcher;
        _staDispatcher = null;
        dispatcher?.Dispose();
    }

    private void OnStaAsyncConnectCompleted(AsyncConnectOperation op)
    {
        if (op.EventsEmitted || op.Canceled || !op.Task.IsCompleted)
        {
            return;
        }
        if (!op.Settled)
        {
            if (!ReferenceEquals(_asyncConnect, op))
            {
                return;
            }
            AsyncOpenOutcome outcome = op.Task.GetAwaiter().GetResult();
            _asyncConnect = null;
            CallResult applied = ApplyOpenOutcome(op.Request, outcome, isAsync: true);
            op.Settled = true;
            op.Succeeded = applied.Failure is null;
            if (!op.Succeeded)
            {
                // evidence/r-ado-async-pumped/async-connect-4controls-accdb (526ac63ad6.a1 seq 72-73):
                // ConnectComplete(7) fires on the pumping STA with pError + adStatusErrorsOccurred(2),
                // and the subsequent Connection.State read STILL raises the open failure once.
                _pendingAsyncConnectFailure = applied;
            }
        }
        op.EventsEmitted = true;
        _pendingConnectComplete = false;
        AdoEvents.ConnectComplete(_events, op.Succeeded ? null : FirstErrorObject, op.Succeeded ? AdoEventStatus.Ok : AdoEventStatus.ErrorsOccurred, this);
        if (!op.Succeeded && _asyncConnect is null && !IsOpen)
        {
            DisposeStaDispatcher();
        }
    }

    private void OnStaAsyncActionCompleted(AsyncActionOperation op)
    {
        if (op.EventsEmitted || op.IsCanceled || !op.Task.IsCompleted)
        {
            return;
        }
        if (!op.Resolved)
        {
            if (!ReferenceEquals(_asyncExecute, op))
            {
                return;
            }
            if (!op.TryPoll(out _, out Failure? fail, emitExecuteComplete: true, ignoreMinPendingWindow: true) && fail is not null)
            {
                // evidence/r-ado-async-pumped/async-lock-wait-cancel-pumped-nopoll-accdb (c18b1393d4.a1 seq 20-21)
                // & polled (325b7b8ef3.a1 seq 23-24): ExecuteComplete(5) fires on the pumping STA, and the
                // subsequent Connection.State read STILL raises the failure once.
                _pendingAsyncExecuteFailure = fail;
            }
            return;
        }
        // Control 3 race: State poll settled op before WM_APP_DISPATCH ran; deliver ExecuteComplete(5) once now.
        op.EventsEmitted = true;
        if (op.SettledAsCanceled)
        {
            return;
        }
        if (op.SettledFailed)
        {
            EmitFailedExecuteComplete(noRecords: true, explicitCommand: null);
        }
        else
        {
            EmitExecuteComplete(op.SettledRecordsAffected, null, AdoEventStatus.Ok, null, null);
        }
    }

    internal void EmitCanceledActionExecuteComplete()
    {
        if (!_events.HasSinks)
        {
            return;
        }
        var cancelErr = new AdoErrorObject(new AdoErrorEntry(
            unchecked((int)0x80004004),
            "Microsoft Access Database Engine",
            "Operation was canceled.",
            "",
            0,
            "",
            0));
        try
        {
            EmitExecuteComplete(0, cancelErr, AdoEventStatus.ErrorsOccurred, null, null);
        }
        finally
        {
            cancelErr.Release();
        }
    }

    private sealed record AsyncOpenRequest(
        string? OpenText,
        string? UserArg,
        string? PasswordArg,
        int Options,
        EffectiveProvider Effective,
        string SourceText,
        string? ConnectionStringSnapshot,
        bool ConnectionStringFromFailedOpenSnapshot,
        int ModeSnapshot,
        bool PropsModeModified,
        int PropsModeValue,
        bool LockingModeExplicit,
        string? PropsDataSource,
        Dictionary<string, OwnedVariant> InitValues,
        bool? PropsLargeFileMode = null);

    private enum AsyncOpenOutcomeKind
    {
        Success,
        FailAce,
        FailProvider,
        Refusal,
    }

    private sealed class AsyncOpenOutcome
    {
        public required AsyncOpenOutcomeKind Kind { get; init; }
        public SharedComSession? Shared { get; init; }
        public string? FullPath { get; init; }
        public string? DataSource { get; init; }
        public int EffectiveMode { get; init; }
        public int EngineType { get; init; }
        public int? LockingMode { get; init; }
        public bool IsAce { get; init; }
        public bool PersistSecurityInfo { get; init; }
        public bool StripExtendedProperties { get; init; }
        public int Scode { get; init; }
        public string? Description { get; init; }
        public int HelpContext { get; init; }
        public string? SqlState { get; init; }
        public int NativeError { get; init; }
        public Failure? Refusal { get; init; }
    }

    private sealed class AsyncConnectOperation(AsyncOpenRequest request, Task<AsyncOpenOutcome> task)
    {
        public AsyncOpenRequest Request { get; } = request;
        public Task<AsyncOpenOutcome> Task { get; } = task;
        public long StartTimestamp { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
        public bool Settled { get; set; }
        public bool Succeeded { get; set; }
        public bool EventsEmitted { get; set; }
        public bool Canceled { get; set; }
    }

    private static double ElapsedMs(long startTimestamp) =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    internal void EnterAsyncRecordset(IConnectionAsyncOperation op)
    {
        lock (_activeAsyncRecordsets)
        {
            if (!_activeAsyncRecordsets.Contains(op))
            {
                _activeAsyncRecordsets.Add(op);
            }
        }
    }

    internal void LeaveAsyncRecordset(IConnectionAsyncOperation op)
    {
        lock (_activeAsyncRecordsets)
        {
            _activeAsyncRecordsets.Remove(op);
        }
    }

    private bool HasExecutingAsyncRecordsets(out Failure? firstFailure)
    {
        firstFailure = null;
        IConnectionAsyncOperation[] snapshot;
        lock (_activeAsyncRecordsets)
        {
            if (_activeAsyncRecordsets.Count == 0)
            {
                return false;
            }
            snapshot = [.. _activeAsyncRecordsets];
        }
        bool anyExecuting = false;
        foreach (IConnectionAsyncOperation op in snapshot)
        {
            if (!op.TryPoll(out bool stillExecuting, out Failure? rsFail))
            {
                if (stillExecuting)
                {
                    anyExecuting = true;
                }
                else if (rsFail is not null)
                {
                    firstFailure ??= rsFail;
                }
            }
        }
        return anyExecuting;
    }

    internal bool CheckNotExecuting(out CallResult? result, bool propagateFailure = true)
    {
        result = null;
        if (_pendingAsyncExecuteFailure is { } pendingExecFail)
        {
            _pendingAsyncExecuteFailure = null;
            if (propagateFailure)
            {
                result = CallResult.Fail(pendingExecFail);
                return true;
            }
        }
        if (_asyncExecute is { } activeExec)
        {
            if (!activeExec.TryPoll(out bool stillExecuting, out Failure? execFail))
            {
                if (stillExecuting)
                {
                    result = Fail(AdoErrors.CannotPerformWhileExecuting);
                    return true;
                }
                _asyncExecute = null;
                if (propagateFailure && execFail is not null)
                {
                    result = CallResult.Fail(execFail);
                    return true;
                }
            }
            else
            {
                _asyncExecute = null;
            }
        }
        if (HasExecutingAsyncRecordsets(out Failure? rsFail))
        {
            result = Fail(AdoErrors.CannotPerformWhileExecuting);
            return true;
        }
        if (propagateFailure && rsFail is not null)
        {
            result = CallResult.Fail(rsFail);
            return true;
        }
        return false;
    }

    internal bool CheckNotConnectingOrExecuting(out CallResult? result, bool propagateFailure = true) =>
        CheckNotConnecting(out result) || CheckNotExecuting(out result, propagateFailure);

    internal bool CheckNotConnecting(out CallResult? result)
    {
        result = null;
        if (_asyncConnect is null && _pendingAsyncConnectFailure is null)
        {
            return false;
        }
        if (!PollAsyncConnect(out bool stillConnecting, out CallResult? fail))
        {
            if (stillConnecting)
            {
                result = Fail(AdoErrors.CannotPerformWhileConnecting);
                return true;
            }
            result = fail;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Ensure any in-flight <c>adAsyncConnect</c> has settled before inspecting <see cref="IsOpen"/>: returns
    /// <c>true</c> when not connecting (with a completed async connect settled), or <c>false</c> with
    /// <paramref name="failureResult"/> (<c>0x800A0E81</c> while connecting, or the async open failure).
    /// </summary>
    internal bool TryEnsureConnected(out CallResult? failureResult) =>
        !CheckNotConnecting(out failureResult);

    private bool PollAsyncConnect(out bool stillConnecting, out CallResult? failureResult)
    {
        stillConnecting = false;
        failureResult = null;
        if (_pendingAsyncConnectFailure is { } pendingFail)
        {
            _pendingAsyncConnectFailure = null;
            failureResult = pendingFail;
            return false;
        }
        if (_asyncConnect is not { } op)
        {
            return true;
        }
        if (!op.Task.IsCompleted || ElapsedMs(op.StartTimestamp) < 25.0)
        {
            stillConnecting = true;
            return false;
        }
        AsyncOpenOutcome outcome = op.Task.GetAwaiter().GetResult();
        _asyncConnect = null;
        CallResult applied = ApplyOpenOutcome(op.Request, outcome, isAsync: true);
        op.Settled = true;
        op.Succeeded = applied.Failure is null;
        if (applied.Failure is not null)
        {
            // Keep any active STA dispatcher alive so a Control 3 pump that follows this State poll
            // can still deliver ConnectComplete(7) and then dispose the dispatcher cleanly.
            failureResult = applied;
            return false;
        }
        return true;
    }

    private CallResult GetState()
    {
        if (!PollAsyncConnect(out bool stillConnecting, out CallResult? connectFail))
        {
            return stillConnecting ? Int32(2) : connectFail!.Value;
        }
        if (_pendingAsyncExecuteFailure is { } pendingExecFail)
        {
            _pendingAsyncExecuteFailure = null;
            return CallResult.Fail(pendingExecFail);
        }
        if (_asyncExecute is { } exec)
        {
            if (!exec.TryPoll(out bool stillExecuting, out Failure? execFail))
            {
                if (stillExecuting)
                {
                    return Int32(5);
                }
                _asyncExecute = null;
                return CallResult.Fail(execFail!);
            }
            _asyncExecute = null;
        }
        if (HasExecutingAsyncRecordsets(out Failure? rsFail))
        {
            return Int32(5);
        }
        if (rsFail is not null)
        {
            return CallResult.Fail(rsFail);
        }
        return Int32(IsOpen ? 1 : 0);
    }

    private CallResult Cancel()
    {
        if (_asyncConnect is { } pendingConnect)
        {
            if (!PollAsyncConnect(out bool stillConnecting, out CallResult? connectFail))
            {
                if (stillConnecting)
                {
                    pendingConnect.Canceled = true;
                    _asyncConnect = null;
                    AdoAsyncTestHooks.ReleaseIfPaused();
                    try
                    {
                        AsyncOpenOutcome outcome = pendingConnect.Task.GetAwaiter().GetResult();
                        if (outcome.Shared is { } shared)
                        {
                            AdoFilePool.CancelAcquire(shared);
                        }
                    }
                    finally
                    {
                        DisposeValues(pendingConnect.Request.InitValues);
                    }
                    _pendingConnectComplete = false;
                    ErrorsCollection.Clear();
                    return CallResult.Nothing;
                }
                return connectFail!.Value;
            }
        }
        if (!IsOpen)
        {
            return Fail(AdoErrors.ObjectClosed);
        }
        if (_pendingConnectComplete)
        {
            // b4f49df021.a1 call 150: Cancel() on an async-opened Connection flushes the queued ConnectComplete (dispid 7) on STA.
            _pendingConnectComplete = false;
            AdoEvents.ConnectComplete(_events, null, AdoEventStatus.Ok, this);
        }
        _pendingAsyncExecuteFailure = null;
        Failure? firstFailure = null;
        if (_asyncExecute is { } exec)
        {
            exec.Cancel(out Failure? cancelFail);
            _asyncExecute = null;
            if (cancelFail is not null)
            {
                firstFailure ??= cancelFail;
            }
        }
        IConnectionAsyncOperation[] asyncRecordsets;
        lock (_activeAsyncRecordsets)
        {
            asyncRecordsets = _activeAsyncRecordsets.Count > 0 ? [.. _activeAsyncRecordsets] : [];
        }
        foreach (IConnectionAsyncOperation op in asyncRecordsets)
        {
            op.Cancel(out Failure? rsCancelFail);
            if (rsCancelFail is not null)
            {
                firstFailure ??= rsCancelFail;
            }
        }
        return firstFailure is not null ? CallResult.Fail(firstFailure) : CallResult.Nothing;
    }

    internal void EmitWillExecute(
        string source,
        int cursorType,
        int lockType,
        int options,
        CommandObject? command,
        RecordsetObject? recordset) =>
        AdoEvents.WillExecute(_events, source, cursorType, lockType, options, command, recordset, this);

    internal void EmitExecuteComplete(
        long recordsAffected,
        AdoErrorObject? error,
        int status,
        CommandObject? command,
        RecordsetObject? recordset)
    {
        if (!_events.HasSinks)
        {
            return;
        }
        // r-q2-cursor-dao/errado-warning-infomessage #19/#33/#47/#58, r-q2-ado-misc/ado-events-command-identity #55/#86:
        // ExecuteComplete always delivers a non-null pCommand (explicit Command when used, otherwise a transient synthetic Command).
        CommandObject? synthetic = command is null ? CommandObject.CreateSynthetic() : null;
        try
        {
            AdoEvents.ExecuteComplete(_events, recordsAffected, error, status, command ?? synthetic, recordset, this);
        }
        finally
        {
            synthetic?.Release();
        }
    }

    public void ClearErrors() => ErrorsCollection.Clear();

    public void SetProviderError(AdoErrorEntry entry) => ErrorsCollection.Replace(entry);

    public void ReplaceProviderErrors(AdoErrorEntry[] entries) => ErrorsCollection.Replace(entries);

    public static unsafe int Create(HostBinding binding, nint outer, in Guid iid, nint* result) => Publish(new ConnectionObject(), outer, iid, result);

    /// <summary>The route the Connection's accepted inputs select now (a pinned provider stays), for a dependent object.</summary>
    public EffectiveProvider Effective(string? openText = null) => _pinned ?? Resolve(openText);

    private AdoErrorsObject ErrorsCollection => _errors ??= new AdoErrorsObject();

    /// <summary>
    /// By-reference scalar arguments (typed VT_BYREF|T and VT_BYREF|VT_VARIANT) behave as by-value for
    /// Connection.Open ConnectionString/UserID/Password/Options (p0-p3) on ACCDB (r-q35-byref-args/ado-conn-open).
    /// MDB ByRef forms are not recorded and stay refused by name.
    /// </summary>
    protected override bool AdmitsByRefScalarArgument(MemberDecl member, int parameter, ReadOnlySpan<nint> args) =>
        member.Name == "Open" && parameter is >= 0 and <= 3 && !IsTargetMdb(args.Length > 0 ? args[0] : 0);

    private bool IsTargetMdb(nint openArg0)
    {
        if (_session is { } open && open.Profile.Format == FileFormat.Jet4)
        {
            return true;
        }
        string? openText = null;
        if (openArg0 != 0)
        {
            NativeVariant* raw0 = Args.Cell(openArg0);
            NativeVariant deref0 = ((VarType)raw0->Vt & VarType.ByRef) != 0 ? ByRefValues.Dereference(raw0) : *raw0;
            if ((VarType)deref0.Vt == VarType.Bstr)
            {
                openText = Args.Text((nint)(&deref0));
            }
        }
        string? dataSource = null;
        string sourceText = openText ?? _connectionString ?? "";
        if (sourceText.Length > 0)
        {
            ConnectionText parsed = ConnectionText.Parse(sourceText);
            if (parsed.Keys.Count == 1 && !parsed.Keys[0].HasEquals)
            {
                dataSource = parsed.Keys[0].Key;
            }
            else
            {
                foreach (ConnectionKey key in parsed.Keys)
                {
                    if (key.HasEquals && string.Equals(key.Key, "Data Source", StringComparison.OrdinalIgnoreCase))
                    {
                        dataSource = key.Value;
                    }
                }
            }
        }
        if (string.IsNullOrEmpty(dataSource) && _properties is not null)
        {
            foreach (PropertySlot slot in _properties.ReadSlotsForOpen())
            {
                if (slot.Descriptor.Name == "Data Source" && slot.Modified)
                {
                    dataSource = ReadText(slot.Value);
                    break;
                }
            }
        }
        if (string.IsNullOrEmpty(dataSource))
        {
            return false;
        }
        string full;
        try
        {
            full = Path.GetFullPath(dataSource);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return dataSource.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase);
        }
        if (AdoFilePool.TryGetFormat(full, out FileFormat pooledFormat))
        {
            return pooledFormat == FileFormat.Jet4;
        }
        if (File.Exists(full) && SessionFile.Open(full, Admission.SharedReadOnly, out _) is { } file)
        {
            try
            {
                byte[] headerBytes = new byte[4096];
                if (file.GetExtent() >= (ulong)headerBytes.Length
                    && file.ReadAt(0, headerBytes).Status == TransferStatus.Complete
                    && ProfileSelector.Select(headerBytes, out FileProfile? profile) == ProfileRefusal.None
                    && profile is not null)
                {
                    return profile.Format == FileFormat.Jet4;
                }
            }
            finally
            {
                file.Dispose();
            }
        }
        return full.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Refuse unrecorded scalar VarTypes on Connection.Open before IDispatch coercion: across evidence only
    /// ConnectionString (BSTR), UserID/Password (BSTR or Null, r-ado-1b/conn-open-args), and Options (I4,
    /// r-ado-1b/conn-open-args seq 77, 94) are recorded (ByRef on ACCDB: r-q35-byref-args/ado-conn-open).
    /// </summary>
    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType) => (member.Name, parameter) switch
    {
        ("Open", 0) when sourceType != VarType.Bstr =>
            Failure.NotModelled("NotModelled.AdoConnectionOpenArgumentType", $"Connection.Open ConnectionString with {sourceType} argument (only BSTR and ACCDB ByRef BSTR are recorded)"),
        ("Open", 1 or 2) when sourceType is not (VarType.Bstr or VarType.Null) =>
            Failure.NotModelled("NotModelled.AdoConnectionOpenArgumentType", $"Connection.Open parameter {parameter} with {sourceType} argument (only BSTR, Null and ACCDB ByRef forms are recorded)"),
        ("Open", 3) when sourceType != VarType.I4 =>
            Failure.NotModelled("NotModelled.AdoConnectionOpenArgumentType", $"Connection.Open Options with {sourceType} argument (only I4 and ACCDB ByRef I4 are recorded)"),
        _ => null,
    };

    /// <summary>
    /// Handle IDispatch scalar coercion failure on Connection.Open: only recorded UserID/Password VT_NULL
    /// DISP_E_TYPEMISMATCH (r-ado-1b/conn-open-args seq 111: Open(Missing, Null, Null)) composes the pre-open
    /// ConnectionString, populates Errors with Provider Type mismatch, and fails with 0x80020005. Other non-Missing
    /// conversion failures on Open are refused by name.
    /// </summary>
    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion)
    {
        if (conversion.Missing || member.Name != "Open" || IsOpen)
        {
            return null;
        }
        if (conversion is not { Reason: ArgumentConversionReason.TypeMismatch, Parameter: 1 or 2, SourceType: VarType.Null })
        {
            return Failure.NotModelled(
                "NotModelled.AdoConnectionOpenArgumentConversion",
                $"Connection.Open parameter {conversion.Parameter} ({conversion.SourceType}) failed coercion with 0x{conversion.HResult:X8} (only UserID/Password Null TypeMismatch is recorded)");
        }
        EffectiveProvider effective = Effective();
        if (effective.Route != ProviderRoute.Ace)
        {
            return null;
        }
        if (!TryComposePreOpenConnectionStringIfUnset(effective.Name))
        {
            return Failure.NotImplemented($"Connection.Open composing pre-open ConnectionString with Mode={_mode} (not asked)");
        }
        ErrorsCollection.Replace(new AdoErrorEntry(
            HResultTypeMismatch, ProviderSource, "Type mismatch.", "", ProviderHelpContext, "", HResultTypeMismatch));
        return ProviderFailure(HResultTypeMismatch, "Type mismatch.", Decl.Iid);
    }

    /// <summary>
    /// The effective provider (II-12 §16: every applicable input resolved before classifying): the Provider key of the
    /// text Open passes or of ConnectionString, else the Provider property, else ADO's default. Keyword absence does not
    /// override an assigned Provider property (r-ado-1b/conn-cs-bare-path). A key and a property that disagree, a
    /// duplicated key with different values, or a case variant of the key are not decided by the records.
    /// </summary>
    private EffectiveProvider Resolve(string? openText)
    {
        ConnectionText text = ConnectionText.Parse(openText ?? _connectionString ?? "");
        ConnectionKey[] keys = text.Named("Provider", out bool caseVariant);
        if (caseVariant)
        {
            return new(ProviderRoute.Unresolved, "", "a Provider key in another case was not asked");
        }
        string[] values = [.. keys.Select(k => k.Value).Distinct(StringComparer.Ordinal)];
        if (values.Length > 1)
        {
            return new(ProviderRoute.Unresolved, "", "duplicate Provider keys with different values were not asked (ADO-PROVIDER)");
        }
        if (values.Length == 1)
        {
            if (_providerProperty is not null && !string.Equals(Unquoted(_providerProperty), values[0], StringComparison.Ordinal))
            {
                return new(ProviderRoute.Unresolved, "", "a Provider property and a different Provider key were not asked");
            }
            return EffectiveProvider.Classify(values[0], "the Provider key of the connection string");
        }
        if (_providerProperty is not null)
        {
            return EffectiveProvider.Classify(Unquoted(_providerProperty), "the Provider property");
        }
        return EffectiveProvider.Classify(EffectiveProvider.Default, openText is null && string.IsNullOrEmpty(_connectionString)
            ? "no provider named: ADO's default" : "no Provider key or property: ADO's default");
    }

    private static string Unquoted(string value)
    {
        string t = value.Trim();
        return t.Length >= 2 && (t[0] == '"' || t[0] == '\'') && t[^1] == t[0] ? t[1..^1] : t;
    }

    /// <summary>
    /// Provider: the pinned provider's name (always set while open or after Properties was read), else the connection
    /// string's Provider key as written (quotes kept: ado-connstring-keys) unless it was only populated by a failed
    /// Open(text) (r-str-ado-act/ado-open-alt-orders cc), else the property, else "MSDASQL".
    /// </summary>
    private CallResult GetProvider()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (_pinned is { } pinned)
        {
            return Text(pinned.Name);
        }
        if (!_connectionStringFromFailedOpen)
        {
            ConnectionKey[] keys = ConnectionText.Parse(_connectionString ?? "").Named("Provider", out bool caseVariant);
            string[] raws = [.. keys.Select(k => k.Raw).Distinct(StringComparer.Ordinal)];
            if (caseVariant || raws.Length > 1 || (raws.Length == 1 && _providerProperty is not null && _providerProperty != raws[0]))
            {
                return NotImplemented("Connection.Provider with conflicting Provider settings (ADO-PROVIDER, not asked)");
            }
            if (raws.Length == 1)
            {
                return Text(raws[0]);
            }
        }
        return Text(_providerProperty ?? EffectiveProvider.Default);
    }

    /// <summary>
    /// Provider = name: 0x800A0E79 while open (r-ado-1b/conn-set-while-open); while closed, stored as given until
    /// Properties pins another provider (0x800A0C94: r-fix-wire-ado/ado-provider-pin-isolated).
    /// </summary>
    private CallResult PutProvider(nint arg)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (IsOpen)
        {
            return Fail(AdoErrors.ObjectOpen);
        }
        string? name = Args.Text(arg);
        if (name is null)
        {
            return NotImplemented("Connection.Provider = a value that is not text");
        }
        if (_pinned is { } pinned)
        {
            return Unquoted(name) == pinned.Name
                ? NotImplemented("Connection.Provider = the pinned provider again (not asked)")
                : Fail(AdoErrors.ProviderDifferent);
        }
        if (!string.Equals(Unquoted(_providerProperty ?? ""), Unquoted(name), StringComparison.OrdinalIgnoreCase)
            && _properties is { } existingProps)
        {
            existingProps.Invalidate();
            existingProps.Release();
            _properties = null;
        }
        _providerProperty = name;
        return CallResult.Nothing;
    }

    private CallResult GetConnectionString()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (IsOpen)
        {
            if (_isPersistenceOpen)
            {
                return NotImplemented("Connection.ConnectionString while open on MSPersist (not recorded)");
            }
            AdoOpenSession s = _session!;
            if (s.LockingMode is not int lockingMode)
            {
                return NotImplemented(s.EffectiveMode == 12
                    ? $"Connection.ConnectionString while open with Mode=12 on {(s.Profile.IsAce ? "ACCDB" : "Jet 4 MDB")} (Jet OLEDB:Database Locking Mode is not recorded)"
                    : "Connection.ConnectionString while open on a Jet 4 MDB with Mode=16 (Jet OLEDB:Database Locking Mode is not recorded)");
            }
            return BuildOpenConnectionString(_pinned!.Value.Name, s.DataSource, s.EffectiveMode, s.EngineType, lockingMode, s.OpenInitValues);
        }
        if (_unrecordedFailedOpenModeStringPending)
        {
            return NotImplemented($"Connection.ConnectionString materialized after failed Open with Mode={_mode} (not recorded)");
        }
        return _connectionString is { } text ? Text(text) : CallResult.OfOwnedBstr(0);
    }

    /// <summary>ConnectionString = text: 0x800A0E79 while open (conn-set-while-open); kept verbatim while closed.</summary>
    private CallResult PutConnectionString(nint arg)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (IsOpen)
        {
            return Fail(AdoErrors.ObjectOpen);
        }
        string? text = Args.Text(arg);
        if (text is null)
        {
            return NotImplemented("Connection.ConnectionString = a value that is not text");
        }
        _connectionString = text;
        _failedOpenModeRefreshPending = false;
        _unrecordedFailedOpenModeStringPending = false;
        _connectionStringFromFailedOpen = false;
        return CallResult.Nothing;
    }

    private CallResult GetMode()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        return Int32(_mode);
    }

    private CallResult PutMode(nint arg)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (IsOpen)
        {
            return Fail(AdoErrors.ObjectOpen);
        }
        if (AdoArgs.Int32(arg) is not int mode)
        {
            return NotImplemented("Connection.Mode = a value that is not a number");
        }
        if (mode == 99)
        {
            return Fail(AdoErrors.NotAllowedInContext); // r-oledb-odbc/error-open-failures
        }
        if (!AskedModes.Contains(mode))
        {
            return NotImplemented($"Connection.Mode = {mode} (not asked)");
        }
        _mode = mode;
        _unrecordedFailedOpenModeStringPending = false;
        return CallResult.Nothing;
    }

    private CallResult GetCursorLocation()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        return Int32(_cursorLocation);
    }

    private CallResult PutCursorLocation(nint arg)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        int location = AdoArgs.Int32(arg) ?? -1;
        if (location is not (2 or 3))
        {
            return NotImplemented("Connection.CursorLocation other than adUseServer or adUseClient (not asked)");
        }
        _cursorLocation = location; // r-ado-1b/conn-cursorlocation-inherit, conn-set-while-open
        return CallResult.Nothing;
    }

    private CallResult GetCommandTimeout()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        return Int32(_commandTimeout);
    }

    /// <summary>CommandTimeout: a negative value is refused 0x800A0BB9 (r-q-ado-misc/results-timeout-values: -1); accepted while open (conn-set-while-open).</summary>
    private CallResult PutCommandTimeout(nint arg)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (AdoArgs.Int32(arg) is not int seconds)
        {
            return NotImplemented("Connection.CommandTimeout = a value that is not a number");
        }
        if (seconds < 0)
        {
            return Fail(AdoErrors.ArgumentsWrongType);
        }
        _commandTimeout = seconds;
        return CallResult.Nothing;
    }

    private CallResult GetConnectionTimeout()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        return Int32(15);
    }

    private CallResult GetIsolationLevel()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        return Int32(_isolationLevel);
    }

    private CallResult PutIsolationLevel(nint arg)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        int? level = AdoArgs.Int32(arg);
        if (level is null || !AdoTypes.IsolationLevelEnumDecl.Constants.Any(c => c.Value == level))
        {
            return NotImplemented("Connection.IsolationLevel outside IsolationLevelEnum (not asked)");
        }
        _isolationLevel = level.Value;
        return CallResult.Nothing;
    }

    private CallResult GetAttributes()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        return Int32(_attributes);
    }

    /// <summary>
    /// Attributes: outside an active transaction, admits 0, 131072 (adXactCommitRetaining; r-ado-1b/conn-set-while-open),
    /// or 393216 (adXactCommitRetaining | adXactAbortRetaining; r-oledb-odbc/txn-held-rows #146-161); inside an active
    /// transaction, admits only 131072 (#19) or 262144 (adXactAbortRetaining; #27) per r-q-cat-txn-lock/txn-support-ado-nesting.
    /// MSPersist mutations, 262144 outside a transaction, 0/393216 mid-transaction, and other values refuse by name.
    /// </summary>
    private CallResult PutAttributes(nint arg)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (AdoArgs.Int32(arg) is not int attrs)
        {
            return NotImplemented("Connection.Attributes = a value that is not a number");
        }
        if (_isPersistenceOpen)
        {
            return NotImplemented("Connection.Attributes mutation on an open MSPersist connection (not recorded)");
        }
        bool inTransaction = IsOpen && _session!.Transactions.Depth > 0;
        if (inTransaction)
        {
            // r-q-cat-txn-lock/txn-support-ado-nesting calls 19, 27: mid-transaction mutation is recorded only for 131072 and 262144.
            if (attrs is not (131072 or 262144))
            {
                return NotImplemented($"Connection.Attributes = {attrs} while in a transaction (only 131072 and 262144 are recorded mid-transaction)");
            }
        }
        else if (attrs is not (0 or 131072 or (131072 | 262144)))
        {
            // r-ado-1b/conn-set-while-open, r-oledb-odbc/txn-held-rows: depth 0 / closed accepts 0, 131072, or 393216 (262144 alone is not recorded at depth 0).
            return NotImplemented($"Connection.Attributes = {attrs} outside a transaction (only 0, 131072, and 393216 are recorded)");
        }
        _attributes = attrs;
        return CallResult.Nothing;
    }

    private CallResult GetDefaultDatabase()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (_isPersistenceOpen)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoMsPersistDefaultDatabase",
                "Connection.DefaultDatabase on an open MSPersist connection is not recorded"));
        }
        return IsOpen ? CallResult.OfOwnedBstr(0) : Fail(AdoErrors.ObjectClosed);
    }

    /// <summary>
    /// DefaultDatabase = text: 0x800A0E78 while closed; while open, 0x80040E21 with IErrorInfo on _Connection and
    /// two entries in Connection.Errors (r-ado-1b/conn-set-while-open).
    /// </summary>
    private CallResult PutDefaultDatabase(nint arg)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!IsOpen)
        {
            return Fail(AdoErrors.ObjectClosed);
        }
        if (_isPersistenceOpen)
        {
            return NotImplemented("Connection.DefaultDatabase put on an open MSPersist connection (not recorded)");
        }
        if (Args.Text(arg) is null)
        {
            return NotImplemented("Connection.DefaultDatabase = a value that is not text");
        }
        ErrorsCollection.Replace(
        [
            new AdoErrorEntry(HResultErrorsOccurred, AceEngineSource, MultipleStepDescription, "", 0, "", 0),
            new AdoErrorEntry(HResultErrorsOccurred, "ADODB.Connection", ReadOnlyPropertyDescription, "", ProviderHelpContext, "", HResultErrorsOccurred),
        ]);
        return CallResult.Fail(ReadOnlyPropertyFailure("ADODB.Connection", Decl.Iid, publishesErrorInfo: true));
    }

    private static string UnrecordedOpenPropertiesReason(int effectiveMode, bool isAce) =>
        effectiveMode == 12
            ? $"Connection.Properties while open with Mode=12 on {(isAce ? "ACCDB" : "Jet 4 MDB")} (open property inventory and Jet OLEDB:Database Locking Mode are not recorded)"
            : "Connection.Properties while open on a Jet 4 MDB with Mode=16 (open property inventory and Jet OLEDB:Database Locking Mode are not recorded)";

    /// <summary>
    /// Properties: same COM identity across closed -> open -> closed. Reading Properties while closed pins an admitted
    /// ACE provider (31 slots) or the default <c>MSDASQL</c> provider (14 <c>DBPROPSET_DBINIT</c> slots, pinned to
    /// <c>MSDASQL.1</c>); other non-ACE routes return <c>NotModelled.AdoProvider</c> without pinning.
    /// </summary>
    private CallResult GetProperties()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (IsOpen)
        {
            if (_isPersistenceOpen)
            {
                return NotImplemented("Connection.Properties while open on MSPersist (not recorded)");
            }
            if (_session!.LockingMode is null)
            {
                if (!_session.Profile.IsAce && _session.EffectiveMode == 16)
                {
                    // evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-mdb (4dffe1d02c.a1 calls 12-18):
                    // Jet 4 MDB default Mode=16 exposes Connection.Properties and Item("Jet OLEDB:Page Timeout")
                    // while Count, Refresh, and other Item(...) lookups stay refused by name.
                    if (_properties is null)
                    {
                        _properties = CreateProperties([AceProperties.CreateOpenPageTimeoutSlot()]);
                        _properties.MarkPageTimeoutOnly(
                            UnrecordedOpenPropertiesReason(_session.EffectiveMode, _session.Profile.IsAce),
                            static () => [AceProperties.CreateOpenPageTimeoutSlot()]);
                    }
                    return Object(_properties);
                }
                return NotImplemented(UnrecordedOpenPropertiesReason(_session.EffectiveMode, _session.Profile.IsAce));
            }
            return Object(_properties ??= CreateProperties(
                BuildOpenSlots(),
                HasNonDefaultOleDbServices(_session),
                BuildOpenNamedOnlySlots()));
        }
        EffectiveProvider effective = Effective();
        switch (effective.Route)
        {
            case ProviderRoute.Ace:
                _pinned = effective;
                if (_failedOpenModeRefreshPending && string.IsNullOrEmpty(_connectionString) && _mode != 0)
                {
                    // r-ado-1b/conn-datasource-spellings sp_extended: reading Properties after a failed ACE open with Mode set materializes Provider+Mode;.
                    // r-oledb-odbc/prop-modes #102, #240, #286, #332: Modes 2, 5, 11, 15 still expose closed Properties ("Mode", "Jet OLEDB:Database Locking Mode");
                    // defer any unrecorded Mode ConnectionString materialization until ConnectionString is actually read.
                    if (TryFormatMode(_mode) is { } modeName)
                    {
                        _connectionString = $"Provider={effective.Name};Mode={modeName};";
                    }
                    else
                    {
                        _unrecordedFailedOpenModeStringPending = true;
                    }
                    _failedOpenModeRefreshPending = false;
                }
                return Object(_properties ??= CreateProperties(
                    AceProperties.CreateClosed(_mode == 0 ? null : _mode),
                    initialNamedOnlySlots: BuildClosedNamedOnlySlots()));
            case ProviderRoute.Persistence:
                return NotImplemented("Connection.Properties of the MSPersist route (ADO-PERSIST, W-09/events-persistence-inventory)");
            case ProviderRoute.Refused when effective.Name is EffectiveProvider.Default or EffectiveProvider.DefaultPinned:
                // r-str-ado-act/ado-open-provider-property (#13-20, #41-62), r-fix-wire-ado/ado-provider-pin-isolated (#21-29),
                // r-q67-ready-gate/ado-provider-async-and-errors-accdb (#25-32): MSDASQL exposes its 14 DBPROPSET_DBINIT
                // properties and pins the Connection to "MSDASQL.1", while Connection.Open stays NotModelled.AdoProvider.
                _pinned = new EffectiveProvider(ProviderRoute.Refused, EffectiveProvider.DefaultPinned, effective.Why);
                if (string.IsNullOrEmpty(_connectionString))
                {
                    if (_failedOpenModeRefreshPending && _mode != 0)
                    {
                        if (TryFormatMode(_mode) is not { } modeName)
                        {
                            return NotImplemented($"Connection.Properties materializing ConnectionString with Mode={_mode} (not asked)");
                        }
                        _connectionString = $"Provider={EffectiveProvider.DefaultPinned};Mode={modeName};";
                        _failedOpenModeRefreshPending = false;
                    }
                    else
                    {
                        _connectionString = $"Provider={EffectiveProvider.DefaultPinned}";
                    }
                }
                return Object(_properties ??= CreateProperties(AceProperties.CreateClosedMsdasql(_mode == 0 ? null : _mode)));
            case ProviderRoute.Refused:
                return CallResult.Fail(effective.Refusal("Connection.Properties"));
            default:
                return NotImplemented("Connection.Properties: " + effective.Why);
        }
    }

    private PropertiesObject CreateProperties(
        PropertySlot[] slots,
        bool restrictInventoryToNamedLookup = false,
        PropertySlot[]? initialNamedOnlySlots = null) =>
        new(
            slots,
            () => ErrorsCollection.Clear(),
            entries => ErrorsCollection.Replace(entries),
            restrictInventoryToNamedLookup: restrictInventoryToNamedLookup,
            initialNamedOnlySlots: initialNamedOnlySlots,
            onPageTimeoutChanged: ms => _session?.SetConfiguredPageTimeoutMs(ms),
            isReadOnlySession: () => _session?.ReadOnly == true);

    private PropertySlot[] BuildOpenSlots()
    {
        AdoOpenSession s = _session!;
        return AceProperties.CreateOpen(s.OpenInitValues, s.DataSource, s.EffectiveMode, s.EngineType, s.LockingMode!.Value);
    }

    private PropertySlot[] BuildOpenNamedOnlySlots()
    {
        AdoOpenSession s = _session!;
        bool isLarge = s.Core.LargeFileState is LargeFileState.LargeCapable or LargeFileState.LargeActive;
        return [AceProperties.CreateOpenCalcDbLargeFileSlot(isLarge)];
    }

    private static PropertySlot[] BuildClosedNamedOnlySlots() =>
        [AceProperties.CreateClosedCalcDbLargeFileSlot()];

    /// <summary>
    /// Open(ConnectionString, UserID, Password, Options): resolves the effective provider first (II-12 §16), then opens
    /// an ACE database natively through CalcDb's ISAM (W-09/native-read-query). Non-ACE providers are refused with
    /// NotModelled.AdoProvider leaving the Connection closed and Errors untouched.
    /// </summary>
    internal static CallResult CreateOpenedAceConnection(string connectionString, out ConnectionObject? connection)
    {
        var candidate = new ConnectionObject();
        EffectiveProvider effective = candidate.Effective(connectionString);
        if (effective.Route == ProviderRoute.Refused)
        {
            candidate.Release();
            connection = null;
            return CallResult.Fail(effective.Refusal("Connection.Open"));
        }
        if (effective.Route != ProviderRoute.Ace)
        {
            candidate.Release();
            connection = null;
            return NotImplemented("Connection.Open: " + effective.Why);
        }
        CallResult result = candidate.OpenAceCore(connectionString, null, null, -1, effective);
        if (result.Failure is not null)
        {
            candidate.Release();
            connection = null;
            return result;
        }
        connection = candidate;
        return CallResult.Nothing;
    }

    private CallResult Open(ReadOnlySpan<nint> args)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (IsOpen)
        {
            return Fail(AdoErrors.ObjectOpen);
        }
        // Early-bound ADODB._Connection::Open declares defaultvalue("") for ConnectionString, UserID, and Password
        // (Ado.g.cs:162); a COM null BSTR (VT_BSTR with Pointer == 0) or empty BSTR "" is the IDL default (omitted).
        static bool TryReadOpenBstr(nint arg, out string? text)
        {
            if (arg == 0 || TypedCall.IsMissing(Args.Cell(arg)))
            {
                text = null;
                return true;
            }
            if (Args.TypeOf(arg) == VarType.Bstr && Args.Cell(arg)->Pointer == 0)
            {
                text = "";
                return true;
            }
            text = Args.Text(arg);
            return text is not null;
        }

        if (!TryReadOpenBstr(args[0], out string? rawOpenText))
        {
            return NotImplemented("Connection.Open with a ConnectionString that is not text");
        }
        bool hasExplicitEmptyOpenArg = args[0] != 0
            && !TypedCall.IsMissing(Args.Cell(args[0]))
            && rawOpenText is { Length: 0 };
        string? openText = string.IsNullOrEmpty(rawOpenText) ? null : rawOpenText;
        bool hasUserArg = args[1] != 0 && !TypedCall.IsMissing(Args.Cell(args[1]));
        bool hasPasswordArg = args[2] != 0 && !TypedCall.IsMissing(Args.Cell(args[2]));
        bool hasOptionsArg = args[3] != 0 && !TypedCall.IsMissing(Args.Cell(args[3]));
        EffectiveProvider effective = Effective(openText);
        if (effective.Route == ProviderRoute.Refused)
        {
            if (TryFailMsdasqlBarePathOpen(openText, args[1], args[2], hasOptionsArg, args[3], effective) is { } msdasqlBarePath)
            {
                return msdasqlBarePath;
            }
            if (TryFailRecordedNonAceOpen(openText, hasExplicitEmptyOpenArg, args[1], args[2], hasOptionsArg, args[3], effective) is { } recordedNonAce)
            {
                return recordedNonAce;
            }
            return CallResult.Fail(effective.Refusal("Connection.Open"));
        }
        if (effective.Route == ProviderRoute.Persistence)
        {
            // r-str-ado-act/ado-persist #60-63: Provider="MSPersist"; Open() -> State=1, Provider="MSPersist.1".
            // r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 calls 55..57: Options=16 -> State=2 (connecting).
            bool persistUserNonEmpty = !TryReadOpenBstr(args[1], out string? persistUser) || !string.IsNullOrEmpty(persistUser);
            bool persistPasswordNonEmpty = !TryReadOpenBstr(args[2], out string? persistPassword) || !string.IsNullOrEmpty(persistPassword);
            int persistOptions = !hasOptionsArg ? -1 : (AdoArgs.Int32(args[3]) ?? int.MinValue);
            if (persistUserNonEmpty || persistPasswordNonEmpty || persistOptions is not (-1 or 16))
            {
                return NotImplemented("Connection.Open of MSPersist with UserID, Password, or non-default Options (not recorded)");
            }
            if (persistOptions == 16)
            {
                var persistRequest = new AsyncOpenRequest(
                    openText,
                    null,
                    null,
                    persistOptions,
                    effective,
                    openText ?? _connectionString ?? "",
                    _connectionString,
                    _connectionStringFromFailedOpen,
                    _mode,
                    PropsModeModified: false,
                    PropsModeValue: 16,
                    LockingModeExplicit: false,
                    PropsDataSource: null,
                    new Dictionary<string, OwnedVariant>(StringComparer.Ordinal));
                EmitWillConnect(persistRequest);
                Task<AsyncOpenOutcome> persistTask = AdoAsyncTestHooks.IsPaused
                    ? Task.Run(() =>
                    {
                        AdoAsyncTestHooks.WaitIfPaused();
                        return new AsyncOpenOutcome
                        {
                            Kind = AsyncOpenOutcomeKind.Success,
                            IsAce = false,
                            DataSource = "",
                        };
                    })
                    : Task.FromResult(new AsyncOpenOutcome
                    {
                        Kind = AsyncOpenOutcomeKind.Success,
                        IsAce = false,
                        DataSource = "",
                    });
                _asyncConnect = new AsyncConnectOperation(persistRequest, persistTask);
                return CallResult.Nothing;
            }
            _isPersistenceOpen = true;
            _pinned = new EffectiveProvider(ProviderRoute.Persistence, "MSPersist.1", "MSPersist open");
            _failedOpenModeRefreshPending = false;
            _unrecordedFailedOpenModeStringPending = false;
            _connectionStringFromFailedOpen = false;
            ErrorsCollection.Clear();
            return CallResult.Nothing;
        }
        if (effective.Route != ProviderRoute.Ace)
        {
            return NotImplemented("Connection.Open: " + effective.Why);
        }

        if (!TryReadOpenBstr(args[1], out string? rawUserArg))
        {
            if (!TryComposePreOpenConnectionStringIfUnset(effective.Name))
            {
                return NotImplemented($"Connection.Open composing pre-open ConnectionString with Mode={_mode} (not asked)");
            }
            ErrorsCollection.Replace(new AdoErrorEntry(
                HResultTypeMismatch, ProviderSource, "Type mismatch.", "", ProviderHelpContext, "", HResultTypeMismatch));
            return CallResult.Fail(ProviderFailure(HResultTypeMismatch, "Type mismatch.", Decl.Iid));
        }
        if (!TryReadOpenBstr(args[2], out string? rawPasswordArg))
        {
            if (!TryComposePreOpenConnectionStringIfUnset(effective.Name))
            {
                return NotImplemented($"Connection.Open composing pre-open ConnectionString with Mode={_mode} (not asked)");
            }
            ErrorsCollection.Replace(new AdoErrorEntry(
                HResultTypeMismatch, ProviderSource, "Type mismatch.", "", ProviderHelpContext, "", HResultTypeMismatch));
            return CallResult.Fail(ProviderFailure(HResultTypeMismatch, "Type mismatch.", Decl.Iid));
        }
        string? userArg = string.IsNullOrEmpty(rawUserArg) ? null : rawUserArg;
        string? passwordArg = string.IsNullOrEmpty(rawPasswordArg) ? null : rawPasswordArg;

        int options = -1;
        if (hasOptionsArg)
        {
            if (AdoArgs.Int32(args[3]) is not int parsedOptions)
            {
                return NotImplemented("Connection.Open with non-numeric Options (not asked)");
            }
            options = parsedOptions;
        }
        if (options == 99)
        {
            // r-ado-1b/conn-open-args oe: Options=99 succeeds without opening, clears Errors, and composes ConnectionString without trailing ';'.
            if (!TryComposePreOpenConnectionStringIfUnset(effective.Name))
            {
                return NotImplemented($"Connection.Open composing pre-open ConnectionString with Mode={_mode} (not asked)");
            }
            ErrorsCollection.Clear();
            return CallResult.Nothing;
        }
        if (options == 32)
        {
            // r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 calls 41..43:
            // Open(..., Options=32) succeeds without opening (State=0, subsequent Close fails 0x800A0E78).
            ErrorsCollection.Clear();
            return CallResult.Nothing;
        }
        if (options is not (-1 or 0 or 16))
        {
            return NotImplemented($"Connection.Open with Options={options} (not asked)");
        }

        return OpenAceCore(openText, userArg, passwordArg, options, effective);
    }

    /// <summary>
    /// Default unpinned <c>MSDASQL</c> open of a bare file path exceeding ODBC <c>SQL_MAX_DSN_LENGTH</c> (32 chars)
    /// without <c>=</c> or <c>;</c> fails 0x80004005 (<c>SQLState = "IM010"</c>,
    /// <c>"[Microsoft][ODBC Driver Manager] Data source name too long"</c>, <c>IDBInitialize</c> IErrorInfo),
    /// resets <c>ConnectionString</c> to <c>""</c>, keeps <c>State = 0</c> and <c>Provider = "MSDASQL"</c>, and
    /// populates <c>Connection.Errors</c> (<c>evidence/r-ado-1b/conn-cs-bare-path</c> <c>683780018e.a1</c> calls 7, 31;
    /// <c>evidence/r-q67-ready-gate/ado-provider-async-and-errors-accdb</c> <c>de045d3da9.a1</c> calls 53, 71).
    /// Short DSNs (&lt;= 32 chars), empty strings, key=value strings, explicit/pinned <c>MSDASQL</c>, non-default
    /// <c>Mode</c>/<c>Options</c>, non-Admin credentials, and active event sinks stay refused as
    /// <c>NotModelled.AdoProvider</c>.
    /// </summary>
    private CallResult? TryFailMsdasqlBarePathOpen(
        string? openText,
        nint userArg,
        nint passwordArg,
        bool hasOptionsArg,
        nint optionsArg,
        EffectiveProvider effective)
    {
        const int OdbcMaxDsnLength = 32;
        const string DsnTooLongDescription = "[Microsoft][ODBC Driver Manager] Data source name too long";

        if (_pinned is not null
            || _providerProperty is not null
            || _mode != 0
            || _events.HasSinks
            || (openText is not null && !string.IsNullOrEmpty(_connectionString))
            || !string.Equals(effective.Name, EffectiveProvider.Default, StringComparison.Ordinal))
        {
            return null;
        }
        string sourceText = openText ?? _connectionString ?? "";
        if (string.IsNullOrWhiteSpace(sourceText)
            || sourceText.Length != sourceText.Trim().Length
            || sourceText.Length <= OdbcMaxDsnLength
            || sourceText.Contains('=', StringComparison.Ordinal)
            || sourceText.Contains(';', StringComparison.Ordinal))
        {
            return null;
        }
        if (hasOptionsArg)
        {
            NativeVariant optDeref = ByRefValues.Dereference(Args.Cell(optionsArg));
            if ((VarType)optDeref.Vt is not (VarType.I4 or VarType.I2)
                || AdoArgs.Int32(optionsArg) is not int parsedOpt
                || parsedOpt != -1)
            {
                return null;
            }
        }
        static bool TryReadOptionalBstr(nint arg, out string? text)
        {
            if (arg == 0 || TypedCall.IsMissing(Args.Cell(arg)))
            {
                text = null;
                return true;
            }
            if (Args.TypeOf(arg) == VarType.Bstr && Args.Cell(arg)->Pointer == 0)
            {
                text = "";
                return true;
            }
            text = Args.Text(arg);
            return text is not null;
        }
        if (!TryReadOptionalBstr(userArg, out string? rawUser)
            || !TryReadOptionalBstr(passwordArg, out string? rawPassword)
            || (!string.IsNullOrEmpty(rawUser) && !string.Equals(rawUser, "Admin", StringComparison.Ordinal))
            || !string.IsNullOrEmpty(rawPassword))
        {
            return null;
        }
        _connectionString = "";
        _connectionStringFromFailedOpen = false;
        _failedOpenModeRefreshPending = false;
        _unrecordedFailedOpenModeStringPending = false;
        ErrorsCollection.Replace(new AdoErrorEntry(
            HResultFail,
            OdbcProviderSource,
            DsnTooLongDescription,
            "",
            0,
            "IM010",
            0));
        return CallResult.Fail(OdbcOpenFailure(HResultFail, DsnTooLongDescription));
    }

    /// <summary>
    /// Recorded path-free / invalid non-ACE <c>Connection.Open</c> error matrix
    /// (<c>evidence/r-q104-ready-gate/ado-odbc-fetch-batches-and-cursor-edges-accdb</c> <c>9a5522abcf.a1</c>
    /// calls 184-255; <c>evidence/r-oledb-odbc/odbc-path-free-connections</c> <c>5e580a45cb.a1</c> calls 3-204):
    /// <list type="bullet">
    /// <item>MSDASQL + Access ODBC driver without <c>Dbq=</c> (<c>e1</c>/<c>o1</c>): <c>0x80040E4E</c> (<c>Errors.Count = 1</c>).</item>
    /// <item>MSDASQL + Access ODBC driver + missing-directory <c>Dbq=</c> (<c>e2</c>/<c>o2</c>/<c>o6</c>/<c>o7</c>): <c>0x80004005</c> (<c>Errors.Count = 2</c>: <c>S1009/-1023</c> + <c>IM006/0</c>).</item>
    /// <item>MSDASQL + missing/legacy ODBC driver or absent <c>DSN=</c> (<c>o3</c>/<c>o4</c>/<c>o5</c>), or explicit empty <c>Open("")</c> (<c>e5</c>): <c>0x80004005</c> (<c>Errors.Count = 1</c>: <c>IM002/0</c>).</item>
    /// <item>Unregistered provider ProgID (<c>e4</c>): <c>0x800A0E7A</c> (<c>ADODB.Connection</c>, <c>Errors.Count = 0</c>).</item>
    /// </list>
    /// Omitted <c>Open()</c>, <c>MSDASQL;Data Source=...</c>, known installed non-ACE providers, non-default
    /// <c>Mode</c>/<c>CursorLocation</c>/<c>Options</c>, credentials, pinned connections, and active event sinks stay
    /// refused as <c>NotModelled.AdoProvider</c>.
    /// </summary>
    private CallResult? TryFailRecordedNonAceOpen(
        string? openText,
        bool hasExplicitEmptyOpenArg,
        nint userArg,
        nint passwordArg,
        bool hasOptionsArg,
        nint optionsArg,
        EffectiveProvider effective)
    {
        const string AccessOdbcDriver = "{Microsoft Access Driver (*.mdb, *.accdb)}";
        const string OperationCanceledDescription = "Operation was canceled.";
        const string InvalidOdbcPathDescription = "[Microsoft][ODBC Microsoft Access Driver] '(unknown)' is not a valid path. Make sure that the path name is spelled correctly and that you are connected to the server on which the file resides.";
        const string DriverSetConnectAttrFailedDescription = "[Microsoft][ODBC Driver Manager] Driver's SQLSetConnectAttr failed";
        const string DataSourceNotFoundDescription = "[Microsoft][ODBC Driver Manager] Data source name not found and no default driver specified";

        if (_pinned is not null
            || _providerProperty is not null
            || _mode != 0
            || _cursorLocation != 2
            || _events.HasSinks
            || openText is not null)
        {
            return null;
        }
        if (hasOptionsArg)
        {
            NativeVariant optDeref = ByRefValues.Dereference(Args.Cell(optionsArg));
            if ((VarType)optDeref.Vt is not (VarType.I4 or VarType.I2)
                || AdoArgs.Int32(optionsArg) is not int parsedOpt
                || parsedOpt != -1)
            {
                return null;
            }
        }
        static bool TryReadEmptyOptionalBstr(nint arg)
        {
            if (arg == 0 || TypedCall.IsMissing(Args.Cell(arg)))
            {
                return true;
            }
            if (Args.TypeOf(arg) == VarType.Bstr && Args.Cell(arg)->Pointer == 0)
            {
                return true;
            }
            return Args.Text(arg) is { Length: 0 };
        }
        if (!TryReadEmptyOptionalBstr(userArg) || !TryReadEmptyOptionalBstr(passwordArg))
        {
            return null;
        }

        // e5 (9a5522abcf.a1 calls 245-254): explicit Open("") with default MSDASQL and empty ConnectionString.
        // SQLState and NativeError were not observed on ADODB.Error in 9a5522abcf.a1 and refuse as NotModelled.AdoErrorDetail.
        if (hasExplicitEmptyOpenArg
            && string.IsNullOrEmpty(_connectionString)
            && string.Equals(effective.Name, EffectiveProvider.Default, StringComparison.Ordinal))
        {
            ErrorsCollection.Replace(new AdoErrorEntry(
                HResultFail,
                OdbcProviderSource,
                DataSourceNotFoundDescription,
                "",
                0,
                null,
                null));
            return CallResult.Fail(OdbcOpenFailure(HResultFail, DataSourceNotFoundDescription));
        }

        if (string.IsNullOrEmpty(_connectionString))
        {
            return null;
        }

        ConnectionText parsed = ConnectionText.Parse(_connectionString);
        bool hasExplicitMsdasqlProvider = false;
        bool hasExplicitProviderKey = false;
        string? driver = null;
        string? dbq = null;
        string? dsn = null;
        string? extendedProperties = null;
        foreach (ConnectionKey key in parsed.Keys)
        {
            if (!key.HasEquals)
            {
                continue;
            }
            if (string.Equals(key.Key, "Provider", StringComparison.OrdinalIgnoreCase))
            {
                hasExplicitProviderKey = true;
                if (string.Equals(key.Value, EffectiveProvider.Default, StringComparison.Ordinal))
                {
                    hasExplicitMsdasqlProvider = true;
                }
            }
            else if (string.Equals(key.Key, "Driver", StringComparison.OrdinalIgnoreCase))
            {
                driver = key.Value;
            }
            else if (string.Equals(key.Key, "Dbq", StringComparison.OrdinalIgnoreCase))
            {
                dbq = key.Value;
            }
            else if (string.Equals(key.Key, "DSN", StringComparison.OrdinalIgnoreCase))
            {
                dsn = key.Value;
            }
            else if (string.Equals(key.Key, "Extended Properties", StringComparison.OrdinalIgnoreCase))
            {
                extendedProperties = key.Value;
            }
        }
        if (!string.IsNullOrEmpty(extendedProperties))
        {
            ConnectionText inner = ConnectionText.Parse(extendedProperties);
            foreach (ConnectionKey key in inner.Keys)
            {
                if (!key.HasEquals)
                {
                    continue;
                }
                if (driver is null && string.Equals(key.Key, "Driver", StringComparison.OrdinalIgnoreCase))
                {
                    driver = key.Value;
                }
                else if (dbq is null && string.Equals(key.Key, "Dbq", StringComparison.OrdinalIgnoreCase))
                {
                    dbq = key.Value;
                }
            }
        }

        // e4 (9a5522abcf.a1 calls 237-243): unregistered COM ProgID -> 0x800A0E7A (ADODB.Connection, helpContext 1240655).
        // Real installed non-ACE OLE DB providers resolve via CLSIDFromProgID and stay refused as NotModelled.AdoProvider.
        if (!string.Equals(effective.Name, EffectiveProvider.Default, StringComparison.Ordinal))
        {
            if (hasExplicitProviderKey && !IsComProgIdRegistered(effective.Name))
            {
                return Fail(AdoErrors.ProviderNotFound);
            }
            return null;
        }

        // e1 / o1 (9a5522abcf.a1 calls 184-198, 5e580a45cb.a1 calls 3-29):
        // Provider=MSDASQL + Access ODBC driver without Dbq -> 0x80040E4E (Errors.Count = 1).
        if (hasExplicitMsdasqlProvider
            && string.Equals(driver, AccessOdbcDriver, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(dbq)
            && string.IsNullOrEmpty(dsn))
        {
            ErrorsCollection.Replace(new AdoErrorEntry(
                HResultOperationCanceled,
                OdbcProviderSource,
                OperationCanceledDescription,
                "",
                0,
                "",
                0));
            return CallResult.Fail(OdbcOpenFailure(HResultOperationCanceled, OperationCanceledDescription));
        }

        // e2 / o2 / o6 / o7 (9a5522abcf.a1 calls 200-220, 5e580a45cb.a1 calls 32-58, 148-204):
        // Access ODBC driver with Dbq in a non-existent directory -> 0x80004005 (Errors.Count = 2: S1009/-1023 + IM006/0).
        if (string.Equals(driver, AccessOdbcDriver, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(dbq)
            && IsMissingDirectoryPath(dbq))
        {
            ErrorsCollection.Replace([
                new AdoErrorEntry(HResultFail, OdbcProviderSource, InvalidOdbcPathDescription, "", 0, "S1009", -1023),
                new AdoErrorEntry(HResultFail, OdbcProviderSource, DriverSetConnectAttrFailedDescription, "", 0, "IM006", 0),
            ]);
            return CallResult.Fail(OdbcOpenFailure(HResultFail, InvalidOdbcPathDescription));
        }

        // o3 / o4 / o5 (5e580a45cb.a1 calls 61-146):
        // explicit Provider=MSDASQL with an unregistered ODBC driver or unregistered DSN -> 0x80004005 (Errors.Count = 1;
        // SQLState/NativeError were not observed on ADODB.Error and refuse as NotModelled.AdoErrorDetail).
        // Registered non-Access drivers and configured DSNs stay refused as NotModelled.AdoProvider.
        if (hasExplicitMsdasqlProvider
            && ((!string.IsNullOrEmpty(driver)
                    && !string.Equals(driver, AccessOdbcDriver, StringComparison.OrdinalIgnoreCase)
                    && !IsOdbcDriverRegistered(driver))
                || (!string.IsNullOrEmpty(dsn)
                    && string.IsNullOrEmpty(driver)
                    && string.IsNullOrEmpty(dbq)
                    && !IsOdbcDsnRegistered(dsn))))
        {
            ErrorsCollection.Replace(new AdoErrorEntry(
                HResultFail,
                OdbcProviderSource,
                DataSourceNotFoundDescription,
                "",
                0,
                null,
                null));
            return CallResult.Fail(OdbcOpenFailure(HResultFail, DataSourceNotFoundDescription));
        }

        return null;
    }

    private static bool IsMissingDirectoryPath(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return false;
            }
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            return !string.IsNullOrEmpty(dir) && !Directory.Exists(dir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsComProgIdRegistered(string progId)
    {
        if (string.IsNullOrWhiteSpace(progId))
        {
            return false;
        }
        return ProviderProbeNative.CLSIDFromProgID(progId, out _) == 0;
    }

    private static bool IsOdbcDriverRegistered(string driverValue)
    {
        string name = driverValue.Trim();
        if (name.Length >= 2 && name[0] == '{' && name[^1] == '}')
        {
            name = name[1..^1];
        }
        if (name.Length == 0)
        {
            return false;
        }
        const string DriversKey = @"SOFTWARE\ODBC\ODBCINST.INI\ODBC Drivers";
        using Microsoft.Win32.RegistryKey? lm = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(DriversKey, writable: false);
        if (lm?.GetValue(name) is not null)
        {
            return true;
        }
        using Microsoft.Win32.RegistryKey? cu = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DriversKey, writable: false);
        return cu?.GetValue(name) is not null;
    }

    private static bool IsOdbcDsnRegistered(string dsnName)
    {
        string name = dsnName.Trim();
        if (name.Length == 0)
        {
            return false;
        }
        const string DsnKey = @"SOFTWARE\ODBC\ODBC.INI\ODBC Data Sources";
        using Microsoft.Win32.RegistryKey? cu = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(DsnKey, writable: false);
        if (cu?.GetValue(name) is not null)
        {
            return true;
        }
        using Microsoft.Win32.RegistryKey? lm = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(DsnKey, writable: false);
        return lm?.GetValue(name) is not null;
    }

    private static IEnumerable<string> ExtractDdlTargetTables(DdlStatement? statement)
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

    private CallResult OpenAceCore(string? openText, string? userArg, string? passwordArg, int options, EffectiveProvider effective)
    {
        var initValues = new Dictionary<string, OwnedVariant>(StringComparer.Ordinal);
        bool propsModeModified = false;
        int propsModeValue = 16;
        bool lockingModeExplicit = false;
        string? propsDataSource = null;
        bool? propsLargeFileMode = null;

        try
        {
            // Start from closed Properties values if initialized, else defaults.
            if (_properties is not null)
            {
                foreach (PropertySlot slot in _properties.ReadSlotsForOpen())
                {
                    initValues[slot.Descriptor.Name] = slot.Value.CopyPreservingReference();
                    if (slot.Descriptor.Name == "Mode" && slot.Modified)
                    {
                        propsModeModified = true;
                        propsModeValue = ReadInt32(slot.Value, 16);
                    }
                    else if (slot.Descriptor.Name == "Jet OLEDB:Database Locking Mode" && slot.Modified)
                    {
                        lockingModeExplicit = true;
                    }
                    else if (slot.Descriptor.Name == "Data Source" && slot.Modified)
                    {
                        propsDataSource = ReadText(slot.Value);
                    }
                }
                if (_properties.TryReadNamedOnlyBoolForOpen(AceProperties.CalcDbLargeFilePropertyName, out bool largePropVal, out bool largePropMod)
                    && largePropMod)
                {
                    propsLargeFileMode = largePropVal;
                }
            }
            else
            {
                foreach (PropertySlot slot in AceProperties.CreateClosed())
                {
                    initValues[slot.Descriptor.Name] = slot.Value;
                }
            }
        }
        catch
        {
            DisposeValues(initValues);
            throw;
        }

        var request = new AsyncOpenRequest(
            openText,
            userArg,
            passwordArg,
            options,
            effective,
            openText ?? _connectionString ?? "",
            _connectionString,
            _connectionStringFromFailedOpen,
            _mode,
            propsModeModified,
            propsModeValue,
            lockingModeExplicit,
            propsDataSource,
            initValues,
            propsLargeFileMode);

        if (options == 16)
        {
            // adAsyncConnect (b4f49df021.a1 calls 55..61, 168..173; evidence/r-ado-async-pumped/async-connect-4controls-accdb
            // 526ac63ad6.a1): emit WillConnect synchronously, transition State to 2, open on a worker task, and post
            // ConnectComplete(7) to the owning STA message queue so Controls 2 & 3 (pumping STA) deliver it while
            // Control 1 (non-pumping STA) does not.
            EmitWillConnect(request);
            _pendingAsyncConnectFailure = null;
            StaEventDispatcher? staDispatcher = EnsureStaDispatcher();
            var connectTask = Task.Run(() =>
            {
                AdoAsyncTestHooks.WaitIfPaused();
                return RunAceOpenWork(request);
            });
            var op = new AsyncConnectOperation(request, connectTask);
            _asyncConnect = op;
            if (staDispatcher is not null)
            {
                _ = connectTask.ContinueWith(
                    _ =>
                    {
                        if (!staDispatcher.IsDisposed)
                        {
                            staDispatcher.Post(() => OnStaAsyncConnectCompleted(op));
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            return CallResult.Nothing;
        }

        AsyncOpenOutcome outcome = RunAceOpenWork(request);
        return ApplyOpenOutcome(request, outcome, isAsync: false);
    }

    private void EmitWillConnect(AsyncOpenRequest request) =>
        AdoEvents.WillConnect(_events, request.OpenText, request.UserArg, request.PasswordArg, request.Options, this);

    private CallResult ApplyOpenOutcome(AsyncOpenRequest request, AsyncOpenOutcome outcome, bool isAsync)
    {
        switch (outcome.Kind)
        {
            case AsyncOpenOutcomeKind.Success:
                {
                    if (!isAsync)
                    {
                        EmitWillConnect(request);
                    }
                    if (request.Effective.Route == ProviderRoute.Persistence)
                    {
                        _isPersistenceOpen = true;
                        _pinned = new EffectiveProvider(ProviderRoute.Persistence, "MSPersist.1", "MSPersist open");
                        _failedOpenModeRefreshPending = false;
                        _unrecordedFailedOpenModeStringPending = false;
                        _connectionStringFromFailedOpen = false;
                        ErrorsCollection.Clear();
                        if (isAsync)
                        {
                            _pendingConnectComplete = true;
                        }
                        else
                        {
                            AdoEvents.ConnectComplete(_events, null, AdoEventStatus.Ok, this);
                        }
                        return CallResult.Nothing;
                    }
                    _session = new AdoOpenSession(
                        outcome.Shared!,
                        readOnly: outcome.EffectiveMode == 1,
                        outcome.DataSource!,
                        outcome.FullPath!,
                        outcome.EffectiveMode,
                        outcome.EngineType,
                        outcome.LockingMode,
                        request.InitValues);
                    _pinned = request.Effective;
                    _mode = outcome.EffectiveMode;
                    _failedOpenModeRefreshPending = false;
                    _unrecordedFailedOpenModeStringPending = false;
                    _connectionStringFromFailedOpen = false;
                    _connectionString = null;
                    ErrorsCollection.Clear();
                    if (outcome.LockingMode is not null)
                    {
                        _properties?.MarkStale(
                            BuildOpenSlots,
                            restrictInventoryToNamedLookup: HasNonDefaultOleDbServices(_session),
                            nextNamedOnlySlots: BuildOpenNamedOnlySlots);
                    }
                    else if (!outcome.IsAce && outcome.EffectiveMode == 16)
                    {
                        _properties?.MarkPageTimeoutOnly(
                            UnrecordedOpenPropertiesReason(outcome.EffectiveMode, outcome.IsAce),
                            static () => [AceProperties.CreateOpenPageTimeoutSlot()]);
                    }
                    else
                    {
                        _properties?.MarkUnrecorded(UnrecordedOpenPropertiesReason(outcome.EffectiveMode, outcome.IsAce));
                    }
                    if (isAsync)
                    {
                        _pendingConnectComplete = true;
                    }
                    else
                    {
                        AdoEvents.ConnectComplete(_events, null, AdoEventStatus.Ok, this);
                    }
                    return CallResult.Nothing;
                }
            case AsyncOpenOutcomeKind.FailAce:
                {
                    if (!isAsync)
                    {
                        EmitWillConnect(request);
                    }
                    return FailAceOpen(
                        request.OpenText,
                        outcome.PersistSecurityInfo,
                        outcome.Scode,
                        outcome.Description!,
                        outcome.HelpContext,
                        outcome.SqlState!,
                        outcome.NativeError,
                        emitConnectComplete: !isAsync,
                        stripExtendedProperties: outcome.StripExtendedProperties);
                }
            case AsyncOpenOutcomeKind.FailProvider:
                {
                    if (!isAsync)
                    {
                        EmitWillConnect(request);
                    }
                    return FailProviderOpen(
                        request.OpenText,
                        outcome.PersistSecurityInfo,
                        outcome.Scode,
                        outcome.Description!,
                        emitConnectComplete: !isAsync);
                }
            default:
                return CallResult.Fail(outcome.Refusal!);
        }
    }

    private AsyncOpenOutcome RunAceOpenWork(AsyncOpenRequest request)
    {
        Dictionary<string, OwnedVariant> initValues = request.InitValues;
        try
        {
            ConnectionText parsed = ConnectionText.Parse(request.SourceText);
            int? csMode = null;
            string? csDataSource = null;
            bool persistSecurityInfo = ReadBool(initValues["Persist Security Info"], false);
            bool lockingModeExplicit = request.LockingModeExplicit;
            bool? requestedLargeFileMode = request.PropsLargeFileMode;

            foreach (ConnectionKey key in parsed.Keys)
            {
                if (!key.HasEquals)
                {
                    if (parsed.Keys.Count == 1)
                    {
                        csDataSource = key.Key;
                        SetInitValue(initValues, "Data Source", OwnedVariant.FromText(key.Key));
                        continue;
                    }
                    // r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 call 31:
                    // extra standalone token without '=' alongside key=value pairs (e.g. ";bogusflag") is ignored.
                    if (parsed.Keys.Any(static k => k.HasEquals))
                    {
                        continue;
                    }
                    DisposeValues(initValues);
                    return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented("Connection.Open with a connection string fragment without '=' (not asked)") };
                }
                if (string.Equals(key.Key, "Provider", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (AceProperties.IsCalcDbLargeFileKey(key.Key))
                {
                    if (!AceProperties.TryParseCalcDbLargeFileValue(key.Value, out bool parsedLarge))
                    {
                        DisposeValues(initValues);
                        return new AsyncOpenOutcome
                        {
                            Kind = AsyncOpenOutcomeKind.FailProvider,
                            PersistSecurityInfo = persistSecurityInfo,
                            Scode = unchecked((int)0x800A0BB9),
                            Description = $"Invalid value '{key.Value}' for '{key.Key}' (expected True/False/1/0).",
                        };
                    }
                    if (requestedLargeFileMode is bool prevLarge && prevLarge != parsedLarge)
                    {
                        DisposeValues(initValues);
                        return new AsyncOpenOutcome
                        {
                            Kind = AsyncOpenOutcomeKind.FailProvider,
                            PersistSecurityInfo = persistSecurityInfo,
                            Scode = unchecked((int)0x800A0BB9),
                            Description = "Conflicting CalcDb Large-File Mode options in connection string / properties.",
                        };
                    }
                    requestedLargeFileMode = parsedLarge;
                    continue;
                }
                if (!AceProperties.TryFindInitEntry(key.Key, out int dataType, out bool caseVariant))
                {
                    DisposeValues(initValues);
                    if (caseVariant)
                    {
                        return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open with case-variant key '{key.Key}' (not asked)") };
                    }
                    // r-str-ado-act/ado-connstring-keys kb: unknown ACE key fails with 3170 "Could not find installable ISAM."
                    return new AsyncOpenOutcome
                    {
                        Kind = AsyncOpenOutcomeKind.FailAce,
                        PersistSecurityInfo = persistSecurityInfo,
                        Scode = HResultFail,
                        Description = "Could not find installable ISAM.",
                        HelpContext = 5003170,
                        SqlState = "3170",
                        NativeError = -69141536,
                    };
                }
                if (key.Key == "Mode")
                {
                    if (!TryParseMode(key.Value, out int parsedMode))
                    {
                        DisposeValues(initValues);
                        return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open with Mode='{key.Value}' (not asked)") };
                    }
                    csMode = parsedMode;
                    SetInitValue(initValues, "Mode", OwnedVariant.FromInt32(parsedMode));
                    continue;
                }
                OwnedVariant? parsedValue = ParseInitPropertyValue(dataType, key.Value);
                if (parsedValue is null)
                {
                    DisposeValues(initValues);
                    return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open with {key.Key}='{key.Value}' (not asked)") };
                }
                SetInitValue(initValues, key.Key, parsedValue);
                if (key.Key == "Data Source")
                {
                    csDataSource = key.Value;
                }
                else if (key.Key == "Jet OLEDB:Database Locking Mode")
                {
                    lockingModeExplicit = true;
                }
                else if (key.Key == "Persist Security Info")
                {
                    persistSecurityInfo = ReadBool(parsedValue, false);
                }
            }

            string extProps = ReadText(initValues["Extended Properties"]);
            if (!string.IsNullOrEmpty(extProps))
            {
                string extDataSource = csDataSource ?? request.PropsDataSource ?? ReadText(initValues["Data Source"]);
                if (!string.IsNullOrEmpty(extDataSource) && File.Exists(extDataSource))
                {
                    bool isJetDatabasePath = extDataSource.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
                        || extDataSource.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase);
                    if (isJetDatabasePath && string.Equals(extProps, "Excel 12.0 Xml;HDR=Yes", StringComparison.OrdinalIgnoreCase))
                    {
                        // evidence/r-oledb-odbc/error-open-failures (#50-55): opening an ACCDB/MDB file with Excel 12.0 Xml Extended Properties fails ACE 3274.
                        DisposeValues(initValues);
                        return new AsyncOpenOutcome
                        {
                            Kind = AsyncOpenOutcomeKind.FailAce,
                            PersistSecurityInfo = persistSecurityInfo,
                            StripExtendedProperties = true,
                            Scode = HResultFail,
                            Description = "External table is not in the expected format.",
                            HelpContext = 5003274,
                            SqlState = "3274",
                            NativeError = -328602519,
                        };
                    }
                    if (string.Equals(extProps, "Text", StringComparison.OrdinalIgnoreCase))
                    {
                        // evidence/r-oledb-odbc/error-open-failures (#66-71): opening a file path (not a directory) with Extended Properties=Text fails ACE 3044.
                        DisposeValues(initValues);
                        return new AsyncOpenOutcome
                        {
                            Kind = AsyncOpenOutcomeKind.FailAce,
                            PersistSecurityInfo = persistSecurityInfo,
                            StripExtendedProperties = true,
                            Scode = HResultFail,
                            Description = $"'{extDataSource}' is not a valid path. Make sure that the path name is spelled correctly and that you are connected to the server on which the file resides.",
                            HelpContext = 5003044,
                            SqlState = "3044",
                            NativeError = -534774783,
                        };
                    }
                }
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented("Connection.Open with Extended Properties (external ISAMs are outside CalcDb)") };
            }

            if (request.PropsModeModified && !AskedModes.Contains(request.PropsModeValue))
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open with Properties(\"Mode\")={request.PropsModeValue} (not asked)") };
            }

            bool defaultMode = csMode is null && request.ModeSnapshot == 0 && !request.PropsModeModified;
            int effectiveMode = csMode ?? (request.ModeSnapshot != 0 ? request.ModeSnapshot : request.PropsModeModified ? request.PropsModeValue : 16);
            if (effectiveMode is 2 or 4 or 5 or 11 or 15)
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.FailProvider,
                    PersistSecurityInfo = persistSecurityInfo,
                    Scode = HResultErrorsOccurred,
                    Description = MultipleStepDescription,
                };
            }
            if (effectiveMode is not (1 or 3 or 8 or 12 or 16 or 19))
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open with Mode={effectiveMode} (not asked)") };
            }

            if (csDataSource is not null && request.PropsDataSource is not null)
            {
                if (request.OpenText is null && request.ConnectionStringFromFailedOpenSnapshot)
                {
                    csDataSource = null;
                    SetInitValue(initValues, "Data Source", OwnedVariant.FromText(request.PropsDataSource));
                }
                else if (request.OpenText is not null && PathsEqual(csDataSource, request.PropsDataSource))
                {
                    // r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 calls 49..53:
                    // Properties("Data Source") = fullpath + Open("...;Data Source=work\...") for the same file opens cleanly.
                }
                else
                {
                    DisposeValues(initValues);
                    return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented("Connection.Open with Data Source set in both ConnectionString and Properties(\"Data Source\") (not asked)") };
                }
            }

            string dataSource = csDataSource ?? request.PropsDataSource ?? ReadText(initValues["Data Source"]);
            if (string.IsNullOrEmpty(dataSource))
            {
                DisposeValues(initValues);
                if (request.SourceText.Length > 0 && string.IsNullOrWhiteSpace(request.SourceText))
                {
                    // r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 calls 21, 23:
                    // Open("   ") and ConnectionString="   "; Open() fail ACE 3055 (0x80004005, "Not a valid file name.").
                    return new AsyncOpenOutcome
                    {
                        Kind = AsyncOpenOutcomeKind.FailAce,
                        PersistSecurityInfo = persistSecurityInfo,
                        Scode = HResultFail,
                        Description = "Not a valid file name.",
                        HelpContext = 5003055,
                        SqlState = "3055",
                        NativeError = 0,
                    };
                }
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.FailProvider,
                    PersistSecurityInfo = persistSecurityInfo,
                    Scode = HResultAuthFailed,
                    Description = "Authentication failed.",
                };
            }

            string userId = request.UserArg ?? ReadText(initValues["User ID"]);
            string password = request.PasswordArg ?? ReadText(initValues["Password"]);
            if (!string.IsNullOrEmpty(userId) && !string.Equals(userId, "Admin", StringComparison.OrdinalIgnoreCase))
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.FailAce,
                    PersistSecurityInfo = persistSecurityInfo,
                    Scode = HResultAuthFailed,
                    Description = "Cannot start your application. The workgroup information file is missing or opened exclusively by another user.",
                    HelpContext = 5003028,
                    SqlState = "3028",
                    NativeError = -124520301,
                };
            }
            if (!string.IsNullOrEmpty(password))
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.FailAce,
                    PersistSecurityInfo = persistSecurityInfo,
                    Scode = HResultAuthFailed,
                    Description = "Cannot start your application. The workgroup information file is missing or opened exclusively by another user.",
                    HelpContext = 5003028,
                    SqlState = "3028",
                    NativeError = -124520301,
                };
            }

            if (dataSource.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.FailAce,
                    PersistSecurityInfo = persistSecurityInfo,
                    Scode = HResultFail,
                    Description = "Your network access was interrupted. To continue, close the database, and then open it again.",
                    HelpContext = 5003043,
                    SqlState = "3043",
                    NativeError = -66913278,
                };
            }

            string full;
            try
            {
                full = Path.GetFullPath(dataSource);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open with malformed path '{dataSource}' ({e.GetType().Name}, not asked)") };
            }

            string? directory = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.FailAce,
                    PersistSecurityInfo = persistSecurityInfo,
                    Scode = HResultFail,
                    Description = $"'{dataSource}' is not a valid path. Make sure that the path name is spelled correctly and that you are connected to the server on which the file resides.",
                    HelpContext = 5003044,
                    SqlState = "3044",
                    NativeError = -534774783,
                };
            }

            if (!File.Exists(full))
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.FailAce,
                    PersistSecurityInfo = persistSecurityInfo,
                    Scode = HResultFail,
                    Description = $"Could not find file '{dataSource}'.",
                    HelpContext = 5003024,
                    SqlState = "3024",
                    NativeError = -534578963,
                };
            }

            if ((File.GetAttributes(full) & FileAttributes.ReadOnly) != 0)
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented("Connection.Open of a read-only file (Read-Only Data Source on read-only files was not asked)") };
            }

            int localeId = ReadInt32(initValues["Locale Identifier"], 1033);
            if (localeId != 1033)
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open with Locale Identifier={localeId} (only 1033 was asked)") };
            }

            // evidence/r-oledb-odbc/act-services-variants (2aaae78a8b.a1) and evidence/r-oledb-odbc/act-provider-identity (25acbba9f2.a1):
            // only OLE DB Services values -6 (default), -5, -4, -2, -1, and 0 are recorded.
            int oleDbServices = ReadInt32(initValues["OLE DB Services"], -6);
            if (oleDbServices is not (-6 or -5 or -4 or -2 or -1 or 0))
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.Refusal,
                    Refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenOleDbServices",
                        $"Connection.Open with OLE DB Services={oleDbServices} is not recorded (only -6, -5, -4, -2, -1 and 0 are recorded)"),
                };
            }
            if (oleDbServices != -6 && effectiveMode != 1)
            {
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.Refusal,
                    Refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenOleDbServicesMode",
                        $"Connection.Open with explicit OLE DB Services={oleDbServices} and Mode={effectiveMode} is not recorded (evidence/r-oledb-odbc/act-services-variants records Mode=Read only)"),
                };
            }

            bool exclusive = effectiveMode == 12;
            bool shareDenyWrite = effectiveMode == 8;
            bool readOnly = effectiveMode == 1;
            if (FileSessionPool.FindCoordinator(full) is { } existingCoord
                && existingCoord.HasExclusiveConflict(EngineKind.Ado, exclusive || shareDenyWrite, readOnly, out EngineKind holderKind, out bool holderExclusive, out bool holderReadOnly, out FileFormat? conflictFormat))
            {
                DisposeValues(initValues);
                return BuildExclusiveConflictOutcome(dataSource, full, exclusive, shareDenyWrite, readOnly, persistSecurityInfo, holderKind, holderExclusive, holderReadOnly, conflictFormat);
            }

            Admission admission = (exclusive, shareDenyWrite, readOnly) switch
            {
                (true, _, false) => Admission.Exclusive,
                (true, _, true) => Admission.ReaderOnly,
                (false, true, _) => Admission.SingleWriterShareRead,
                (false, false, false) => Admission.SharedReadWrite,
                (false, false, true) => Admission.SharedReadOnly,
            };
            if (SessionFile.Open(full, admission, out OpenResult opened) is not { } file)
            {
                DisposeValues(initValues);
                if ((exclusive || shareDenyWrite)
                    && opened.SharingViolation
                    && LockFile.TryReadActiveSharedHolder(full, out string? lockUser, out string? lockMachine))
                {
                    // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1
                    // calls b:70, b:92 ACCDB; b:176, b:198 Jet 4 MDB): ADO Mode=12 (adModeShareExclusive) and
                    // Mode=8 (adModeShareDenyWrite) against a live cross-process DAO shared RW holder fail
                    // 0x80004005 (helpContext=5003045, IID_IDBInitialize). Classify ACCDB vs Jet 4 MDB by reading
                    // the 4096-byte header under SharedReadOnly (which shares with a DAO RW holder), falling back
                    // to the lockfile extension only if the OS sharing mode also blocks read-only inspection.
                    bool isAccdb = TryClassifyIsAceHeader(full)
                        ?? LockFile.PathFor(full).EndsWith(".laccdb", StringComparison.OrdinalIgnoreCase);
                    return BuildSharedHolderConflictOutcome(isAccdb, lockUser!, lockMachine!, persistSecurityInfo);
                }
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open when the file cannot be opened for reading (Win32 {opened.NativeError}, sharing violation {opened.SharingViolation})") };
            }
            if (shareDenyWrite)
            {
                file.Dispose();
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.Refusal,
                    Refusal = Failure.NotModelled(
                        "NotModelled.AdoModeShareDenyWriteUnheld",
                        "Connection.Open with Mode=8 (adModeShareDenyWrite) on an unheld file is not recorded"),
                };
            }

            byte[] headerBytes = new byte[4096];
            if (file.GetExtent() < (ulong)headerBytes.Length || file.ReadAt(0, headerBytes).Status != TransferStatus.Complete)
            {
                file.Dispose();
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented("Connection.Open of a file shorter than one page") };
            }

            ProfileRefusal profileRefusal = ProfileSelector.Select(headerBytes, out FileProfile? selectedProfile);
            if (selectedProfile is null)
            {
                file.Dispose();
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open of this file profile ({profileRefusal})") };
            }
            FileProfile profile = selectedProfile;
            if (!profile.IsAce && oleDbServices != -6)
            {
                file.Dispose();
                DisposeValues(initValues);
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.Refusal,
                    Refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenOleDbServicesMdb",
                        $"Connection.Open on Jet 4 MDB with explicit OLE DB Services={oleDbServices} is not recorded (evidence/r-oledb-odbc/act-services-variants records ACCDB only)"),
                };
            }

            FormatDescriptor format = profile.Descriptor;
            string databasePassword = ReadText(initValues["Jet OLEDB:Database Password"]);
            if (!DatabaseProtection.TryAuthenticate(headerBytes, databasePassword, out DatabaseProtectionInfo? protInfo, out IFormatPageCipher cipher, out _, format))
            {
                file.Dispose();
                DisposeValues(initValues);
                if (protInfo?.Kind == DatabaseProtectionKind.UnsupportedProvider)
                {
                    return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotModelled("NotModelled.UnsupportedCryptoProvider", protInfo.FailureDetail ?? "unsupported encryption provider") };
                }
                return new AsyncOpenOutcome
                {
                    Kind = AsyncOpenOutcomeKind.FailAce,
                    PersistSecurityInfo = persistSecurityInfo,
                    Scode = HResultAuthFailed,
                    Description = "Not a valid password.",
                    HelpContext = 5003031,
                    SqlState = "3031",
                    NativeError = -124782449,
                };
            }
            DatabaseHeader decodedHeader = DatabaseHeader.Decode(headerBytes, format);
            if (decodedHeader.SortOrder.Identifier != TextSortOrder.GeneralIdentifier)
            {
                file.Dispose();
                DisposeValues(initValues);
                return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open of a database with sort identifier {decodedHeader.SortOrder.Identifier} (only General 1033 was asked)") };
            }

            // BUG-PEER-LOCK-ADMISSION (W-11/W-12): join companion .laccdb/.ldb BEFORE catalog bootstrap so peers
            // see this shared ADO session throughout bootstrap, and release the slot cleanly if bootstrap fails.
            LockFile? lockFile = null;
            if (!exclusive)
            {
                lockFile = LockFile.Join(full, Environment.MachineName, "Admin", out int? lockError);
                if (lockFile is null)
                {
                    file.Dispose();
                    DisposeValues(initValues);
                    return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open when the lock file cannot be joined (Win32 {lockError})") };
                }
            }

            InProcessFileCoordinator coordinator = FileSessionPool.GetOrCreateCoordinator(full);
            ulong pages = file.GetExtent() / (ulong)format.PageSize;
            ulong initialExtentLimit = profile.IsAce && (profile.IsLargeFileSealed || pages > LargeFileMode.StandardMaxPages)
                ? LargeFileMode.LargeFileMaxExtentBytes
                : LargeFileMode.StandardMaxExtentBytes;
            bool kept = false;
            EncryptedDatabaseFile? encryptedFile = null;
            ComDatabaseSession? freshCore = null;
            try
            {
                PageCache cache = file.CreateCache(
                    format.PageSize,
                    CachePages,
                    coordinator.Locks,
                    cipher,
                    out encryptedFile,
                    extentPolicy: new FileExtentPolicy(initialExtentLimit));
                CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pages, out CatalogFailure? catalogFailure, readProperties: true);
                if (catalog is null)
                {
                    return new AsyncOpenOutcome
                    {
                        Kind = AsyncOpenOutcomeKind.Refusal,
                        Refusal = Failure.NotImplemented(catalogFailure?.Kind == CatalogFailureKind.NotPlaintext
                            ? "Connection.Open of an encrypted database (W-L1)"
                            : "Connection.Open when the catalog cannot be read: " + catalogFailure),
                    };
                }

                freshCore = new ComDatabaseSession(file, lockFile, cache, profile, decodedHeader, pages, catalog, readOnly: readOnly, "ADO session", exclusive: exclusive, encryptedFile: encryptedFile);
                if (!freshCore.TryAttachFileCoordinator(coordinator, EngineKind.Ado, out EngineKind raceHolderKind, out bool raceHolderExclusive, out bool raceHolderReadOnly, out FileFormat? raceConflictFormat))
                {
                    return BuildExclusiveConflictOutcome(dataSource, full, exclusive, shareDenyWrite, readOnly, persistSecurityInfo, raceHolderKind, raceHolderExclusive, raceHolderReadOnly, raceConflictFormat);
                }

                // Astra C1 (A-04 §2.1, §6.6, R-LARGE-1/LFM-OVER2G): unsealed ACCDB exceeding 524,287 pages must NEVER
                // be admitted for ordinary shared read-write mutation before explicit exclusive validation & sealing.
                LargeFileAdmissionDecision admissionDecision = freshCore.LargeFileAdmission;
                if (admissionDecision.State == LargeFileState.UnsealedOversizedRecovery && !readOnly && !exclusive)
                {
                    return new AsyncOpenOutcome
                    {
                        Kind = AsyncOpenOutcomeKind.FailAce,
                        PersistSecurityInfo = persistSecurityInfo,
                        Scode = HResultFail,
                        Description = admissionDecision.FailureDetail
                            ?? "Unsealed oversized ACCDB (> 524,287 pages without Page 0 0x80 seal; Astra C1 UnsealedOversizedRecovery) requires read-only inspection or exclusive sealing/compaction.",
                        HelpContext = 5003049,
                        SqlState = "3049",
                        NativeError = -78972086,
                    };
                }
                if (pages > LargeFileMode.LargeFileMaxPages && profile.IsAce)
                {
                    return new AsyncOpenOutcome
                    {
                        Kind = AsyncOpenOutcomeKind.FailAce,
                        PersistSecurityInfo = persistSecurityInfo,
                        Scode = HResultFail,
                        Description = admissionDecision.FailureDetail ?? "Database exceeds 64 GiB Large-File Mode ceiling.",
                        HelpContext = 5003049,
                        SqlState = "3049",
                        NativeError = -78972086,
                    };
                }

                // A-04 §§3.1, 6.6 (N8, T-LARGE-15, Book v1.3 RC-65): explicit CalcDbLargeFile handling on Open.
                if (requestedLargeFileMode is bool wantLarge)
                {
                    if (!profile.IsAce)
                    {
                        return new AsyncOpenOutcome
                        {
                            Kind = AsyncOpenOutcomeKind.FailProvider,
                            PersistSecurityInfo = persistSecurityInfo,
                            Scode = unchecked((int)0x800A0BB9),
                            Description = "Large-File Mode is supported only on ACE ACCDB databases, not Jet 4 MDB (A-04 D-LARGE-1).",
                        };
                    }
                    bool currentlyLarge = admissionDecision.State is LargeFileState.LargeCapable or LargeFileState.LargeActive;
                    if (wantLarge && !currentlyLarge)
                    {
                        if (!exclusive || readOnly)
                        {
                            return new AsyncOpenOutcome
                            {
                                Kind = AsyncOpenOutcomeKind.FailProvider,
                                PersistSecurityInfo = persistSecurityInfo,
                                Scode = unchecked((int)0x800A0BB9),
                                Description = "Enabling CalcDbLargeFile on a Standard ACCDB via Connection.Open requires exclusive read-write access (Mode=12).",
                            };
                        }
                        using var optTxn = new TransactionCoordinator(new LockerId(1))
                        {
                            Publisher = freshCore,
                            Clock = static () => TimeSpan.Zero,
                        };
                        var optWriter = new SchemaWriter(freshCore.Cache, format, freshCore.Catalog, freshCore.PageCount, decodedHeader.SortOrder);
                        SchemaOutcome optOutcome = LargeFileProperty.TrySet(optWriter, optTxn, freshCore.Cache, format, freshCore.PageCount, enabled: true);
                        if (!optOutcome.Succeeded)
                        {
                            return new AsyncOpenOutcome
                            {
                                Kind = AsyncOpenOutcomeKind.FailProvider,
                                PersistSecurityInfo = persistSecurityInfo,
                                Scode = HResultFail,
                                Description = optOutcome.Refused?.Message ?? optOutcome.Refused?.NotWritten ?? optOutcome.Accepted.Detail ?? "Failed to enable CalcDbLargeFile.",
                            };
                        }
                        freshCore.SchemaPublished(optOutcome.ExtentPages, static _ => false);
                    }
                    else if (!wantLarge && currentlyLarge)
                    {
                        if (admissionDecision.State == LargeFileState.LargeActive || !exclusive || readOnly)
                        {
                            return new AsyncOpenOutcome
                            {
                                Kind = AsyncOpenOutcomeKind.FailProvider,
                                PersistSecurityInfo = persistSecurityInfo,
                                Scode = unchecked((int)0x800A0BB9),
                                Description = admissionDecision.State == LargeFileState.LargeActive
                                    ? "Cannot disable CalcDbLargeFile on a LargeActive (0x80-sealed) database until compacted <= 524,287 pages."
                                    : "Disabling CalcDbLargeFile on a LargeCapable ACCDB via Connection.Open requires exclusive read-write access (Mode=12).",
                            };
                        }
                        using var optTxn = new TransactionCoordinator(new LockerId(1))
                        {
                            Publisher = freshCore,
                            Clock = static () => TimeSpan.Zero,
                        };
                        var optWriter = new SchemaWriter(freshCore.Cache, format, freshCore.Catalog, freshCore.PageCount, decodedHeader.SortOrder);
                        SchemaOutcome optOutcome = LargeFileProperty.TrySet(optWriter, optTxn, freshCore.Cache, format, freshCore.PageCount, enabled: null);
                        if (!optOutcome.Succeeded)
                        {
                            return new AsyncOpenOutcome
                            {
                                Kind = AsyncOpenOutcomeKind.FailProvider,
                                PersistSecurityInfo = persistSecurityInfo,
                                Scode = HResultFail,
                                Description = optOutcome.Refused?.Message ?? optOutcome.Refused?.NotWritten ?? optOutcome.Accepted.Detail ?? "Failed to disable CalcDbLargeFile.",
                            };
                        }
                        freshCore.SchemaPublished(optOutcome.ExtentPages, static _ => false);
                    }
                    // Benign no-op when wantLarge == true and file is already LargeCapable/LargeActive (ADOX.Catalog.Create
                    // post-create shared Connection.Open succeeds cleanly; A-04 §3.1, §6.6 N8) or wantLarge == false on Standard.
                }

                kept = true;
            }
            finally
            {
                if (!kept)
                {
                    if (freshCore is not null)
                    {
                        freshCore.DisposeAll();
                    }
                    else
                    {
                        lockFile?.Dispose();
                        encryptedFile?.Dispose();
                        file.Dispose();
                    }
                    FileSessionPool.ReleaseCoordinatorIfEmpty(coordinator);
                    DisposeValues(initValues);
                }
            }
            SharedComSession shared = AdoFilePool.Register(full, freshCore);

            int engineType = profile.IsAce ? 6 : 5;
            int? lockingMode;
            if (!profile.IsAce)
            {
                if (lockingModeExplicit)
                {
                    int explicitLocking = ReadInt32(initValues["Jet OLEDB:Database Locking Mode"], -1);
                    // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb (9e1e971ea2.a1
                    // calls a:140-145, a:169-174, b:145-148, b:174-177): Jet 4 MDB opens with default Mode and explicit
                    // Jet OLEDB:Database Locking Mode = 0 (page) or 1 (row) and reports the configured locking mode.
                    if (!defaultMode || explicitLocking is not (0 or 1))
                    {
                        AdoFilePool.CancelAcquire(shared);
                        DisposeValues(initValues);
                        return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open of an MDB with explicit Jet OLEDB:Database Locking Mode={explicitLocking} and Mode={effectiveMode} (only 0 or 1 with default Mode is recorded)") };
                    }
                    lockingMode = explicitLocking;
                }
                else
                {
                    // evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb (41c3afcc2c.a1 calls b:188-190):
                    // explicit Mode=16 (adModeShareDenyNone) on Jet 4 MDB opens cleanly alongside Mode=1, Mode=3, Mode=12, and default Mode=16.
                    if (effectiveMode != 1 && effectiveMode != 3 && effectiveMode != 12 && effectiveMode != 16)
                    {
                        AdoFilePool.CancelAcquire(shared);
                        DisposeValues(initValues);
                        return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open of an MDB with Mode={effectiveMode} and explicitLocking={lockingModeExplicit} (only Mode=1, Mode=3, Mode=12, and Mode=16 without explicit Database Locking Mode are recorded)") };
                    }
                    lockingMode = effectiveMode == 1 ? 0 : null;
                }
            }
            else if (lockingModeExplicit)
            {
                int explicitLocking = ReadInt32(initValues["Jet OLEDB:Database Locking Mode"], -1);
                if (!defaultMode || explicitLocking is not (0 or 1))
                {
                    AdoFilePool.CancelAcquire(shared);
                    DisposeValues(initValues);
                    return new AsyncOpenOutcome { Kind = AsyncOpenOutcomeKind.Refusal, Refusal = Failure.NotImplemented($"Connection.Open with explicit Jet OLEDB:Database Locking Mode={explicitLocking} and Mode={effectiveMode} (only 0 or 1 with default Mode is recorded)") };
                }
                lockingMode = explicitLocking;
            }
            else
            {
                lockingMode = effectiveMode switch
                {
                    1 => 0,
                    12 => null,
                    _ => 1,
                };
            }

            SetInitValue(initValues, "User ID", OwnedVariant.FromText("Admin"));
            SetInitValue(initValues, "Data Source", OwnedVariant.FromText(dataSource));
            SetInitValue(initValues, "Mode", OwnedVariant.FromInt32(effectiveMode));
            SetInitValue(initValues, "Jet OLEDB:Engine Type", OwnedVariant.FromInt32(engineType));
            if (lockingMode is int knownLockingMode)
            {
                SetInitValue(initValues, "Jet OLEDB:Database Locking Mode", OwnedVariant.FromInt32(knownLockingMode));
            }
            // Note: on Jet 4 MDB default open lockingMode is null, intentionally matching ACE's default row-level
            // preference when ADO opens first (joining page-level mode if DAO already holds the page-mode sentinel).
            freshCore.ConfigureDatabaseLockMode(preferRowLevel: lockingMode != 0);

            return new AsyncOpenOutcome
            {
                Kind = AsyncOpenOutcomeKind.Success,
                Shared = shared,
                FullPath = full,
                DataSource = dataSource,
                EffectiveMode = effectiveMode,
                EngineType = engineType,
                LockingMode = lockingMode,
                IsAce = profile.IsAce,
            };
        }
        catch
        {
            DisposeValues(initValues);
            throw;
        }
    }

    private CallResult Close()
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!IsOpen)
        {
            // evidence/r-dao-1-err-1/ado-connection-errors (calls 63-66): calling Close() on an already-closed
            // Connection clears Connection.Errors to 0 while failing 0x800A0E78 (open Close() preserves Errors per r-q127).
            ErrorsCollection.Clear();
            return Fail(AdoErrors.ObjectClosed);
        }
        if (CheckNotExecuting(out CallResult? execRes, propagateFailure: false))
        {
            // r-q67-ready-gate/ado-provider-async-and-errors-accdb (de045d3da9.a1 call 260): Close() while State = 5
            // refuses 0x800A0E7F without canceling or closing.
            return execRes!.Value;
        }
        // Only Close() after Cancel() is recorded in b4f49df021.a1 (call 150..153); discard any unconsumed ConnectComplete flag here.
        _pendingConnectComplete = false;
        _pendingAsyncConnectFailure = null;
        _pendingAsyncExecuteFailure = null;
        DisposeStaDispatcher();
        if (_isPersistenceOpen)
        {
            // r-str-ado-act/ado-persist #77: Close() on open MSPersist connection succeeds and resets State to 0.
            _isPersistenceOpen = false;
            _pinned = null;
            _unrecordedFailedOpenModeStringPending = false;
            ErrorsCollection.Clear();
            return CallResult.Nothing;
        }
        if (_session!.Transactions.Depth > 0)
        {
            // r-oledb-odbc/txn-held-rows #248: explicit Close while in a transaction fails 0x800A0CAE.
            ErrorsCollection.Clear();
            return Fail(AdoErrors.CannotCloseInTransaction);
        }
        CallResult closing = _session.CloseSession();
        _session = null;
        _pinned = null;
        _connectionString = null;
        _failedOpenModeRefreshPending = false;
        _unrecordedFailedOpenModeStringPending = false;
        _connectionStringFromFailedOpen = false;
        _deletedRecordCommandTables?.Clear();
        // evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-accdb (5f3e8d0bf1.a1 calls 90-95),
        // evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-mdb (4dffe1d02c.a1 calls 90-95):
        // Connection.Close() preserves Connection.Errors and immediately invalidates held open-phase Property wrappers (0x800A0D5C).
        int closedMode = _mode == 0 ? 16 : _mode;
        _properties?.MarkStale(
            () => AceProperties.CreateClosed(closedMode),
            nextNamedOnlySlots: BuildClosedNamedOnlySlots,
            invalidateWrappersImmediately: true);
        if (closing.Failure is null)
        {
            AdoEvents.Disconnect(_events, this);
        }
        return closing;
    }

    /// <summary>
    /// BeginTrans (R-ADO-1 ADO-TXN; r-str-ado-act/ado-txn, r-ado-1b/txn-nesting-three, r-oledb-odbc/txn-held-rows):
    /// returns the new 1-based nesting level (<c>VT_I4</c>); IsolationLevel 1048576 (adXactSerializable) fails 0x8004D008
    /// without opening a transaction. Depths > 3, retaining nested transactions, and Mode=1 read-only connections refuse by name.
    /// </summary>
    private CallResult BeginTrans()
    {
        if (CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!IsOpen)
        {
            return Fail(AdoErrors.ObjectClosed);
        }
        if (_isPersistenceOpen)
        {
            return NotImplemented("Connection.BeginTrans on an open MSPersist connection (not recorded)");
        }
        if (_session!.ReadOnly)
        {
            return NotImplemented("Connection.BeginTrans on a Mode=1 read-only connection (not recorded)");
        }
        if (_isolationLevel == 1048576) // adXactSerializable
        {
            MappedProviderError err = AdoSqlErrors.UnsupportedIsolationLevel();
            SetProviderError(err.ErrorEntry);
            return CallResult.Fail(err.ComFailure);
        }
        if (_isolationLevel != 4096) // adXactReadCommitted
        {
            return NotImplemented($"Connection.BeginTrans with IsolationLevel={_isolationLevel} (only 4096 and 1048576 are recorded)");
        }
        if (_attributes is not (0 or 131072 or 262144 or (131072 | 262144)))
        {
            return NotImplemented($"Connection.BeginTrans with Attributes={_attributes} (only 0, 131072, 262144, and 393216 are recorded)");
        }
        if (_attributes == (131072 | 262144) && _session.Transactions.Depth >= 1)
        {
            return NotImplemented("Connection.BeginTrans nested while Attributes=393216 (retaining is only recorded at depth 1)");
        }
        if (_attributes == 131072)
        {
            if (_session.Transactions.Depth is not (1 or 2))
            {
                return NotImplemented($"Connection.BeginTrans at depth {_session.Transactions.Depth} while Attributes=131072 (only depths 1 and 2 are recorded in r-q-cat-txn-lock/txn-support-ado-nesting #21, #24)");
            }
        }
        else if (_attributes == 262144)
        {
            if (_session.Transactions.Depth is not (3 or 4))
            {
                return NotImplemented($"Connection.BeginTrans at depth {_session.Transactions.Depth} while Attributes=262144 (only depths 3 and 4 are recorded in r-q-cat-txn-lock/txn-support-ado-nesting #29, #32)");
            }
        }
        else if (_attributes == 0 && _session.Transactions.Depth >= 3)
        {
            return NotImplemented("Connection.BeginTrans beyond nesting depth 3 with Attributes=0 (only depths 1-3 are recorded)");
        }
        if (_session.HasClonedServerKeysets())
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoKeysetCloneBeginTrans",
                "Connection.BeginTrans while a cloned server keyset Recordset is open is not recorded"));
        }
        if (_session.Transactions.BeginTrans(out MutationOpen beginOpen, out string? beginDetail) is { } mutErr)
        {
            MappedProviderError? mapped = AdoEditErrors.MapTxnError(mutErr, out Failure? unmodelled);
            if (mapped is { } pe)
            {
                SetProviderError(pe.ErrorEntry);
                return CallResult.Fail(pe.ComFailure);
            }
            return CallResult.Fail(unmodelled!);
        }
        if (beginOpen != MutationOpen.None)
        {
            return CallResult.Fail(AdoEditErrors.MapOpen(beginOpen, beginDetail));
        }
        ClearErrors();
        int depth = _session.Transactions.Depth;
        AdoEvents.BeginTransComplete(_events, depth, null, AdoEventStatus.Ok, this);
        return Int32(depth);
    }

    /// <summary>
    /// CommitTrans (R-ADO-1 ADO-TXN; r-str-ado-act/ado-txn, r-ado-1b/txn-nesting-three, r-oledb-odbc/txn-held-rows,
    /// r-q-cat-txn-lock/txn-support-ado-nesting #23): commits the innermost level; when <c>Attributes</c> is 393216 at
    /// depth 1 or 131072 at depth 2, starts a new transaction at that level immediately.
    /// </summary>
    private CallResult CommitTrans()
    {
        if (CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!IsOpen)
        {
            return Fail(AdoErrors.ObjectClosed);
        }
        if (_isPersistenceOpen)
        {
            return NotImplemented("Connection.CommitTrans on an open MSPersist connection (not recorded)");
        }
        if (_session!.ReadOnly)
        {
            return NotImplemented("Connection.CommitTrans on a Mode=1 read-only connection (not recorded)");
        }
        TransactionCoordinator tx = _session.Transactions;
        if (tx.Depth == 0)
        {
            MappedProviderError err = AdoSqlErrors.NoTransaction();
            SetProviderError(err.ErrorEntry);
            return CallResult.Fail(err.ComFailure);
        }
        if (_attributes == (131072 | 262144) && tx.Depth > 1)
        {
            return NotImplemented("Connection.CommitTrans with Attributes=393216 at nested depth > 1 (not recorded)");
        }
        if (_attributes == 131072 && tx.Depth != 2)
        {
            return NotImplemented($"Connection.CommitTrans with Attributes=131072 at depth {tx.Depth} (only depth 2 is recorded in r-q-cat-txn-lock/txn-support-ado-nesting)");
        }
        if (_attributes == 262144)
        {
            return NotImplemented("Connection.CommitTrans with Attributes=262144 (not recorded)");
        }
        ExplicitFrame committedFrame = tx.Frames[^1];
        bool hadSchemaChanges = tx.Depth == 1 && tx.HasSchemaChanges(_session.Core.Cache);
        if (tx.Depth == 1)
        {
            _session.Core.RefreshBeforeWrite(allPages: false);
        }
        ResolutionOutcome res = tx.CommitTrans(0);
        if (res.Error is { } mutErr)
        {
            MappedProviderError? mapped = AdoEditErrors.MapTxnError(mutErr, out Failure? unmodelled);
            if (mapped is { } pe)
            {
                SetProviderError(pe.ErrorEntry);
                return CallResult.Fail(pe.ComFailure);
            }
            return CallResult.Fail(unmodelled!);
        }
        if (res.Open != MutationOpen.None)
        {
            return CallResult.Fail(AdoEditErrors.MapOpen(res.Open, res.Detail));
        }
        if (hadSchemaChanges && tx.Depth == 0)
        {
            _session.ClearOverlaySchemaCache();
            _session.SqlSchemaPublished(_session.Core.Cache.KnownExtentPages);
        }
        else
        {
            if (tx.Depth == 0)
            {
                _session.ClearOverlaySchemaCache();
            }
            _session.InvalidateSql();
        }
        if (tx.Depth == 0)
        {
            _session.ReleaseAllTxnExternalPageLocks();
            _session.Core.NotifyTransactionSettled(tx.Locker);
        }
        else
        {
            _session.CommitInnerTxnExternalPageLocks(committedFrame);
        }
        _session.NotifyTransactionCommitted(tx.Depth);
        if ((_attributes & 131072) != 0)
        {
            if (tx.BeginTrans(out MutationOpen retainOpen, out string? retainDetail) is { } retainErr)
            {
                MappedProviderError? mapped = AdoEditErrors.MapTxnError(retainErr, out Failure? unmodelled);
                if (mapped is { } pe)
                {
                    SetProviderError(pe.ErrorEntry);
                    return CallResult.Fail(pe.ComFailure);
                }
                return CallResult.Fail(unmodelled!);
            }
            if (retainOpen != MutationOpen.None)
            {
                return CallResult.Fail(AdoEditErrors.MapOpen(retainOpen, retainDetail));
            }
        }
        // evidence/r-txn-1/local-dao-ado-two-rows (5b1c91d28f.a1 calls 21-31): successful CommitTrans preserves Connection.Errors.
        AdoEvents.CommitTransComplete(_events, null, AdoEventStatus.Ok, this);
        return CallResult.Nothing;
    }

    /// <summary>
    /// RollbackTrans (R-ADO-1 ADO-TXN; r-str-ado-act/ado-txn, r-ado-1b/txn-nesting-three, r-oledb-odbc/txn-held-rows):
    /// rolls back the innermost level, notifies open cursors to drop uncommitted inserts/edits at that depth, and when
    /// <c>Attributes</c> is 393216 at depth 1, starts a new transaction immediately.
    /// </summary>
    private CallResult RollbackTrans()
    {
        if (CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!IsOpen)
        {
            return Fail(AdoErrors.ObjectClosed);
        }
        if (_isPersistenceOpen)
        {
            return NotImplemented("Connection.RollbackTrans on an open MSPersist connection (not recorded)");
        }
        if (_session!.ReadOnly)
        {
            return NotImplemented("Connection.RollbackTrans on a Mode=1 read-only connection (not recorded)");
        }
        TransactionCoordinator tx = _session.Transactions;
        if (tx.Depth == 0)
        {
            MappedProviderError err = AdoSqlErrors.NoTransaction();
            SetProviderError(err.ErrorEntry);
            return CallResult.Fail(err.ComFailure);
        }
        if (_attributes == (131072 | 262144) && tx.Depth > 1)
        {
            return NotImplemented("Connection.RollbackTrans with Attributes=393216 at nested depth > 1 (not recorded)");
        }
        if (_attributes is 131072 or 262144)
        {
            return NotImplemented($"Connection.RollbackTrans with Attributes={_attributes} (not recorded)");
        }
        if (_session.HasActiveChunkState())
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoGetChunkNavigation",
                "Connection.RollbackTrans while an open Recordset has active Field.GetChunk state is not recorded"));
        }
        ExplicitFrame rolledBackFrame = tx.Frames[^1];
        bool hadSchemaChanges = tx.HasSchemaChanges(_session.Core.Cache);
        ResolutionOutcome res = tx.Rollback();
        if (res.Error is { } mutErr)
        {
            MappedProviderError? mapped = AdoEditErrors.MapTxnError(mutErr, out Failure? unmodelled);
            if (mapped is { } pe)
            {
                SetProviderError(pe.ErrorEntry);
                return CallResult.Fail(pe.ComFailure);
            }
            return CallResult.Fail(unmodelled!);
        }
        if (res.Open != MutationOpen.None)
        {
            return CallResult.Fail(AdoEditErrors.MapOpen(res.Open, res.Detail));
        }
        _session.ClearOverlaySchemaCache();
        if (hadSchemaChanges)
        {
            _session.InvalidateSql();
        }
        if (tx.Depth == 0)
        {
            _session.ReleaseAllTxnExternalPageLocks();
            _session.Core.NotifyTransactionSettled(tx.Locker);
        }
        else
        {
            _session.RollbackInnerTxnExternalPageLocks(rolledBackFrame);
        }
        _session.NotifyTransactionRolledBack(tx.Depth);
        if (_attributes == (131072 | 262144))
        {
            if (tx.BeginTrans(out MutationOpen retainOpen, out string? retainDetail) is { } retainErr)
            {
                MappedProviderError? mapped = AdoEditErrors.MapTxnError(retainErr, out Failure? unmodelled);
                if (mapped is { } pe)
                {
                    SetProviderError(pe.ErrorEntry);
                    return CallResult.Fail(pe.ComFailure);
                }
                return CallResult.Fail(unmodelled!);
            }
            if (retainOpen != MutationOpen.None)
            {
                return CallResult.Fail(AdoEditErrors.MapOpen(retainOpen, retainDetail));
            }
        }
        // r-q2-cursor-dao/errnest-ado-connection-event-error #38-49: successful RollbackTrans preserves Connection.Errors.
        AdoEvents.RollbackTransComplete(_events, null, AdoEventStatus.Ok, this);
        return CallResult.Nothing;
    }

    /// <summary>
    /// OpenSchema(Schema, Restrictions, SchemaID) (W-09; R-ADO-1 ADO-SCHEMA, R-OLEDB-1 OLE-BUFFER;
    /// evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-accdb, evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-mdb,
    /// r-q-ado-misc/schema-ids-no-restrictions, r-oledb-odbc/schema-tables, r-oledb-odbc/schema-columns,
    /// r-oledb-odbc/schema-keys-indexes, r-oledb-odbc/schema-others):
    /// 0x800A0E78 when closed; 0x800A0BB9 when Schema is outside SchemaEnum (e.g. 9999);
    /// 0x800A0CB3 for ACE-unsupported SchemaEnum values or scalar/byte-array Restrictions;
    /// builds exact schema rowsets for adSchemaTables(20), adSchemaColumns(4), adSchemaIndexes(12),
    /// adSchemaPrimaryKeys(28), and adSchemaForeignKeys(27). VT_ARRAY|VT_VARIANT Restrictions refuse by name.
    /// </summary>
    private CallResult OpenSchema(ReadOnlySpan<nint> args)
    {
        if (CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!IsOpen)
        {
            return Fail(AdoErrors.ObjectClosed);
        }
        if (_isPersistenceOpen || _session is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoMsPersistOpenSchema",
                "Connection.OpenSchema on an MSPersist Connection is not recorded"));
        }

        int? schemaId = args.Length > 0 && args[0] != 0 ? AdoArgs.Int32(args[0]) : null;
        if (schemaId is null || !AdoTypes.SchemaEnumDecl.Constants.Any(c => c.Value == schemaId.Value))
        {
            // 86a16034a8.a1 seq 2440-2443: OpenSchema(9999, ...) clears Connection.Errors and fails 0x800A0BB9.
            ClearErrors();
            return Fail(AdoErrors.ArgumentsWrongType);
        }

        SchemaRestrictionValue[]? restrictions = null;
        if (args.Length > 1 && args[1] != 0)
        {
            NativeVariant rDeref = ByRefValues.Dereference(Args.Cell(args[1]));
            if (!TypedCall.IsMissing(&rDeref))
            {
                VarType rVt = rDeref.Type;
                if (rVt == (VarType.Array | VarType.Variant))
                {
                    if (AdoSchema.IsAceUnsupportedSchema(schemaId.Value))
                    {
                        ClearErrors();
                        return Fail(AdoErrors.OperationNotSupported);
                    }
                    if (!AdoSchema.TryParseRestrictions(schemaId.Value, rDeref.Pointer, out restrictions, out bool unsupportedRestriction, out Failure? restrictionRefusal))
                    {
                        if (unsupportedRestriction)
                        {
                            // 86a16034a8.a1 seq 2412-2429: too-many or wrong-type restriction elements clear Connection.Errors and fail 0x800A0CB3.
                            ClearErrors();
                            return Fail(AdoErrors.OperationNotSupported);
                        }
                        return CallResult.Fail(restrictionRefusal!);
                    }
                }
                else if (rVt is not (VarType.Empty or VarType.Null))
                {
                    // r-q54-excl-ddl-ix-cmd/ado-openschema-accdb #112, #120, #128; r-q54-excl-ddl-ix-cmd/ado-openschema-mdb #112, #120, #128;
                    // r-oledb-odbc/schema-others #251, #258, #265: scalar (BSTR/I4) or byte-array Restrictions fail 0x800A0CB3.
                    ClearErrors();
                    return Fail(AdoErrors.OperationNotSupported);
                }
            }
        }

        if (args.Length > 2 && args[2] != 0)
        {
            NativeVariant sDeref = ByRefValues.Dereference(Args.Cell(args[2]));
            if (!TypedCall.IsMissing(&sDeref) && sDeref.Type != VarType.Empty)
            {
                // evidence/r-oledb-odbc/schema-others (#220): adSchemaProviderSpecific (-1) with zero-GUID SchemaID fails 0x800A0CB3.
                if (schemaId.Value == -1
                    && sDeref.Type == VarType.Bstr
                    && Bstrs.Chars(sDeref.Pointer).Equals("{00000000-0000-0000-0000-000000000000}".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    ClearErrors();
                    return Fail(AdoErrors.OperationNotSupported);
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaId",
                    "Connection.OpenSchema with a SchemaID argument is not recorded"));
            }
        }

        if (schemaId.Value == -1)
        {
            // r-oledb-odbc/schema-others #217: adSchemaProviderSpecific (-1) with omitted SchemaID fails 0x800A0BB9.
            ClearErrors();
            return Fail(AdoErrors.ArgumentsWrongType);
        }

        if (AdoSchema.IsAceUnsupportedSchema(schemaId.Value))
        {
            ClearErrors();
            return Fail(AdoErrors.OperationNotSupported);
        }

        _session.RefreshIfExternalOsWrite();
        _session.Core.RefreshConflictInvalidatedPages();
        MemoryRowSource? rows = AdoSchema.TryBuild(_session, schemaId.Value, out Failure? refusal, restrictions);
        if (rows is null)
        {
            return CallResult.Fail(refusal!);
        }

        // 86a16034a8.a1 seq 244..2343: succeeding OpenSchema preserves prior Connection.Errors entries (e.g. 3211).
        bool exactRecordCount = schemaId.Value is AdoSchema.AdSchemaDBInfoKeywords or AdoSchema.AdSchemaDBInfoLiterals;
        RecordsetObject rs = RecordsetObject.CreateOpenForSchema(this, rows, exactRecordCount);
        CallResult result = Object(rs);
        rs.Release();
        return result;
    }

    /// <summary>
    /// Execute(CommandText, RecordsAffected, Options) (W-09/native-read-query):
    /// 0x800A0E78 while closed; while open, routes row-returning queries, saved queries, action DML and DDL through
    /// <see cref="CalcDb.Sql"/> and <see cref="CalcDb.Isam"/>, writes <c>RecordsAffected</c> ByRef on success only,
    /// and honours <c>adExecuteNoRecords</c>.
    /// </summary>
    private CallResult Execute(ReadOnlySpan<nint> args)
    {
        if (CheckNotConnecting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!IsOpen)
        {
            int? closedOpt = args[2] == 0 ? -1 : AdoArgs.Int32(args[2]);
            if (closedOpt is -1 or 1 or 129)
            {
                // evidence/r-oledb-odbc/prop-modes (#112-114, #250-252, #296-298, #342-344),
                // evidence/r-oledb-odbc/error-ado-origin (#16-18): closed Connection.Execute clears Connection.Errors before 0x800A0E78.
                ClearErrors();
                return Fail(AdoErrors.ObjectClosed);
            }
            return NotImplemented("Connection.Execute on a closed Connection with these Options (not asked)");
        }

        string? commandText = args[0] == 0 ? null : Args.Text(args[0]);
        if (commandText is null)
        {
            return NotImplemented("Connection.Execute with a null or non-text CommandText");
        }
        if (_isPersistenceOpen)
        {
            // r-str-ado-act/ado-persist #70-84: cm.Execute(filePath) loads a persisted Recordset file;
            // missing file fails 0x80030002 and populates Connection.Errors with NativeError 130.
            if (args[1] != 0 && !TypedCall.IsMissing(Args.Cell(args[1])) && Args.TypeOf(args[1]) != VarType.Empty)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoMsPersistExecuteRecordsAffected",
                    "Connection.Execute on MSPersist with a RecordsAffected argument is not recorded"));
            }
            int pOpt = args[2] == 0 ? AdoSqlText.AdCmdUnspecified : (AdoArgs.Int32(args[2]) ?? int.MinValue);
            if (pOpt is not (AdoSqlText.AdCmdUnspecified or AdoSqlText.AdCmdFile))
            {
                return NotImplemented($"Connection.Execute on MSPersist with Options={pOpt} (not recorded)");
            }
            if (!AdoPersistence.TryLoadFile(commandText, out PersistedRecordsetData? data, out Failure? persistFail))
            {
                if (persistFail!.Scode == HResultFileNotFound)
                {
                    SetProviderError(new AdoErrorEntry(
                        HResultFileNotFound,
                        PersistenceProviderSource,
                        persistFail.Description ?? "",
                        "",
                        0,
                        "",
                        130));
                }
                return CallResult.Fail(persistFail);
            }
            using (data!)
            {
                ClearErrors();
                return RecordsetObject.CreateOpenFromPersisted(data!, activeConnection: null, requestedLockType: 4);
            }
        }
        return ExecuteCommandText(commandText, AdoSqlText.AdCmdUnspecified, args[1], args[2], "Connection.Execute");
    }

    /// <summary>
    /// Shared SQL / saved-query / table execution path for <c>Connection.Execute</c> and non-parameterized
    /// <c>Command.Execute</c> (r-ado-1b/rs-source-kinds, r-q-ado-misc/results-timeout-values).
    /// </summary>
    internal CallResult ExecuteCommandText(
        string commandText,
        int defaultCommandType,
        nint recordsAffectedArg,
        nint optionsArg,
        string callerName,
        CommandObject? explicitCommand = null,
        IReadOnlyList<AdoCommandParam>? commandParameters = null,
        bool parametersFromAppendedCollection = false)
    {
        if (_session is not { } session)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoMsPersistExecuteCommandText",
                $"{callerName} without an open ACE session is not recorded"));
        }
        if (string.IsNullOrWhiteSpace(commandText))
        {
            MappedProviderError emptyErr = AdoSqlErrors.CommandTextNotSet();
            SetProviderError(emptyErr.ErrorEntry);
            return CallResult.Fail(emptyErr.ComFailure);
        }

        int options = AdoSqlText.AdCmdUnspecified;
        if (optionsArg != 0)
        {
            if (AdoArgs.Int32(optionsArg) is not int parsedOpt)
            {
                return NotImplemented($"{callerName} with non-numeric Options");
            }
            options = parsedOpt;
        }
        if (explicitCommand is not null && options == 12345)
        {
            // r-ado-1b/cmd-execute-args #96: invalid Options=12345 on Command.Execute fails 0x800A0BB9 (ADODB.Command).
            return explicitCommand.Fail(AdoErrors.ArgumentsWrongType);
        }
        if (explicitCommand is null && options == 123456)
        {
            // evidence/r-oledb-odbc/error-ado-origin (#37-39): invalid Options=123456 on Connection.Execute fails 0x800A0BB9 (ADODB.Connection) and clears Connection.Errors.
            ClearErrors();
            return Fail(AdoErrors.ArgumentsWrongType);
        }
        if (_asyncExecute is { } activeExec)
        {
            if (!activeExec.TryPoll(out bool stillExecuting, out Failure? prevFail))
            {
                if (stillExecuting)
                {
                    return NotImplemented($"{callerName} while another asynchronous Execute is still running");
                }
                _asyncExecute = null;
                return CallResult.Fail(prevFail!);
            }
            _asyncExecute = null;
        }
        if (HasExecutingAsyncRecordsets(out Failure? rsFail))
        {
            return Fail(AdoErrors.CannotPerformWhileExecuting);
        }
        if (rsFail is not null)
        {
            return CallResult.Fail(rsFail);
        }
        bool isConnectionExecute = string.Equals(callerName, "Connection.Execute", StringComparison.Ordinal);
        if (!AdoSqlText.TryDecodeOptions(options, callerName, allowNoRecords: true, out int cmdType, out bool noRecords, out bool isAsyncExecute, out _, out Failure? optRefusal, allowAsyncExecute: isConnectionExecute, allowAsyncFetch: isConnectionExecute))
        {
            return CallResult.Fail(optRefusal!);
        }
        if (cmdType == AdoSqlText.AdCmdUnspecified && defaultCommandType != AdoSqlText.AdCmdUnspecified)
        {
            cmdType = defaultCommandType;
        }
        if (!isAsyncExecute)
        {
            explicitCommand?.OnCommandExecuted();
        }
        session.Core.RefreshConflictInvalidatedPages();

        void EmitWillExec() => AdoEvents.WillExecute(_events, commandText, -1, -1, options, explicitCommand, null, this);

        string effectiveText = cmdType switch
        {
            AdoSqlText.AdCmdTable => "select * from " + commandText,
            AdoSqlText.AdCmdStoredProc => "exec " + commandText,
            _ => commandText,
        };

        if (explicitCommand is { HasModifiedRowsetProperties: true })
        {
            string modProbeText = AdoSqlText.RewriteQuestionMarkParameters(effectiveText, out _);
            if (noRecords
                || isAsyncExecute
                || cmdType != AdoSqlText.AdCmdText
                || explicitCommand.PreparedValue
                || session.Profile.Format == FileFormat.Jet4
                || commandParameters is { Count: > 0 }
                || AdoSqlText.TryParseExec(effectiveText, out _)
                || AdoSqlText.IsSelectIdentity(effectiveText)
                || !AdoSqlText.IsSelect(modProbeText))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoCommandPropertyExecuteRoute",
                    $"Command.Execute with modified Command.Properties is recorded only for non-parameterized, non-prepared adCmdText SELECT on ACCDB (noRecords={noRecords}, cmdType={cmdType}, isMdb={session.Profile.Format == FileFormat.Jet4})"));
            }
            if (!explicitCommand.TryResolveExecuteRowsetCursor(CursorLocationValue, session.EffectiveMode, out _, out Failure? modPropRefusal))
            {
                return CallResult.Fail(modPropRefusal!);
            }
        }

        // Stored procedure / EXEC <query> [arg1, arg2, ...] dispatch.
        if ((cmdType == AdoSqlText.AdCmdStoredProc && AdoSqlText.TryParseExec(effectiveText, out string procArg))
            || (cmdType is AdoSqlText.AdCmdText or AdoSqlText.AdCmdUnknown or AdoSqlText.AdCmdUnspecified
                && AdoSqlText.TryParseExec(effectiveText, out procArg)))
        {
            // evidence/r-ado-1b/rs-source-kinds call 190: adCmdStoredProc expects a simple query name and returns
            // ACE 3732 ("Expected query name after EXECUTE.") for non-identifier text.
            string queryName;
            List<AdoCommandParam>? execLiteralArgs = null;
            string? unmodelledExecArg = null;
            bool parsed = cmdType == AdoSqlText.AdCmdStoredProc
                ? AdoSqlText.IsSimpleQueryName(procArg, out queryName)
                : AdoSqlText.TryParseExecCall(procArg, out queryName, out execLiteralArgs, out unmodelledExecArg);
            if (!parsed)
            {
                EmitWillExec();
                MappedProviderError err = AdoSqlErrors.ExpectedQueryNameAfterExecute();
                SetProviderError(err.ErrorEntry);
                EmitFailedExecuteComplete(noRecords, explicitCommand);
                return CallResult.Fail(err.ComFailure);
            }
            if (unmodelledExecArg is not null)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoExecArguments", unmodelledExecArg));
            }
            if (execLiteralArgs is not null && (explicitCommand is not null || commandParameters is { Count: > 0 }))
            {
                AdoSqlText.DisposeParams(execLiteralArgs);
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoExecArguments", "EXEC with inline literal arguments via Command.Execute or alongside Command.Parameters is not recorded (r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-accdb, ddl-proc-create-exec-drop-mdb record Connection.Execute only)"));
            }
            try
            {
                IReadOnlyList<AdoCommandParam>? effectiveParams = commandParameters ?? execLiteralArgs;
                if (session.Queries is null)
                {
                    return NotImplemented($"{callerName} of a saved query when MSysQueries cannot be read");
                }
                if (session.FindSavedQuery(queryName) is not { } saved)
                {
                    EmitWillExec();
                    MappedProviderError err = AdoSqlErrors.TableOrQueryNotFound(queryName);
                    SetProviderError(err.ErrorEntry);
                    EmitFailedExecuteComplete(noRecords, explicitCommand);
                    return CallResult.Fail(err.ComFailure);
                }
                if (saved.Family is not (QueryFamily.Select or QueryFamily.Union))
                {
                    if (isAsyncExecute)
                    {
                        return NotImplemented($"{callerName} with adAsyncExecute on action query '{queryName}' (not recorded)");
                    }
                    return ExecuteSavedAction(session, saved, cmdType, noRecords, options == AdoSqlText.AdCmdUnspecified, recordsAffectedArg, explicitCommand, effectiveParams, parametersFromAppendedCollection, EmitWillExec);
                }
                EmitWillExec();
                return isAsyncExecute
                    ? ExecuteRowReturningAsync(session, commandText, effectiveText, cmdType, recordsAffectedArg)
                    : ExecuteRowReturning(session, callerName, commandText, effectiveText, cmdType, noRecords, recordsAffectedArg, explicitCommand, effectiveParams);
            }
            finally
            {
                AdoSqlText.DisposeParams(execLiteralArgs);
            }
        }

        string parseProbeText = AdoSqlText.RewriteQuestionMarkParameters(effectiveText, out _);

        // TableDirect, adCmdTable, SELECT @@IDENTITY, or SELECT SQL -> row-returning.
        if (cmdType is AdoSqlText.AdCmdTableDirect or AdoSqlText.AdCmdTable
            || AdoSqlText.IsSelectIdentity(effectiveText)
            || AdoSqlText.IsSelect(parseProbeText))
        {
            EmitWillExec();
            return isAsyncExecute
                ? ExecuteRowReturningAsync(session, commandText, effectiveText, cmdType, recordsAffectedArg)
                : ExecuteRowReturning(session, callerName, commandText, effectiveText, cmdType, noRecords, recordsAffectedArg, explicitCommand, commandParameters);
        }

        // adCmdUnknown / adCmdUnspecified: bare local table or saved query name.
        if (cmdType is AdoSqlText.AdCmdUnknown or AdoSqlText.AdCmdUnspecified)
        {
            session.Sql.ClearLastLinkedError();
            if (session.Sql.Table(effectiveText) is not null)
            {
                EmitWillExec();
                return isAsyncExecute
                    ? ExecuteRowReturningAsync(session, commandText, effectiveText, cmdType, recordsAffectedArg)
                    : ExecuteRowReturning(session, callerName, commandText, effectiveText, cmdType, noRecords, recordsAffectedArg, explicitCommand, commandParameters);
            }
            if (session.Sql.LastLinkedError is not null
                && session.TryLinkedTargetRefusal(SqlFailure.Ace(SqlPhase.Bind, 3078, SqlMessages.NoInputTable(effectiveText)), out Failure? bareLinkedRefusal))
            {
                return CallResult.Fail(bareLinkedRefusal!);
            }
            if (session.FindSavedQuery(effectiveText) is { } saved)
            {
                if (saved.Family is not (QueryFamily.Select or QueryFamily.Union))
                {
                    if (isAsyncExecute)
                    {
                        return NotImplemented($"{callerName} with adAsyncExecute on action query '{saved.Name}' (not recorded)");
                    }
                    return ExecuteSavedAction(session, saved, cmdType, noRecords, options == AdoSqlText.AdCmdUnspecified, recordsAffectedArg, explicitCommand, commandParameters, parametersFromAppendedCollection, EmitWillExec);
                }
                EmitWillExec();
                return isAsyncExecute
                    ? ExecuteRowReturningAsync(session, commandText, effectiveText, cmdType, recordsAffectedArg)
                    : ExecuteRowReturning(session, callerName, commandText, effectiveText, cmdType, noRecords, recordsAffectedArg, explicitCommand, commandParameters);
            }
        }

        // Ad-hoc action DML or DDL; non-SQL garbage fails 3129 (r-str-ado-act/ado-execute-results #35, ado-cmd-exec-noparam-* #174).
        if (!DdlParser.IsDdlLeadingKeyword(effectiveText) && !ActionParser.IsAction(parseProbeText))
        {
            if (isAsyncExecute)
            {
                return NotImplemented($"{callerName} with adAsyncExecute on invalid SQL (not recorded)");
            }
            EmitWillExec();
            MappedProviderError err = AdoSqlErrors.InvalidSqlStatement();
            SetProviderError(err.ErrorEntry);
            EmitFailedExecuteComplete(noRecords, explicitCommand);
            return CallResult.Fail(err.ComFailure);
        }

        if (isAsyncExecute)
        {
            if (isConnectionExecute && noRecords && !DdlParser.IsDdlLeadingKeyword(effectiveText))
            {
                return ExecuteActionAsync(session, effectiveText, recordsAffectedArg, EmitWillExec);
            }
            return NotImplemented($"{callerName} with adAsyncExecute on action/DDL SQL (not recorded)");
        }

        if (!isConnectionExecute && DdlParser.IsDdlLeadingKeyword(effectiveText))
        {
            return NotImplemented("Command.Execute with DDL statement (not recorded)");
        }

        EmitWillExec();
        return ExecuteAction(
            session,
            effectiveText,
            allowAdoConnectionExecute: isConnectionExecute,
            noRecords,
            recordsAffectedArg,
            explicitCommand,
            commandParameters);
    }

    private void EmitFailedExecuteComplete(bool noRecords, CommandObject? explicitCommand)
    {
        if (!_events.HasSinks)
        {
            return;
        }
        RecordsetObject? failedRs = noRecords ? null : RecordsetObject.CreateClosedForExecute(this);
        try
        {
            EmitExecuteComplete(
                0,
                ErrorsCollection.FirstErrorObject,
                AdoEventStatus.ErrorsOccurred,
                explicitCommand,
                failedRs);
        }
        finally
        {
            failedRs?.Release();
        }
    }

    private CallResult ExecuteRowReturning(
        AdoOpenSession session,
        string callerName,
        string originalText,
        string effectiveText,
        int cmdType,
        bool noRecords,
        nint recordsAffectedArg,
        CommandObject? explicitCommand,
        IReadOnlyList<AdoCommandParam>? commandParameters = null)
    {
        int loc = CursorLocationValue;
        bool isClient = loc == 3;
        int requestedCursorType = isClient ? 3 : 0;
        if (explicitCommand is not null)
        {
            if (explicitCommand.HasModifiedRowsetProperties
                && (noRecords || cmdType != AdoSqlText.AdCmdText || session.Profile.Format == FileFormat.Jet4))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoCommandPropertyExecuteRoute",
                    $"Command.Execute with modified Command.Properties (noRecords={noRecords}, cmdType={cmdType}, isMdb={session.Profile.Format == FileFormat.Jet4}) is not recorded"));
            }
            if (!explicitCommand.TryResolveExecuteRowsetCursor(loc, session.EffectiveMode, out requestedCursorType, out Failure? cmdPropRefusal))
            {
                return CallResult.Fail(cmdPropRefusal!);
            }
        }
        AdoSelectRoute route = string.Equals(callerName, "Connection.Execute", StringComparison.Ordinal)
            ? AdoSelectRoute.ConnectionExecuteSql
            : AdoSelectRoute.CommandExecuteSql;
        var selectContext = new AdoSelectContext(
            session.Profile.Format == FileFormat.Jet4,
            route,
            loc,
            requestedCursorType,
            1,
            IsAdCmdText: cmdType == AdoSqlText.AdCmdText,
            NoRecords: noRecords);

        IAdoRowSource? rowSource = RecordsetObject.OpenRowSource(
            session,
            originalText,
            effectiveText,
            cmdType,
            selectContext,
            out MappedProviderError? providerError,
            out Failure? refusal,
            out _,
            preferKeyset: !isClient && requestedCursorType == 1,
            commandParameters: commandParameters,
            commandPrepared: explicitCommand?.PreparedValue ?? false);

        if (rowSource is null)
        {
            if (providerError is { } err)
            {
                SetProviderError(err.ErrorEntry);
                EmitFailedExecuteComplete(noRecords, explicitCommand);
                return CallResult.Fail(err.ComFailure);
            }
            return CallResult.Fail(refusal!);
        }

        if (explicitCommand is { HasModifiedRowsetProperties: true }
            && ((requestedCursorType == 1 && rowSource is not KeysetRowSource)
                || rowSource is KeysetRowSource { IsSavedQuery: true }
                || rowSource is SelectRowSource { Shape: not AdoSelectShape.PlainSingleTable }))
        {
            rowSource.Dispose();
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoCommandPropertyExecuteCursor",
                "Command.Execute with modified Command.Properties on a non-keysettable or non-plain-single-table SELECT is not recorded"));
        }

        if (route == AdoSelectRoute.ConnectionExecuteSql
            && _deletedRecordCommandTables is { Count: > 0 }
            && TargetsDeletedCommandTable(effectiveText, cmdType))
        {
            // r-ado-1b/batch-conflict-delete #74, r-fix-wire-ado/batch-conflict-delete-readback #74:
            // after client-batch UpdateBatch/Resync on this Connection hits RecordIsDeletedOnCommand on a table,
            // Connection.Execute against that table fails with RecordIsDeletedOnCommand while a fresh Connection succeeds.
            rowSource.Dispose();
            MappedProviderError deletedErr = AdoSqlErrors.RecordIsDeletedOnCommand();
            SetProviderError(deletedErr.ErrorEntry);
            EmitFailedExecuteComplete(noRecords, explicitCommand);
            return CallResult.Fail(deletedErr.ComFailure);
        }

        if (WriteRecordsAffected(recordsAffectedArg, 0) is { } byRefFail)
        {
            rowSource.Dispose();
            return CallResult.Fail(byRefFail);
        }

        ClearErrors();
        if (noRecords)
        {
            rowSource.Dispose();
            EmitExecuteComplete(0, null, AdoEventStatus.Ok, explicitCommand, null);
            return Results.NullObject;
        }

        RecordsetObject? rs = RecordsetObject.CreateOpenForExecute(this, effectiveText, rowSource, selectContext, out Failure? createRefusal);
        if (rs is null)
        {
            return CallResult.Fail(createRefusal!);
        }
        EmitExecuteComplete(0, null, AdoEventStatus.Ok, explicitCommand, rs);
        CallResult result = Object(rs);
        rs.Release();
        return result;
    }

    private CallResult ExecuteRowReturningAsync(
        AdoOpenSession session,
        string originalText,
        string effectiveText,
        int cmdType,
        nint recordsAffectedArg)
    {
        int loc = CursorLocationValue;
        bool isClient = loc == 3;
        var selectContext = new AdoSelectContext(
            session.Profile.Format == FileFormat.Jet4,
            AdoSelectRoute.ConnectionExecuteSql,
            loc,
            isClient ? 3 : 0,
            1);

        if (_deletedRecordCommandTables is { Count: > 0 } && TargetsDeletedCommandTable(effectiveText, cmdType))
        {
            MappedProviderError deletedErr = AdoSqlErrors.RecordIsDeletedOnCommand();
            SetProviderError(deletedErr.ErrorEntry);
            EmitFailedExecuteComplete(noRecords: false, explicitCommand: null);
            return CallResult.Fail(deletedErr.ComFailure);
        }

        if (WriteRecordsAffected(recordsAffectedArg, 0) is { } byRefFail)
        {
            return CallResult.Fail(byRefFail);
        }

        AdoFieldDescriptor[] fallbackColumns = [];
        if (AdoSqlText.IsSelect(effectiveText) && !AdoSqlText.IsSelectIdentity(effectiveText))
        {
            SelectRowSource.TryPrepareColumns(session, effectiveText, out fallbackColumns);
        }

        ClearErrors();
        _pendingAsyncExecuteFailure = null;
        StaEventDispatcher? staDispatcher = EnsureStaDispatcher();
        var cts = new CancellationTokenSource();
        var op = new RecordsetObject.AsyncExecuteOperation(this, session, selectContext, fallbackColumns, cts);
        RecordsetObject rs = RecordsetObject.CreatePendingForAsyncExecute(this, effectiveText, op);
        _asyncExecute = op;
        op.Task = Task.Run(() =>
        {
            AdoAsyncTestHooks.WaitIfPaused(cts.Token);
            IAdoRowSource? rowSource = RecordsetObject.OpenRowSource(
                session,
                originalText,
                effectiveText,
                cmdType,
                selectContext,
                out MappedProviderError? providerError,
                out Failure? refusal,
                out _,
                cancellationToken: cts.Token);
            return new RecordsetObject.AsyncExecuteOutcome(rowSource, providerError, refusal, cts.IsCancellationRequested);
        });
        if (staDispatcher is not null)
        {
            _ = op.Task.ContinueWith(
                _ =>
                {
                    if (!staDispatcher.IsDisposed && !op.IsCanceled)
                    {
                        staDispatcher.Post(() => rs.OnStaAsyncExecuteCompleted(op));
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        CallResult result = Object(rs);
        rs.Release();
        return result;
    }

    internal void MarkDeletedRecordCommandTable(string? tableName)
    {
        if (!string.IsNullOrWhiteSpace(tableName))
        {
            _deletedRecordCommandTables ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _deletedRecordCommandTables.Add(tableName);
        }
    }

    private bool TargetsDeletedCommandTable(string effectiveText, int cmdType)
    {
        if (_deletedRecordCommandTables is not { Count: > 0 } marked)
        {
            return false;
        }
        // AdCmdTable already rewrote effectiveText to "select * from " + commandText; wrap bare table names
        // (AdCmdTableDirect or non-SELECT AdCmdUnknown/AdCmdUnspecified) so both "W" and "[W]" parse cleanly.
        string probe = AdoSqlText.RewriteQuestionMarkParameters(effectiveText, out _);
        if (cmdType == AdoSqlText.AdCmdTableDirect
            || (cmdType is AdoSqlText.AdCmdUnknown or AdoSqlText.AdCmdUnspecified && !AdoSqlText.IsSelect(probe)))
        {
            probe = "select * from " + effectiveText;
        }
        using SelectSyntax? syntax = SqlParser.Parse(probe, out _);
        return syntax is not null && SelectTargetsAny(syntax, marked);
    }

    private static bool SelectTargetsAny(SelectSyntax syntax, HashSet<string> tables)
    {
        foreach (SourceSyntax src in syntax.From)
        {
            if (SourceTargetsAny(src, tables))
            {
                return true;
            }
        }
        foreach (UnionArm arm in syntax.Unions)
        {
            if (SelectTargetsAny(arm.Select, tables))
            {
                return true;
            }
        }
        return false;
    }

    private static bool SourceTargetsAny(SourceSyntax source, HashSet<string> tables) => source switch
    {
        NamedSource ns => tables.Contains(ns.Name),
        JoinSource js => SourceTargetsAny(js.Left, tables) || SourceTargetsAny(js.Right, tables),
        SubquerySource sq => SelectTargetsAny(sq.Query, tables),
        _ => false,
    };

    /// <summary>
    /// Saved action query dispatch: when invoked via <c>Command.Execute</c> with too few parameters, reports ACE 3061
    /// (r-oledb-odbc/param-edge #123: <c>QAction</c> -> "Too few parameters. Expected 2."); otherwise refuses before
    /// <see cref="ActionExecutor.Execute"/> runs so nothing is written.
    /// </summary>
    private CallResult ExecuteSavedAction(
        AdoOpenSession session,
        SavedQuery query,
        int cmdType,
        bool noRecords,
        bool optionsOmitted,
        nint recordsAffectedArg,
        CommandObject? explicitCommand,
        IReadOnlyList<AdoCommandParam>? commandParameters,
        bool parametersFromAppendedCollection,
        Action emitWillExec)
    {
        if (query.Family is not { } family || family == QueryFamily.PassThrough)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.ExecutePassThrough",
                $"Connection.Execute of the {query.Family?.ToString() ?? "unclassified"} query '{query.Name}'"));
        }
        bool isConnectionExecUpdate = explicitCommand is null
            && noRecords
            && family == QueryFamily.Update
            && commandParameters is { Count: > 0 };
        // BUG-SMP-063; evidence/r-q84-ready-gate/ado-command-storedproc-action-and-appendchunk-accdb (498e6ea9ae.a1
        // calls 35-48 qUpdateScore, 49-65 qInsertDoc, 70-80 qDeleteDoc): ACCDB ADODB.Command with CommandType=4
        // (adCmdStoredProc), manually appended Parameters, and adExecuteNoRecords (128) executes parameterized
        // saved UPDATE/APPEND/DELETE queries, writes ByRef RecordsAffected, and returns null IDispatch.
        bool isAccdbCommandStoredProcNoRecordsAction = explicitCommand is not null
            && session.Profile.Format != FileFormat.Jet4
            && cmdType == AdoSqlText.AdCmdStoredProc
            && noRecords
            && !explicitCommand.PreparedValue
            && parametersFromAppendedCollection
            && family is QueryFamily.Update or QueryFamily.Append or QueryFamily.Delete
            && commandParameters is { Count: > 0 };
        // evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb (46c36f97ba.a1
        // calls 141-150 ACCDB, calls 309-318 Jet 4 MDB): read-write server-cursor ADODB.Command with
        // CommandType=4 (adCmdStoredProc), manually appended Parameters, and omitted Options (optionsOmitted=true,
        // noRecords=false) executes parameterized saved UPDATE queries on both ACCDB and Jet 4 MDB, writes
        // ByRef RecordsAffected, and returns a closed _Recordset. Unrecorded explicit Options (0, 4),
        // CommandType!=adCmdStoredProc, read-only Mode=1, and adUseClient (3) neighbours remain refused.
        bool isCommandStoredProcUpdateWithClosedRs = explicitCommand is not null
            && !session.ReadOnly
            && CursorLocationValue == 2
            && explicitCommand.CommandTypeValue == AdoSqlText.AdCmdStoredProc
            && cmdType == AdoSqlText.AdCmdStoredProc
            && optionsOmitted
            && !noRecords
            && !explicitCommand.PreparedValue
            && parametersFromAppendedCollection
            && family == QueryFamily.Update
            && commandParameters is { Count: > 0 };
        bool isCommandStoredProcAction = isAccdbCommandStoredProcNoRecordsAction || isCommandStoredProcUpdateWithClosedRs;

        if (explicitCommand is not null && !isCommandStoredProcAction && family is QueryFamily.Update or QueryFamily.Append or QueryFamily.Delete)
        {
            RenderedSql rendered = QuerySql.Render(query);
            if (rendered.Text is { } sql)
            {
                session.Sql.ClearLastLinkedError();
                using BoundAction? plan = BoundAction.Prepare(sql, session.Sql, out _);
                if (plan is not null && plan.Parameters.Count > (commandParameters?.Count ?? 0))
                {
                    emitWillExec();
                    MappedProviderError err = AdoSqlErrors.TooFewSavedParameters(plan.Parameters.Count);
                    SetProviderError(err.ErrorEntry);
                    EmitFailedExecuteComplete(noRecords, explicitCommand);
                    return CallResult.Fail(err.ComFailure);
                }
                // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb
                // (1f936240d0.a1 calls 238-240 ACCDB, 512-514 Jet 4 MDB): Command.Execute with CommandType=4
                // (adCmdStoredProc) on a non-parameterized saved Append query over a Mode=adModeRead (1) Connection
                // fails 0x80004005 ("Operation must use an updateable query.", helpContext 5003073, IID_ICommand).
                if (session.ReadOnly
                    && cmdType == AdoSqlText.AdCmdStoredProc
                    && !noRecords
                    && !explicitCommand.PreparedValue
                    && family == QueryFamily.Append
                    && (commandParameters is null || commandParameters.Count == 0)
                    && plan is { Parameters.Count: 0 })
                {
                    emitWillExec();
                    MappedProviderError err = AdoSqlErrors.ReadOnlyAction();
                    SetProviderError(err.ErrorEntry);
                    EmitFailedExecuteComplete(noRecords, explicitCommand);
                    return CallResult.Fail(err.ComFailure);
                }
            }
        }
        if (isConnectionExecUpdate || isCommandStoredProcAction)
        {
            // r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-accdb, ddl-proc-create-exec-drop-mdb (Connection.Execute EXEC UPDATE),
            // evidence/r-q84-ready-gate/ado-command-storedproc-action-and-appendchunk-accdb (ACCDB Command adCmdStoredProc, adExecuteNoRecords),
            // and evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb (ACCDB/MDB Command adCmdStoredProc UPDATE).
            RenderedSql rendered = QuerySql.Render(query);
            if (rendered.Text is not { } sql)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoSavedActionQuery", $"{(explicitCommand is not null ? "Command.Execute" : "Connection.Execute")} of saved {family} query '{query.Name}': {rendered.NotModelled}"));
            }
            session.Sql.ClearLastLinkedError();
            using BoundAction? plan = BoundAction.Prepare(sql, session.Sql, out SqlFailure? prepFail);
            if (plan is null)
            {
                if (session.TryLinkedTargetRefusal(prepFail!, out Failure? linkedPrepRefusal))
                {
                    return CallResult.Fail(linkedPrepRefusal!);
                }
                MappedProviderError? mapped = AdoSqlErrors.TryMap(prepFail!, isSavedQuery: true, out Failure? unmodelled, sql: sql, isConnectionExecuteAction: explicitCommand is null);
                if (mapped is null)
                {
                    return CallResult.Fail(unmodelled!);
                }
                emitWillExec();
                SetProviderError(mapped.Value.ErrorEntry);
                EmitFailedExecuteComplete(noRecords, explicitCommand);
                return CallResult.Fail(mapped.Value.ComFailure);
            }
            if (isCommandStoredProcAction && plan.Parameters.Count == 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoSavedActionQuery",
                    $"Command.Execute of non-parameterized saved {family} query '{query.Name}' has no retained ACE record"));
            }
            NativeVariant?[]? boundParams = AdoCommandParameters.BindPositional(
                session,
                plan.Parameters,
                commandParameters,
                isSavedQuery: true,
                out MappedProviderError? bindErr,
                out Failure? bindRefusal);
            if (bindErr is not null || bindRefusal is not null)
            {
                if (bindErr is { } err)
                {
                    emitWillExec();
                    SetProviderError(err.ErrorEntry);
                    EmitFailedExecuteComplete(noRecords, explicitCommand);
                    return CallResult.Fail(err.ComFailure);
                }
                return CallResult.Fail(bindRefusal!);
            }
            emitWillExec();
            ActionOutcome outcome;
            try
            {
                session.Sql.ClearLastLinkedError();
                outcome = ActionExecutor.Execute(
                    plan,
                    session.Sql,
                    options: 128,
                    parameters: boundParams,
                    source: ActionErrorSource.Ado);
            }
            finally
            {
                AdoCommandParameters.Release(boundParams);
            }
            if (!outcome.Succeeded)
            {
                if (session.TryLinkedTargetRefusal(outcome.Failure!, out Failure? linkedExecRefusal))
                {
                    return CallResult.Fail(linkedExecRefusal!);
                }
                MappedProviderError? mapped = AdoSqlErrors.TryMap(outcome.Failure!, isSavedQuery: true, out Failure? unmodelled, sql: sql, isConnectionExecuteAction: explicitCommand is null, session: session.Core);
                if (mapped is null)
                {
                    return CallResult.Fail(unmodelled!);
                }
                SetProviderError(mapped.Value.ErrorEntry);
                EmitFailedExecuteComplete(noRecords, explicitCommand);
                return CallResult.Fail(mapped.Value.ComFailure);
            }
            if (outcome.LastIdentity is long id)
            {
                session.LastIdentity = (int)id;
            }
            int affected = outcome.RecordsAffected;
            if (WriteRecordsAffected(recordsAffectedArg, affected) is { } byRefFail)
            {
                return CallResult.Fail(byRefFail);
            }
            ClearErrors();
            if (noRecords)
            {
                EmitExecuteComplete(affected, null, AdoEventStatus.Ok, explicitCommand, null);
                return Results.NullObject;
            }
            RecordsetObject closed = RecordsetObject.CreateClosedForExecute(this);
            EmitExecuteComplete(affected, null, AdoEventStatus.Ok, explicitCommand, closed);
            CallResult res = Object(closed);
            closed.Release();
            return res;
        }
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.AdoSavedActionQuery",
            $"{(explicitCommand is not null ? "Command.Execute" : "Connection.Execute")} of saved {family} query '{query.Name}' has no retained ACE record"));
    }

    private readonly record struct ActionShape(ActionKind Kind, bool IsSingleRowPkEqualityWhere, bool IsJoinedUpdate);

    private static MappedProviderError? TryMapActionFailure(
        AdoOpenSession session,
        string effectiveSql,
        TableEditContext? editContext,
        SqlFailure failure,
        bool allowAdoConnectionExecute,
        out Failure? unmodelled,
        ActionShape? parsedShape = null,
        bool isAsync = false)
    {
        ActionShape? shape = parsedShape ?? ParseActionShape(effectiveSql, editContext);
        bool isInsertValues = shape is { Kind: ActionKind.InsertValues };
        bool allowAdoCheckViolation = failure.Number == 3317
            && IsRecordedAdoCheckViolation(editContext, failure.Message, allowAdoConnectionExecute);
        bool allowAdoTextlessFieldValidationRuleViolation = failure.Number == 3317
            && !allowAdoCheckViolation
            && !isAsync
            && IsRecordedAdoTextlessFieldValidationRuleViolation(session, editContext, shape, failure.Message, allowAdoConnectionExecute);
        bool allowAdoFieldValidationRuleViolation = failure.Number == 3316
            && !isAsync
            && IsRecordedAdoFieldValidationRuleViolation(session, editContext, shape, failure.Message, allowAdoConnectionExecute);
        bool allowAdoZeroLengthViolation = failure.Number == 3315
            && allowAdoConnectionExecute
            && isInsertValues;
        return AdoSqlErrors.TryMap(
            failure,
            isSavedQuery: false,
            out unmodelled,
            effectiveSql,
            allowAdoCheckViolation,
            isConnectionExecuteAction: allowAdoConnectionExecute,
            session: session.Core,
            allowAdoFieldValidationRuleViolation: allowAdoFieldValidationRuleViolation,
            allowAdoZeroLengthViolation: allowAdoZeroLengthViolation,
            allowAdoTextlessFieldValidationRuleViolation: allowAdoTextlessFieldValidationRuleViolation);
    }

    private CallResult ExecuteActionAsync(
        AdoOpenSession session,
        string effectiveSql,
        nint recordsAffectedArg,
        Action emitWillExec)
    {
        if (session.SchemaFailure is { } stale)
        {
            return NotImplemented("Connection.Execute after a catalog change whose catalog cannot be read: " + stale);
        }
        if (ValidateRecordsAffected(recordsAffectedArg) is { } preByRefFail)
        {
            return CallResult.Fail(preByRefFail);
        }
        using ActionSyntax? parsed = ActionParser.Parse(effectiveSql, out _);
        TableEditContext? editContext = parsed is null || parsed.Kind == ActionKind.MakeTable ? null : session.Sql.EditContext(parsed.TargetName, out _);
        if (editContext is { Semantics.HasCheckConstraints: true })
        {
            bool isMdb = session.Profile.Format == FileFormat.Jet4;
            if (!IsRecordedAdoCheckActionKind(isMdb, parsed!.Kind))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoCheckConstraintAction",
                    $"Connection.Execute {parsed.Kind} on {(isMdb ? "Jet 4 MDB" : "ACCDB")} table '{editContext.Semantics.TableName}' with CHECK constraints has no retained ACE record"));
            }
        }
        string? targetTableName = parsed?.TargetName;
        bool isUpdateAction = parsed is { Kind: ActionKind.Update };
        if (WriteRecordsAffected(recordsAffectedArg, 0) is { } byRefFail)
        {
            return CallResult.Fail(byRefFail);
        }

        emitWillExec();
        ClearErrors();
        _pendingAsyncExecuteFailure = null;
        StaEventDispatcher? staDispatcher = EnsureStaDispatcher();
        var cts = new CancellationTokenSource();
        var op = new AsyncActionOperation(this, session, effectiveSql, editContext, cts);
        _asyncExecute = op;
        bool canRetryLock = !DdlParser.IsDdlLeadingKeyword(effectiveSql);
        op.Task = Task.Factory.StartNew(() =>
        {
            AdoAsyncTestHooks.WaitIfPaused(cts.Token);
            const double AsyncLockWaitMs = 2150.0;
            long waitStart = op.StartTimestamp;
            ActionOutcome outcome = default;
            MappedProviderError? lastExternalLockError = null;
            while (true)
            {
                if (cts.IsCancellationRequested)
                {
                    return new AsyncActionOutcome(default, Canceled: true);
                }
                session.Sql.ClearLastLinkedError();
                List<ulong>? acquiredExternalPages = null;
                if (canRetryLock
                    && isUpdateAction
                    && !session.ReadOnly
                    && session.Core.HasExternalLockFile)
                {
                    // evidence/r-q2-ado-misc/async-lock-wait-cancel (fbc13f5702.a1 calls 14-55):
                    // async adExecuteNoRecords UPDATE waits ~2.15 s against a peer cross-process .laccdb page lock,
                    // keeping Connection.State = 5 (adStateOpen|adStateExecuting), canceling immediately on Connection.Cancel(),
                    // and surfacing 0x80004005 / SQLState 3218 / NativeError -72156238 / IID_ICommand on timeout.
                    using BoundAction? updatePlan = BoundAction.Prepare(effectiveSql, session.Sql, out _);
                    if (updatePlan is not null
                        && !TryAcquireAdoUpdateExternalPages(
                            session,
                            updatePlan,
                            values: null,
                            LockWaitPolicy.NoWait,
                            out acquiredExternalPages,
                            out MappedProviderError? extLockErr))
                    {
                        lastExternalLockError = extLockErr;
                        if (cts.IsCancellationRequested || ElapsedMs(waitStart) >= AsyncLockWaitMs)
                        {
                            break;
                        }
                        if (cts.Token.WaitHandle.WaitOne(40))
                        {
                            return new AsyncActionOutcome(default, Canceled: true);
                        }
                        session.Core.RefreshTableBeforeWrite(targetTableName);
                        continue;
                    }
                }
                lastExternalLockError = null;
                bool executed = false;
                try
                {
                    outcome = ActionExecutor.Execute(
                        effectiveSql,
                        session.Sql,
                        128,
                        null,
                        ActionErrorSource.Ado,
                        acceptsFailure: f => TryMapActionFailure(session, effectiveSql, editContext, f, allowAdoConnectionExecute: true, out _, isAsync: true) is not null,
                        cancellationToken: cts.Token);
                    executed = true;
                }
                finally
                {
                    SettleAdoUpdateExternalLocks(session, acquiredExternalPages, executed && outcome.Succeeded);
                }
                if (!canRetryLock
                    || outcome.Succeeded
                    || outcome.Failure is not { IsNotModelled: false, Number: 3188 or 3218 }
                    || cts.IsCancellationRequested
                    || ElapsedMs(waitStart) >= AsyncLockWaitMs)
                {
                    break;
                }
                if (cts.Token.WaitHandle.WaitOne(40))
                {
                    break;
                }
                session.Core.RefreshTableBeforeWrite(targetTableName);
            }
            if (cts.IsCancellationRequested)
            {
                return new AsyncActionOutcome(default, Canceled: true);
            }
            return new AsyncActionOutcome(outcome, Canceled: false, ExternalLockError: lastExternalLockError);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (staDispatcher is not null)
        {
            _ = op.Task.ContinueWith(
                _ =>
                {
                    if (!staDispatcher.IsDisposed && !op.IsCanceled)
                    {
                        staDispatcher.Post(() => OnStaAsyncActionCompleted(op));
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        return Results.NullObject;
    }

    private bool ApplyAsyncActionOutcome(
        AdoOpenSession session,
        string effectiveSql,
        TableEditContext? editContext,
        ActionOutcome outcome,
        bool emitExecuteComplete,
        out int recordsAffected,
        out Failure? failure)
    {
        recordsAffected = 0;
        failure = null;
        if (outcome.Failure is { } sqlFailure)
        {
            if (session.TryLinkedTargetRefusal(sqlFailure, out Failure? linkedAsyncRefusal))
            {
                failure = linkedAsyncRefusal!;
                return false;
            }
            if (sqlFailure.IsNotModelled && sqlFailure.NotModelled != "NotModelled.ReadOnlyAction")
            {
                failure = Failure.NotModelled(sqlFailure.NotModelled!, sqlFailure.Message);
                return false;
            }
            MappedProviderError? mapped = TryMapActionFailure(session, effectiveSql, editContext, sqlFailure, allowAdoConnectionExecute: true, out Failure? unmodelled, isAsync: true);
            if (mapped is { } err)
            {
                SetProviderError(err.ErrorEntry);
                if (emitExecuteComplete)
                {
                    EmitFailedExecuteComplete(noRecords: true, explicitCommand: null);
                }
                failure = err.ComFailure;
                return false;
            }
            failure = unmodelled!;
            return false;
        }
        if (outcome.LastIdentity is long id)
        {
            session.LastIdentity = (int)id;
        }
        recordsAffected = outcome.PreservesRecordsAffected ? 0 : outcome.RecordsAffected;
        ClearErrors();
        if (emitExecuteComplete)
        {
            EmitExecuteComplete(recordsAffected, null, AdoEventStatus.Ok, null, null);
        }
        return true;
    }

    private CallResult ExecuteAction(
        AdoOpenSession session,
        string sql,
        bool allowAdoConnectionExecute,
        bool noRecords,
        nint recordsAffectedArg,
        CommandObject? explicitCommand,
        IReadOnlyList<AdoCommandParam>? commandParameters = null)
    {
        if (session.SchemaFailure is { } stale)
        {
            return NotImplemented("Connection.Execute after a catalog change whose catalog cannot be read: " + stale);
        }

        if (ValidateRecordsAffected(recordsAffectedArg) is { } preByRefFail)
        {
            return CallResult.Fail(preByRefFail);
        }

        string effectiveSql = allowAdoConnectionExecute
            ? sql
            : AdoSqlText.RewriteQuestionMarkParameters(sql, out _);

        using ActionSyntax? parsed = ActionParser.Parse(effectiveSql, out _);
        TableEditContext? editContext = parsed is null || parsed.Kind == ActionKind.MakeTable ? null : session.Sql.EditContext(parsed.TargetName, out _);
        if (editContext is not null)
        {
            if (editContext.Semantics.HasCheckConstraints)
            {
                if (!allowAdoConnectionExecute)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoCommandCheckConstraint",
                        $"Command.Execute on table '{editContext.Semantics.TableName}' with CHECK constraints has no retained ACE record"));
                }
                bool isMdb = session.Profile.Format == FileFormat.Jet4;
                if (!IsRecordedAdoCheckActionKind(isMdb, parsed!.Kind))
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoCheckConstraintAction",
                        $"Connection.Execute {parsed.Kind} on {(isMdb ? "Jet 4 MDB" : "ACCDB")} table '{editContext.Semantics.TableName}' with CHECK constraints has no retained ACE record"));
                }
            }
        }

        bool isDdlStatement = DdlParser.IsDdlLeadingKeyword(effectiveSql);
        DdlStatement? ddlParsed = null;
        List<ulong>? externalDdlPages = null;
        if (!isDdlStatement)
        {
            session.Core.RefreshTableBeforeWrite(parsed?.TargetName);
        }
        else
        {
            session.RefreshIfExternalOsWrite();
            ddlParsed = DdlParser.Parse(effectiveSql, out _, allowAdoCheck: true);
            bool isMissingDropTable = ddlParsed is DropTableStatement { TableNames.Count: 1 } drop
                && session.Sql.Table(drop.TableNames[0]) is null;
            if (!isMissingDropTable && session.Core.HasPendingExternalCatalogWrites())
            {
                if (session.Profile.Format == FileFormat.Jet4)
                {
                    if (session.RefreshFromDisk() is { } refreshFailure)
                    {
                        return NotImplemented("Connection.Execute after a catalog change whose catalog cannot be read: " + refreshFailure);
                    }
                }
                else
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.CrossSessionDdlStaleCatalog",
                        "DDL on an ADO Connection whose catalog pages were modified by another in-process session is not recorded"));
                }
            }
            if (!session.ReadOnly && !session.Core.Exclusive && session.Core.HasExternalLockFile)
            {
                HashSet<ulong>? lockedTableDefs = null;
                foreach (string targetTable in ExtractDdlTargetTables(ddlParsed))
                {
                    if (session.IsTableInUse(targetTable))
                    {
                        continue;
                    }
                    CatalogEntry? targetEntry = session.Catalog.LocalTables(session.Format)
                        .FirstOrDefault(e => string.Equals(e.Name, targetTable, StringComparison.OrdinalIgnoreCase));
                    if (targetEntry is null || targetEntry.Id <= 0)
                    {
                        continue;
                    }
                    ulong tableDefPage = (ulong)(uint)targetEntry.Id;
                    if (!(lockedTableDefs ??= []).Add(tableDefPage))
                    {
                        continue;
                    }
                    if (!session.Core.TryAcquireExternalTableExclusiveLock(tableDefPage, LockWaitPolicy.Default, out bool acquiredDdlLock, out string ddlHolderUser, out _))
                    {
                        if (externalDdlPages is not null)
                        {
                            for (int gi = externalDdlPages.Count - 1; gi >= 0; gi--)
                            {
                                session.Core.ReleaseExternalTableExclusiveLock(externalDdlPages[gi]);
                            }
                        }
                        if (!string.Equals(ddlHolderUser, "Admin", StringComparison.Ordinal))
                        {
                            return CallResult.Fail(Failure.NotModelled(
                                "NotModelled.AdoDdlExternalDaoHolder",
                                $"ADO DDL on table '{targetEntry.Name}' held externally by non-ADO user '{ddlHolderUser}' is not recorded"));
                        }
                        // evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb (41c3afcc2c.a1 calls a:82-90, a:205-213):
                        // cross-process ADO Connection.Execute ALTER TABLE ADD COLUMN against a peer ADO-held table fails 3211
                        // (0x80040E14, SQLState "3211", NativeError -534316312, HelpContext 5003009).
                        SqlFailure lockConflict = SqlFailure.Ace(SqlPhase.Bind, 3211, SqlMessages.TableInUse(targetEntry.Name));
                        MappedProviderError? mappedConflict = TryMapActionFailure(
                            session,
                            effectiveSql,
                            editContext,
                            lockConflict,
                            allowAdoConnectionExecute,
                            out Failure? unmodelledConflict,
                            parsedShape: null);
                        if (mappedConflict is { } conflictErr)
                        {
                            SetProviderError(conflictErr.ErrorEntry);
                            EmitFailedExecuteComplete(noRecords, explicitCommand);
                            return CallResult.Fail(conflictErr.ComFailure);
                        }
                        return CallResult.Fail(unmodelledConflict!);
                    }
                    if (acquiredDdlLock)
                    {
                        (externalDdlPages ??= []).Add(tableDefPage);
                    }
                    session.Core.RefreshTableBeforeWrite(targetEntry.Name);
                }
            }
            session.Core.RefreshBeforeWrite(allPages: false);
        }

        ActionShape? parsedShape = parsed is null ? null : new ActionShape(parsed.Kind, IsSingleRowPrimaryKeyEqualityWhere(editContext, parsed.Where), parsed.UpdateFrom is not null);
        MappedProviderError? TryMapFailure(SqlFailure failure, out Failure? unmodelled) =>
            TryMapActionFailure(session, effectiveSql, editContext, failure, allowAdoConnectionExecute, out unmodelled, parsedShape);
        bool canRetryLock = !isDdlStatement;
        ActionOutcome outcome = default;
        const double SyncLockWaitMs = 2150.0;
        long waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
        session.Sql.ClearLastLinkedError();
        try
        {
            if (!allowAdoConnectionExecute && (commandParameters is not null || !ReferenceEquals(effectiveSql, sql)))
            {
                using BoundAction? plan = BoundAction.Prepare(effectiveSql, session.Sql, out SqlFailure? prepFail);
                if (plan is null)
                {
                    outcome = ActionOutcome.Fail(prepFail!);
                }
                else
                {
                    NativeVariant?[]? boundParams = AdoCommandParameters.BindPositional(
                        session,
                        plan.Parameters,
                        commandParameters,
                        isSavedQuery: false,
                        out MappedProviderError? bindErr,
                        out Failure? bindRefusal);
                    if (bindErr is { } be)
                    {
                        SetProviderError(be.ErrorEntry);
                        EmitFailedExecuteComplete(noRecords, explicitCommand);
                        return CallResult.Fail(be.ComFailure);
                    }
                    if (bindRefusal is { } br)
                    {
                        return CallResult.Fail(br);
                    }
                    try
                    {
                        while (true)
                        {
                            session.Sql.ClearLastLinkedError();
                            List<ulong>? acquiredExternalPages = null;
                            if (canRetryLock
                                && !TryPrepareAdoUpdateLocks(
                                    session,
                                    plan,
                                    boundParams,
                                    RemainingExternalLockWait(waitStart, SyncLockWaitMs),
                                    noRecords,
                                    explicitCommand,
                                    out acquiredExternalPages,
                                    out CallResult? externalLockFailure))
                            {
                                return externalLockFailure!.Value;
                            }
                            outcome = default;
                            bool executed = false;
                            try
                            {
                                outcome = ActionExecutor.Execute(
                                    plan,
                                    session.Sql,
                                    128,
                                    boundParams,
                                    ActionErrorSource.AdoCommand,
                                    acceptsFailure: f => TryMapFailure(f, out _) is not null);
                                executed = true;
                            }
                            finally
                            {
                                SettleAdoUpdateExternalLocks(session, acquiredExternalPages, executed && outcome.Succeeded);
                            }
                            if (!canRetryLock
                                || outcome.Succeeded
                                || outcome.Failure is not { IsNotModelled: false, Number: 3188 or 3218 }
                                || ElapsedMs(waitStart) >= SyncLockWaitMs)
                            {
                                break;
                            }
                            Thread.Sleep(40);
                            session.Core.RefreshTableBeforeWrite(parsed?.TargetName);
                        }
                    }
                    finally
                    {
                        AdoCommandParameters.Release(boundParams);
                    }
                }
            }
            else
            {
                // ADO executes action statements atomically (like DAO dbFailOnError = 128).
                // Pass ActionErrorSource.Ado for ad-hoc Connection.Execute and ActionErrorSource.AdoCommand for Command.Execute;
                // never pass ActionErrorSource.Database from ADO.
                // r-q67-ready-gate/ado-fields-meta-and-read-frozen-accdb (407ca4cf1d.a1 calls 159-189),
                // evidence/r-q2-ado-misc/results-timeout-lock-wait (2e260b57a7.a1 calls 14-58):
                // Connection.Execute / Command.Execute wait ~2.0-2.15s on row/page lock (3188/3218) regardless of CommandTimeout.
                while (true)
                {
                    session.Sql.ClearLastLinkedError();
                    List<ulong>? acquiredExternalPages = null;
                    if (canRetryLock
                        && !session.ReadOnly
                        && parsed is { Kind: ActionKind.Update }
                        && session.Core.HasExternalLockFile)
                    {
                        using BoundAction? updatePlan = BoundAction.Prepare(effectiveSql, session.Sql, out _);
                        if (updatePlan is not null
                            && !TryPrepareAdoUpdateLocks(
                                session,
                                updatePlan,
                                values: null,
                                RemainingExternalLockWait(waitStart, SyncLockWaitMs),
                                noRecords,
                                explicitCommand,
                                out acquiredExternalPages,
                                out CallResult? externalLockFailure))
                        {
                            return externalLockFailure!.Value;
                        }
                    }
                    outcome = default;
                    bool executed = false;
                    try
                    {
                        outcome = ActionExecutor.Execute(
                            effectiveSql,
                            session.Sql,
                            128,
                            null,
                            allowAdoConnectionExecute ? ActionErrorSource.Ado : ActionErrorSource.AdoCommand,
                            acceptsFailure: f => TryMapFailure(f, out _) is not null);
                        executed = true;
                    }
                    finally
                    {
                        SettleAdoUpdateExternalLocks(session, acquiredExternalPages, executed && outcome.Succeeded);
                    }
                    if (!canRetryLock
                        || outcome.Succeeded
                        || outcome.Failure is not { IsNotModelled: false, Number: 3188 or 3218 }
                        || ElapsedMs(waitStart) >= SyncLockWaitMs)
                    {
                        break;
                    }
                    Thread.Sleep(40);
                    session.Core.RefreshTableBeforeWrite(parsed?.TargetName);
                }
            }
            if (isDdlStatement && outcome.Succeeded && session.Transactions.Depth > 0 && externalDdlPages is { Count: > 0 })
            {
                foreach (ulong lockedPage in externalDdlPages)
                {
                    session.TrackTxnExternalTableExclusiveLock(lockedPage);
                }
                externalDdlPages.Clear();
            }
        }
        finally
        {
            if (externalDdlPages is not null)
            {
                for (int gi = externalDdlPages.Count - 1; gi >= 0; gi--)
                {
                    session.Core.ReleaseExternalTableExclusiveLock(externalDdlPages[gi]);
                }
            }
        }
        if (outcome.Failure is { } sqlFailure)
        {
            if (session.TryLinkedTargetRefusal(sqlFailure, out Failure? linkedRefusal))
            {
                return CallResult.Fail(linkedRefusal!);
            }
            if (allowAdoConnectionExecute
                && session.Profile.Format != FileFormat.Jet4
                && session.Transactions.Depth == 0
                && sqlFailure is { IsNotModelled: true, NotModelled: "NotModelled.DdlTableInUsePrecedence" }
                && sqlFailure.Message.Contains("in ALTER TABLE (AddColumnsAlterAction)", StringComparison.Ordinal)
                && DdlParser.Parse(effectiveSql, out _, allowAdoCheck: true) is AlterTableStatement { Action: AddColumnsAlterAction { Columns.Count: 1 } addCols } alterAdd
                && addCols.Columns[0] is { DataType: { Kind: DdlTypeKind.Text, Size: null or (>= 1 and <= 255) }, Constraints.Count: 0, Nullability: DdlNullability.Unspecified, WithCompression: false, DefaultExpression: null })
            {
                // r-ado-1b/fields-refresh-ddl #28, r-fix-wire-ado/fields-refresh-ddl-keyset-only #27-35:
                // plain single-column TEXT ALTER TABLE ADD COLUMN on an ACCDB held table (depth 0) maps to ACE 3211 (0x80040E14, SQLState "3211", NativeError -534316312).
                sqlFailure = SqlFailure.Ace(SqlPhase.Bind, 3211, SqlMessages.TableInUse(alterAdd.TableName));
            }
            if (sqlFailure.IsNotModelled && sqlFailure.NotModelled != "NotModelled.ReadOnlyAction")
            {
                return CallResult.Fail(Failure.NotModelled(sqlFailure.NotModelled!, sqlFailure.Message));
            }
            MappedProviderError? mapped = TryMapFailure(sqlFailure, out Failure? unmodelled);
            if (mapped is { } err)
            {
                SetProviderError(err.ErrorEntry);
                EmitFailedExecuteComplete(noRecords, explicitCommand);
                return CallResult.Fail(err.ComFailure);
            }
            return CallResult.Fail(unmodelled!);
        }

        if (DdlParser.IsDdlLeadingKeyword(effectiveSql))
        {
            _ddlGeneration++;
        }

        if (outcome.LastIdentity is long id)
        {
            session.LastIdentity = (int)id;
        }

        int affected = outcome.PreservesRecordsAffected ? 0 : outcome.RecordsAffected;
        if (WriteRecordsAffected(recordsAffectedArg, affected) is { } byRefFail)
        {
            return CallResult.Fail(byRefFail);
        }

        ClearErrors();
        if (noRecords)
        {
            EmitExecuteComplete(affected, null, AdoEventStatus.Ok, explicitCommand, null);
            return Results.NullObject;
        }

        RecordsetObject closed = RecordsetObject.CreateClosedForExecute(this);
        EmitExecuteComplete(affected, null, AdoEventStatus.Ok, explicitCommand, closed);
        CallResult result = Object(closed);
        closed.Release();
        return result;
    }

    /// <summary>
    /// Execute ad-hoc action DML (<c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>SELECT ... INTO</c>) or DDL
    /// (<c>CREATE</c>/<c>ALTER</c>/<c>DROP TABLE</c>, <c>CREATE</c>/<c>DROP INDEX</c>) submitted to
    /// <c>ADODB.Recordset.Open</c>, leaving <paramref name="recordset"/> closed (<c>State = 0</c>)
    /// (evidence/r-q127-dao-ado-cursor/ado-rs-open-action-dml-accdb, ado-rs-open-action-dml-mdb,
    /// evidence/r-q127-dao-ado-cursor/ado-rs-open-action-ddl-accdb, ado-rs-open-action-ddl-mdb).
    /// </summary>
    internal CallResult ExecuteActionForRecordsetOpen(
        string sql,
        string originalSource,
        int requestedCursorType,
        int requestedLockType,
        int rawOptions,
        CommandObject? sourceCommand,
        RecordsetObject recordset)
    {
        if (_session is not { } session)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoMsPersistExecuteCommandText",
                "Recordset.Open action SQL without an open ACE session is not recorded"));
        }
        if (session.SchemaFailure is { } stale)
        {
            return NotImplemented("Recordset.Open after a catalog change whose catalog cannot be read: " + stale);
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoRecordsetOpenActionReadOnly",
                "Action/DDL SQL in Recordset.Open on a read-only (Mode=adModeRead) connection is not recorded"));
        }
        if (session.Transactions.Depth > 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoRecordsetOpenActionInTransaction",
                "Action/DDL SQL in Recordset.Open inside an active transaction (BeginTrans) is not recorded"));
        }

        using ActionSyntax? parsed = ActionParser.Parse(sql, out _);
        TableEditContext? editContext = parsed is null || parsed.Kind == ActionKind.MakeTable ? null : session.Sql.EditContext(parsed.TargetName, out _);
        if (editContext is { Semantics.HasCheckConstraints: true })
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoCheckConstraintAction",
                $"Recordset.Open {parsed!.Kind} on table '{editContext.Semantics.TableName}' with CHECK constraints has no retained ACE record"));
        }

        bool isDdlStatement = DdlParser.IsDdlLeadingKeyword(sql);
        DdlStatement? ddlParsed = null;
        List<ulong>? externalDdlPages = null;
        if (!isDdlStatement)
        {
            session.Core.RefreshTableBeforeWrite(parsed?.TargetName);
        }
        else
        {
            session.RefreshIfExternalOsWrite();
            ddlParsed = DdlParser.Parse(sql, out _, allowAdoCheck: true);
            bool isRecordedDdl = ddlParsed switch
            {
                CreateTableStatement ct =>
                    !ct.TableConstraints.Any(static c => c.Kind == DdlConstraintKind.Check)
                    && !ct.Columns.Any(static col => col.Constraints.Any(static c => c.Kind == DdlConstraintKind.Check)),
                DropTableStatement => true,
                AlterTableStatement { Action: AddColumnsAlterAction addCols } when sourceCommand is null =>
                    !addCols.Columns.Any(static col => col.Constraints.Any(static c => c.Kind == DdlConstraintKind.Check)),
                CreateIndexStatement or DropIndexStatement when sourceCommand is null => true,
                _ => false,
            };
            if (!isRecordedDdl)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoRecordsetOpenDdl",
                    $"DDL statement in Recordset.Open (sourceCommand={sourceCommand is not null}, kind={ddlParsed?.Kind.ToString() ?? "unparsed"}) is not recorded"));
            }
            bool isMissingDropTable = ddlParsed is DropTableStatement { TableNames.Count: 1 } drop
                && session.Sql.Table(drop.TableNames[0]) is null;
            if (!isMissingDropTable && session.Core.HasPendingExternalCatalogWrites())
            {
                if (session.Profile.Format == FileFormat.Jet4)
                {
                    if (session.RefreshFromDisk() is { } refreshFailure)
                    {
                        return NotImplemented("Recordset.Open after a catalog change whose catalog cannot be read: " + refreshFailure);
                    }
                }
                else
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.CrossSessionDdlStaleCatalog",
                        "DDL in Recordset.Open on an ADO Connection whose catalog pages were modified by another in-process session is not recorded"));
                }
            }
            if (!session.ReadOnly && !session.Core.Exclusive && session.Core.HasExternalLockFile)
            {
                HashSet<ulong>? lockedTableDefs = null;
                foreach (string targetTable in ExtractDdlTargetTables(ddlParsed))
                {
                    if (session.IsTableInUse(targetTable))
                    {
                        continue;
                    }
                    CatalogEntry? targetEntry = session.Catalog.LocalTables(session.Format)
                        .FirstOrDefault(e => string.Equals(e.Name, targetTable, StringComparison.OrdinalIgnoreCase));
                    if (targetEntry is null || targetEntry.Id <= 0)
                    {
                        continue;
                    }
                    ulong tableDefPage = (ulong)(uint)targetEntry.Id;
                    if (!(lockedTableDefs ??= []).Add(tableDefPage))
                    {
                        continue;
                    }
                    if (!session.Core.TryAcquireExternalTableExclusiveLock(tableDefPage, LockWaitPolicy.Default, out bool acquiredDdlLock, out _, out _))
                    {
                        if (externalDdlPages is not null)
                        {
                            for (int gi = externalDdlPages.Count - 1; gi >= 0; gi--)
                            {
                                session.Core.ReleaseExternalTableExclusiveLock(externalDdlPages[gi]);
                            }
                        }
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.AdoRecordsetOpenDdlExternalLock",
                            $"DDL in Recordset.Open on externally locked table '{targetEntry.Name}' is not recorded"));
                    }
                    if (acquiredDdlLock)
                    {
                        (externalDdlPages ??= []).Add(tableDefPage);
                    }
                    session.Core.RefreshTableBeforeWrite(targetEntry.Name);
                }
            }
            session.Core.RefreshBeforeWrite(allPages: false);
        }

        ActionShape? parsedShape = parsed is null ? null : new ActionShape(parsed.Kind, IsSingleRowPrimaryKeyEqualityWhere(editContext, parsed.Where), parsed.UpdateFrom is not null);
        MappedProviderError? TryMapFailure(SqlFailure failure, out Failure? unmodelled) =>
            TryMapActionFailure(session, sql, editContext, failure, allowAdoConnectionExecute: false, out unmodelled, parsedShape);

        sourceCommand?.OnCommandExecuted();
        EmitWillExecute(originalSource, requestedCursorType, requestedLockType, rawOptions, sourceCommand, recordset);
        session.Sql.ClearLastLinkedError();

        ActionOutcome outcome = default;
        List<ulong>? acquiredUpdatePages = null;
        try
        {
            if (!isDdlStatement && parsed is { Kind: ActionKind.Update } && session.Core.HasExternalLockFile)
            {
                using BoundAction? updatePlan = BoundAction.Prepare(sql, session.Sql, out _);
                if (updatePlan is not null
                    && !TryAcquireAdoUpdateExternalPages(session, updatePlan, values: null, LockWaitPolicy.Default, out acquiredUpdatePages, out MappedProviderError? lockErr))
                {
                    recordset.OnActionOpenFailed(lockErr!.Value);
                    EmitExecuteComplete(0, FirstErrorObject, AdoEventStatus.ErrorsOccurred, sourceCommand, recordset);
                    return CallResult.Fail(lockErr.Value.ComFailure);
                }
            }
            bool executed = false;
            try
            {
                outcome = ActionExecutor.Execute(
                    sql,
                    session.Sql,
                    options: 128,
                    parameters: null,
                    source: ActionErrorSource.Ado,
                    acceptsFailure: f => TryMapFailure(f, out _) is not null);
                executed = true;
            }
            finally
            {
                SettleAdoUpdateExternalLocks(session, acquiredUpdatePages, executed && outcome.Succeeded);
            }
        }
        finally
        {
            if (externalDdlPages is not null)
            {
                for (int gi = externalDdlPages.Count - 1; gi >= 0; gi--)
                {
                    session.Core.ReleaseExternalTableExclusiveLock(externalDdlPages[gi]);
                }
            }
        }

        if (outcome.Failure is { } sqlFailure)
        {
            if (session.TryLinkedTargetRefusal(sqlFailure, out Failure? linkedRefusal))
            {
                return CallResult.Fail(linkedRefusal!);
            }
            if (sqlFailure.IsNotModelled && sqlFailure.NotModelled != "NotModelled.ReadOnlyAction")
            {
                return CallResult.Fail(Failure.NotModelled(sqlFailure.NotModelled!, sqlFailure.Message));
            }
            MappedProviderError? mapped = TryMapFailure(sqlFailure, out Failure? unmodelled);
            if (mapped is { } err)
            {
                recordset.OnActionOpenFailed(err);
                EmitExecuteComplete(0, FirstErrorObject, AdoEventStatus.ErrorsOccurred, sourceCommand, recordset);
                return CallResult.Fail(err.ComFailure);
            }
            return CallResult.Fail(unmodelled!);
        }

        if (isDdlStatement)
        {
            _ddlGeneration++;
        }
        if (outcome.LastIdentity is long id)
        {
            session.LastIdentity = (int)id;
        }
        int affected = outcome.PreservesRecordsAffected ? 0 : outcome.RecordsAffected;
        recordset.OnActionOpenSucceeded();
        ClearErrors();
        EmitExecuteComplete(affected, null, AdoEventStatus.Ok, sourceCommand, recordset);
        return CallResult.Nothing;
    }

    /// <summary>
    /// Execute a parameterless saved action QueryDef (<c>Append</c>, <c>Update</c>, <c>Delete</c>) submitted to
    /// <c>ADODB.Recordset.Open</c>, leaving <paramref name="recordset"/> closed (<c>State = 0</c>)
    /// (evidence/r-q127-dao-ado-cursor/ado-rs-open-action-dml-accdb calls 405, 428, 450;
    /// evidence/r-q127-dao-ado-cursor/ado-rs-open-action-dml-mdb calls 405, 428, 450).
    /// </summary>
    internal CallResult ExecuteSavedActionForRecordsetOpen(
        SavedQuery query,
        string originalSource,
        int requestedCursorType,
        int requestedLockType,
        int rawOptions,
        CommandObject? sourceCommand,
        RecordsetObject recordset)
    {
        if (_session is not { } session)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoMsPersistExecuteCommandText",
                "Recordset.Open saved action query without an open ACE session is not recorded"));
        }
        if (session.SchemaFailure is { } stale)
        {
            return NotImplemented("Recordset.Open after a catalog change whose catalog cannot be read: " + stale);
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoRecordsetOpenActionReadOnly",
                $"Saved action query '{query.Name}' in Recordset.Open on a read-only (Mode=adModeRead) connection is not recorded"));
        }
        if (session.Transactions.Depth > 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoRecordsetOpenActionInTransaction",
                $"Saved action query '{query.Name}' in Recordset.Open inside an active transaction (BeginTrans) is not recorded"));
        }

        RenderedSql rendered = QuerySql.Render(query);
        if (rendered.Text is not { } sql)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoSavedActionQuery",
                $"Recordset.Open of saved {query.Family} query '{query.Name}': {rendered.NotModelled}"));
        }

        session.Sql.ClearLastLinkedError();
        using BoundAction? plan = BoundAction.Prepare(sql, session.Sql, out SqlFailure? prepFail);
        if (plan is null)
        {
            if (session.TryLinkedTargetRefusal(prepFail!, out Failure? linkedPrepRefusal))
            {
                return CallResult.Fail(linkedPrepRefusal!);
            }
            MappedProviderError? mapped = AdoSqlErrors.TryMap(prepFail!, isSavedQuery: true, out Failure? unmodelled, sql: sql, isConnectionExecuteAction: false, session: session.Core);
            if (mapped is null)
            {
                return CallResult.Fail(unmodelled!);
            }
            EmitWillExecute(originalSource, requestedCursorType, requestedLockType, rawOptions, sourceCommand, recordset);
            recordset.OnActionOpenFailed(mapped.Value);
            EmitExecuteComplete(0, FirstErrorObject, AdoEventStatus.ErrorsOccurred, sourceCommand, recordset);
            return CallResult.Fail(mapped.Value.ComFailure);
        }
        if (plan.Parameters.Count > 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoSavedActionQuery",
                $"Recordset.Open of parameterized saved {query.Family} query '{query.Name}' has no retained ACE record"));
        }
        TableEditContext? editContext = session.Sql.EditContext(plan.TargetName, out _);
        if (editContext is { Semantics.HasCheckConstraints: true })
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoCheckConstraintAction",
                $"Recordset.Open saved {query.Family} query '{query.Name}' on table '{editContext.Semantics.TableName}' with CHECK constraints has no retained ACE record"));
        }

        sourceCommand?.OnCommandExecuted();
        EmitWillExecute(originalSource, requestedCursorType, requestedLockType, rawOptions, sourceCommand, recordset);
        session.Core.RefreshTableBeforeWrite(plan.TargetName);
        session.Sql.ClearLastLinkedError();

        ActionOutcome outcome = ActionExecutor.Execute(
            plan,
            session.Sql,
            options: 128,
            parameters: null,
            source: ActionErrorSource.Ado,
            acceptsFailure: f => AdoSqlErrors.TryMap(f, isSavedQuery: true, out _, sql: sql, isConnectionExecuteAction: false, session: session.Core) is not null);
        if (!outcome.Succeeded)
        {
            if (session.TryLinkedTargetRefusal(outcome.Failure!, out Failure? linkedExecRefusal))
            {
                return CallResult.Fail(linkedExecRefusal!);
            }
            MappedProviderError? mapped = AdoSqlErrors.TryMap(outcome.Failure!, isSavedQuery: true, out Failure? unmodelled, sql: sql, isConnectionExecuteAction: false, session: session.Core);
            if (mapped is null)
            {
                return CallResult.Fail(unmodelled!);
            }
            recordset.OnActionOpenFailed(mapped.Value);
            EmitExecuteComplete(0, FirstErrorObject, AdoEventStatus.ErrorsOccurred, sourceCommand, recordset);
            return CallResult.Fail(mapped.Value.ComFailure);
        }

        if (outcome.LastIdentity is long id)
        {
            session.LastIdentity = (int)id;
        }
        int affected = outcome.PreservesRecordsAffected ? 0 : outcome.RecordsAffected;
        recordset.OnActionOpenSucceeded();
        ClearErrors();
        EmitExecuteComplete(affected, null, AdoEventStatus.Ok, sourceCommand, recordset);
        return CallResult.Nothing;
    }

    private static LockWaitPolicy RemainingExternalLockWait(long waitStart, double budgetMs)
    {
        double remainingMs = budgetMs - ElapsedMs(waitStart);
        if (remainingMs <= 0)
        {
            return LockWaitPolicy.NoWait;
        }
        int delayMs = Math.Max(1, (int)LockWaitPolicy.Default.Delay.TotalMilliseconds);
        int retries = Math.Clamp((int)Math.Ceiling(remainingMs / delayMs), 1, LockWaitPolicy.Default.Retries);
        return new LockWaitPolicy(retries, LockWaitPolicy.Default.Delay);
    }

    private bool TryPrepareAdoUpdateLocks(
        AdoOpenSession session,
        BoundAction plan,
        IReadOnlyList<NativeVariant?>? values,
        LockWaitPolicy waitPolicy,
        bool noRecords,
        CommandObject? explicitCommand,
        out List<ulong>? acquiredPages,
        out CallResult? failure)
    {
        failure = null;
        if (TryAcquireAdoUpdateExternalPages(session, plan, values, waitPolicy, out acquiredPages, out MappedProviderError? lockErr))
        {
            return true;
        }
        SetProviderError(lockErr!.Value.ErrorEntry);
        EmitFailedExecuteComplete(noRecords, explicitCommand);
        failure = CallResult.Fail(lockErr.Value.ComFailure);
        return false;
    }

    private static void SettleAdoUpdateExternalLocks(
        AdoOpenSession session,
        List<ulong>? acquiredPages,
        bool succeeded)
    {
        if (acquiredPages is not { Count: > 0 })
        {
            return;
        }
        if (succeeded && session.Transactions.Depth > 0)
        {
            foreach (ulong page in acquiredPages)
            {
                session.TrackTxnExternalPageLock(page);
            }
            return;
        }
        for (int i = acquiredPages.Count - 1; i >= 0; i--)
        {
            session.Core.ReleaseExternalPageLock(acquiredPages[i]);
        }
    }

    private sealed class AdoUpdatePredicateRow(IRecordCursor reader, IReadOnlyList<NativeVariant?>? parameters) : IExpressionRow
    {
        private const int ParameterSlot0 = 1 << 20; // Matches CalcDb.Sql.BoundSelect.ParameterSlot0.

        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot)
        {
            int index = slot - ParameterSlot0;
            return parameters is not null && (uint)index < (uint)parameters.Count && parameters[index] is { } value
                ? value
                : default;
        }
    }

    /// <summary>
    /// True only for format/action-kind pairs with retained ACE 3317 SQL CHECK records:
    /// ACCDB INSERT ... VALUES / INSERT ... SELECT / UPDATE and MDB INSERT ... VALUES
    /// (r-oledb-odbc/error-record-channels #142-152, r-q30-sql-check/mdb-viol-ado-exec #28-39,
    /// r-q30-sql-check/upd-viol-ado-exec #29-40, r-q31-sql-check-2/multi-ins-ado-exec #32-43).
    /// </summary>
    internal static bool IsRecordedAdoCheckActionKind(bool isMdb, ActionKind kind) => isMdb
        ? kind == ActionKind.InsertValues
        : kind is ActionKind.InsertValues or ActionKind.InsertSelect or ActionKind.Update;

    /// <summary>
    /// True only when an ACE 3316 failure came from ad-hoc <c>Connection.Execute</c> violating a field-level
    /// <c>ValidationRule</c> with <c>ValidationText</c>:
    /// <list type="bullet">
    /// <item><c>INSERT ... VALUES</c> (<c>evidence/r-q42-field-rule-and/azl-false-order-accdb</c>, <c>azl-false-order-mdb</c> call 51;
    /// <c>rule-*</c> calls 741–744), or</item>
    /// <item>depth-0 single-table <c>UPDATE ... WHERE ...</c> on a non-AutoNumber table (<c>evidence/r-q42-field-rule-and/rule-*</c> call 745).</item>
    /// </list>
    /// </summary>
    private static bool IsRecordedAdoFieldValidationRuleViolation(
        AdoOpenSession session,
        TableEditContext? editContext,
        ActionShape? shape,
        string message,
        bool allowAdoConnectionExecute)
    {
        if (!allowAdoConnectionExecute || editContext is null || shape is not { } s)
        {
            return false;
        }
        bool allowedAction = s.Kind == ActionKind.InsertValues
            || (s.Kind == ActionKind.Update
                && s.IsSingleRowPkEqualityWhere
                && !s.IsJoinedUpdate
                && session.Transactions.Depth == 0
                && editContext.Semantics.AutoNumber is null);
        if (!allowedAction)
        {
            return false;
        }
        if (editContext.Semantics.TableRule?.ValidationText is { } tableText
            && string.Equals(message, tableText, StringComparison.Ordinal))
        {
            return false;
        }
        foreach (ColumnSemantics col in editContext.Semantics.Columns)
        {
            if (col.Rule?.ValidationText is { } fieldText
                && string.Equals(message, fieldText, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True only when an ACE 3317 failure came from ad-hoc <c>Connection.Execute</c> at depth 0 on a non-AutoNumber
    /// table for single-table <c>INSERT ... VALUES</c>, <c>INSERT ... SELECT</c>, or <c>UPDATE</c> violating a
    /// textless field-level <c>ValidationRule</c> (<c>evidence/r-q42-field-rule-and/rule-*</c> calls 428–625;
    /// <c>multirow-accdb</c>, <c>multirow-mdb</c> calls 47, 88).
    /// </summary>
    private static bool IsRecordedAdoTextlessFieldValidationRuleViolation(
        AdoOpenSession session,
        TableEditContext? editContext,
        ActionShape? shape,
        string message,
        bool allowAdoConnectionExecute)
    {
        if (!allowAdoConnectionExecute
            || editContext is null
            || shape is not { } s
            || session.Transactions.Depth != 0
            || editContext.Semantics.AutoNumber is not null
            || s.IsJoinedUpdate
            || s.Kind is not (ActionKind.InsertValues or ActionKind.InsertSelect or ActionKind.Update))
        {
            return false;
        }
        foreach (ColumnSemantics col in editContext.Semantics.Columns)
        {
            if (col.Rule is { ValidationText: null } rule)
            {
                string expected = $"One or more values are prohibited by the validation rule '{rule.Quoted}' set for '{col.QualifiedName}'. Enter a value that the expression for this field can accept.";
                if (string.Equals(message, expected, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static ActionShape? ParseActionShape(string sql, TableEditContext? editContext)
    {
        using ActionSyntax? parsed = ActionParser.Parse(sql, out _);
        return parsed is null
            ? null
            : new ActionShape(parsed.Kind, IsSingleRowPrimaryKeyEqualityWhere(editContext, parsed.Where), parsed.UpdateFrom is not null);
    }

    private static bool IsSingleRowPrimaryKeyEqualityWhere(TableEditContext? editContext, Fragment? where)
    {
        if (editContext is null || where?.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { } left, Right: { } right })
        {
            return false;
        }
        IndexCheck? pk = null;
        byte pkType = FormatDescriptor.Jet4Family.IndexDescriptor.PrimaryKeyType;
        foreach (IndexCheck idx in editContext.Semantics.Indexes)
        {
            if (idx.Logical.IndexType == pkType)
            {
                if (pk is not null || idx.Columns.Count != 1)
                {
                    return false;
                }
                pk = idx;
            }
        }
        if (pk is null)
        {
            return false;
        }
        string pkName = pk.Columns[0].Name;
        static bool IsNonNullLiteral(SyntaxNode node) =>
            node.Kind == SyntaxKind.Literal && node.Value.Type != VarType.Null;
        static bool MatchesPk(SyntaxNode node, string pkCol) =>
            node.Kind == SyntaxKind.Name && string.Equals(node.Text, pkCol, StringComparison.OrdinalIgnoreCase);
        return (MatchesPk(left, pkName) && IsNonNullLiteral(right))
            || (MatchesPk(right, pkName) && IsNonNullLiteral(left));
    }

    /// <summary>
    /// True only when an ACE 3317 failure came from ad-hoc <c>Connection.Execute</c> violating a SQL <c>CHECK</c>
    /// constraint (not a textless field/table ValidationRule).
    /// </summary>
    private static bool IsRecordedAdoCheckViolation(
        TableEditContext? editContext,
        string message,
        bool allowAdoConnectionExecute)
    {
        if (!allowAdoConnectionExecute || editContext is null || editContext.Semantics.CheckConstraints.Count == 0)
        {
            return false;
        }
        string tableName = editContext.Semantics.TableName;
        foreach (BoundCheckConstraint check in editContext.Semantics.CheckConstraints)
        {
            string expected = $"One or more values are prohibited by the validation rule '{check.Name}' set for '{tableName}'. Enter a value that the expression for this field can accept.";
            if (string.Equals(message, expected, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Validate a ByRef <c>RecordsAffected</c> argument before executing an action statement so an unrecorded ByRef
    /// type refuses without modifying the database.
    /// </summary>
    private static Failure? ValidateRecordsAffected(nint arg)
    {
        if (arg == 0)
        {
            return null;
        }
        NativeVariant* v = (NativeVariant*)arg;
        if ((v->Vt & (ushort)VarType.ByRef) == 0)
        {
            return null;
        }
        VarType baseVt = (VarType)(v->Vt & ~(ushort)VarType.ByRef);
        return baseVt is VarType.Variant or VarType.I4 or VarType.Bstr
            ? null
            : Failure.NotImplemented($"Connection.Execute RecordsAffected ByRef of {baseVt} (not recorded)");
    }

    /// <summary>
    /// Write <paramref name="count"/> back to a ByRef <c>RecordsAffected</c> argument on success only
    /// (r-ops/byref-ado-execute-records-affected, r-q2-ado-misc/ado-recordsaffected-byref,
    /// r-q2-wire/byref-ado-records-affected-counts). By-value arguments are left untouched.
    /// </summary>
    private static Failure? WriteRecordsAffected(nint arg, int count)
    {
        if (ValidateRecordsAffected(arg) is { } fail)
        {
            return fail;
        }
        if (arg == 0)
        {
            return null;
        }
        NativeVariant* v = (NativeVariant*)arg;
        if ((v->Vt & (ushort)VarType.ByRef) == 0)
        {
            return null;
        }
        VarType baseVt = (VarType)(v->Vt & ~(ushort)VarType.ByRef);
        switch (baseVt)
        {
            case VarType.Variant:
                {
                    NativeVariant* target = (NativeVariant*)v->Pointer;
                    OleAut.VariantClear(target);
                    target->Vt = (ushort)VarType.I4;
                    *(int*)&target->Int64 = count;
                    return null;
                }
            case VarType.I4:
                *(int*)v->Pointer = count;
                return null;
            case VarType.Bstr:
                {
                    nint* pBstr = (nint*)v->Pointer;
                    if (*pBstr != 0)
                    {
                        Bstrs.Free(*pBstr);
                    }
                    string s = count.ToString(CultureInfo.InvariantCulture);
                    *pBstr = Bstrs.FromUnits(s.Length, s, static (dest, src) => src.AsSpan().CopyTo(dest));
                    return null;
                }
            default:
                return Failure.NotImplemented($"Connection.Execute RecordsAffected ByRef of {baseVt} (not recorded)");
        }
    }

    private CallResult FailAceOpen(
        string? openText,
        bool persistSecurityInfo,
        int scode,
        string description,
        int helpContext,
        string sqlState,
        int nativeError,
        bool emitConnectComplete = true,
        bool stripExtendedProperties = false)
    {
        UpdateStateAfterFailedOpen(openText, persistSecurityInfo, stripExtendedProperties);
        ErrorsCollection.Replace(new AdoErrorEntry(scode, AceEngineSource, description, "", helpContext, sqlState, nativeError));
        if (emitConnectComplete)
        {
            // r-q2-ado-misc/ado-events-connection-lifecycle #63-65: failed Open delivers ConnectComplete with pError=null and adStatus=adStatusErrorsOccurred (2).
            AdoEvents.ConnectComplete(_events, null, AdoEventStatus.ErrorsOccurred, this);
        }
        return CallResult.Fail(AceOpenFailure(scode, description, helpContext));
    }

    private CallResult FailProviderOpen(string? openText, bool persistSecurityInfo, int scode, string description, bool emitConnectComplete = true)
    {
        UpdateStateAfterFailedOpen(openText, persistSecurityInfo, stripExtendedProperties: false);
        ErrorsCollection.Replace(new AdoErrorEntry(scode, ProviderSource, description, "", ProviderHelpContext, "", scode));
        if (emitConnectComplete)
        {
            AdoEvents.ConnectComplete(_events, null, AdoEventStatus.ErrorsOccurred, this);
        }
        return CallResult.Fail(ProviderFailure(scode, description, Decl.Iid));
    }

    private void UpdateStateAfterFailedOpen(string? openText, bool persistSecurityInfo, bool stripExtendedProperties = false)
    {
        int closedMode = _mode == 0 ? 16 : _mode;
        _properties?.MarkStale(() => AceProperties.CreateClosed(closedMode), nextNamedOnlySlots: BuildClosedNamedOnlySlots);
        _unrecordedFailedOpenModeStringPending = false;
        if (openText is not null)
        {
            bool wasUnset = _connectionString is null;
            _connectionString = FormatFailedConnectionString(openText, persistSecurityInfo, stripExtendedProperties);
            _failedOpenModeRefreshPending = false;
            _connectionStringFromFailedOpen = wasUnset;
        }
        else if (!string.IsNullOrEmpty(_connectionString))
        {
            _connectionString = FormatFailedConnectionString(_connectionString, persistSecurityInfo, stripExtendedProperties);
            _failedOpenModeRefreshPending = false;
        }
        else
        {
            _connectionString = null;
            _failedOpenModeRefreshPending = _mode != 0;
            _connectionStringFromFailedOpen = false;
        }
    }

    private static string FormatFailedConnectionString(string raw, bool persistSecurityInfo, bool stripExtendedProperties = false)
    {
        string trimmed = raw.Trim();
        ConnectionText parsed = ConnectionText.Parse(trimmed);
        bool stripPassword = !persistSecurityInfo
            && parsed.Keys.Any(k => k.HasEquals && string.Equals(k.Key, "Password", StringComparison.OrdinalIgnoreCase));
        bool stripExtended = stripExtendedProperties
            && parsed.Keys.Any(k => k.HasEquals && string.Equals(k.Key, "Extended Properties", StringComparison.OrdinalIgnoreCase));
        if (stripPassword || stripExtended)
        {
            var sb = new StringBuilder();
            foreach (ConnectionKey k in parsed.Keys)
            {
                if (k.HasEquals
                    && ((stripPassword && string.Equals(k.Key, "Password", StringComparison.OrdinalIgnoreCase))
                        || (stripExtended && string.Equals(k.Key, "Extended Properties", StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }
                sb.Append(k.HasEquals ? $"{k.Key}={k.Raw};" : $"{k.Key};");
            }
            return sb.ToString();
        }
        return trimmed.EndsWith(';') ? trimmed : trimmed + ";";
    }

    /// <summary>
    /// Pre-open composed ConnectionString without trailing ';' (r-ado-1b/conn-open-args oe and of):
    /// Provider=...;Data Source=...;Mode=... when the Connection was configured via Provider/Properties/Mode.
    /// </summary>
    private bool TryComposePreOpenConnectionStringIfUnset(string providerName)
    {
        if (!string.IsNullOrEmpty(_connectionString))
        {
            return true;
        }
        var parts = new List<string> { $"Provider={providerName}" };
        if (_properties is not null)
        {
            foreach (PropertySlot slot in _properties.ReadSlotsForOpen())
            {
                if (slot.Descriptor.Name == "Data Source")
                {
                    string ds = ReadText(slot.Value);
                    if (!string.IsNullOrEmpty(ds))
                    {
                        parts.Add($"Data Source={ds}");
                    }
                    break;
                }
            }
        }
        if (_mode != 0)
        {
            if (TryFormatMode(_mode) is not { } modeName)
            {
                return false;
            }
            parts.Add($"Mode={modeName}");
        }
        _connectionString = string.Join(';', parts);
        return true;
    }

    private CallResult BuildOpenConnectionString(
        string providerName,
        string dataSource,
        int mode,
        int engineType,
        int lockingMode,
        IReadOnlyDictionary<string, OwnedVariant> init)
    {
        if (ReadInt32(init["OLE DB Services"], -6) != -6)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoOpenConnectionStringOleDbServices",
                "Connection.ConnectionString while open with non-default OLE DB Services is not recorded (evidence/r-oledb-odbc/act-services-variants reads ConnectionString while closed only)"));
        }
        if (TryFormatMode(mode) is not { } modeName)
        {
            return NotImplemented($"Connection.ConnectionString while open with Mode={mode} (not asked)");
        }
        if (dataSource.IndexOfAny([';', '"', '\'']) >= 0)
        {
            return NotImplemented("Connection.ConnectionString while open with Data Source containing ';', '\"', or '\\'' (quoting not asked)");
        }
        foreach (string quotedKey in new[]
        {
            "Jet OLEDB:System database",
            "Jet OLEDB:Registry Path",
            "Jet OLEDB:Database Password",
            "Jet OLEDB:New Database Password",
        })
        {
            if (ReadText(init[quotedKey]).Length > 0)
            {
                return NotImplemented($"Connection.ConnectionString while open with non-empty '{quotedKey}' (quoting not asked)");
            }
        }

        static string FormatBool(IReadOnlyDictionary<string, OwnedVariant> d, string name) =>
            ReadBool(d[name], false) ? "True" : "False";

        return Text(string.Create(CultureInfo.InvariantCulture,
            $"Provider={providerName};" +
            $"User ID=Admin;" +
            $"Data Source={dataSource};" +
            $"Mode={modeName};" +
            $"Jet OLEDB:System database=\"\";" +
            $"Jet OLEDB:Registry Path=\"\";" +
            $"Jet OLEDB:Database Password=\"\";" +
            $"Jet OLEDB:Engine Type={engineType};" +
            $"Jet OLEDB:Database Locking Mode={lockingMode};" +
            $"Jet OLEDB:Global Partial Bulk Ops={ReadInt32(init["Jet OLEDB:Global Partial Bulk Ops"], 2)};" +
            $"Jet OLEDB:Global Bulk Transactions={ReadInt32(init["Jet OLEDB:Global Bulk Transactions"], 1)};" +
            $"Jet OLEDB:New Database Password=\"\";" +
            $"Jet OLEDB:Create System Database={FormatBool(init, "Jet OLEDB:Create System Database")};" +
            $"Jet OLEDB:Encrypt Database={FormatBool(init, "Jet OLEDB:Encrypt Database")};" +
            $"Jet OLEDB:Don't Copy Locale on Compact={FormatBool(init, "Jet OLEDB:Don't Copy Locale on Compact")};" +
            $"Jet OLEDB:Compact Without Replica Repair={FormatBool(init, "Jet OLEDB:Compact Without Replica Repair")};" +
            $"Jet OLEDB:SFP={FormatBool(init, "Jet OLEDB:SFP")};" +
            $"Jet OLEDB:Support Complex Data={FormatBool(init, "Jet OLEDB:Support Complex Data")};" +
            $"Jet OLEDB:Bypass UserInfo Validation={FormatBool(init, "Jet OLEDB:Bypass UserInfo Validation")};" +
            $"Jet OLEDB:Limited DB Caching={FormatBool(init, "Jet OLEDB:Limited DB Caching")};" +
            $"Jet OLEDB:Bypass ChoiceField Validation={FormatBool(init, "Jet OLEDB:Bypass ChoiceField Validation")};"));
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool TryParseMode(string raw, out int mode)
    {
        if (string.Equals(raw.Trim(), "Read", StringComparison.Ordinal))
        {
            mode = 1;
            return true;
        }
        mode = 0;
        return false;
    }

    private static string? TryFormatMode(int mode) => mode switch
    {
        1 => "Read",
        16 => "Share Deny None",
        _ => null,
    };

    private static OwnedVariant? ParseInitPropertyValue(int dataType, string text)
    {
        switch (dataType)
        {
            case 8:
                return OwnedVariant.FromText(text);
            case 2:
                return short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out short i2)
                    ? OwnedVariant.FromInt16(i2) : null;
            case 3:
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i4)
                    ? OwnedVariant.FromInt32(i4) : null;
            case 20:
                return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i8)
                    ? OwnedVariant.FromInt64(i8) : null;
            case 11:
                if (string.Equals(text, "True", StringComparison.Ordinal))
                {
                    return OwnedVariant.FromBoolean(true);
                }
                if (string.Equals(text, "False", StringComparison.Ordinal))
                {
                    return OwnedVariant.FromBoolean(false);
                }
                return null;
            default:
                return null;
        }
    }

    private static void SetInitValue(Dictionary<string, OwnedVariant> map, string key, OwnedVariant value)
    {
        if (map.TryGetValue(key, out OwnedVariant? previous))
        {
            previous.Dispose();
        }
        map[key] = value;
    }

    private static bool? TryClassifyIsAceHeader(string fullPath)
    {
        if (SessionFile.Open(fullPath, Admission.SharedReadOnly, out _) is not { } peekFile)
        {
            return null;
        }
        using (peekFile)
        {
            byte[] header = new byte[4096];
            if (peekFile.GetExtent() < (ulong)header.Length
                || peekFile.ReadAt(0, header).Status != TransferStatus.Complete)
            {
                return null;
            }
            return ProfileSelector.Select(header, out FileProfile? profile) == ProfileRefusal.None && profile is not null
                ? profile.IsAce
                : null;
        }
    }

    private static AsyncOpenOutcome BuildSharedHolderConflictOutcome(
        bool isAccdb,
        string lockUser,
        string lockMachine,
        bool persistSecurityInfo) =>
        new()
        {
            Kind = AsyncOpenOutcomeKind.FailAce,
            PersistSecurityInfo = persistSecurityInfo,
            Scode = HResultFail,
            Description = isAccdb
                ? $"You attempted to open a database that is already opened by user '{lockUser}' on machine '{lockMachine}'. Try again when the database is available."
                : "Could not use ''; file already in use.",
            HelpContext = 5003045,
            SqlState = "3045",
            NativeError = isAccdb ? -534643712 : -67044352,
        };

    private static AsyncOpenOutcome BuildExclusiveConflictOutcome(
        string dataSource,
        string fullPath,
        bool exclusive,
        bool shareDenyWrite,
        bool readOnly,
        bool persistSecurityInfo,
        EngineKind holderKind,
        bool holderExclusive,
        bool holderReadOnly,
        FileFormat? conflictFormat)
    {
        if (holderKind == EngineKind.Dao && holderExclusive && !holderReadOnly && !exclusive && !shareDenyWrite && !readOnly)
        {
            bool isAceConflict = conflictFormat != FileFormat.Jet4;
            return new AsyncOpenOutcome
            {
                Kind = AsyncOpenOutcomeKind.FailAce,
                PersistSecurityInfo = persistSecurityInfo,
                Scode = HResultFail,
                Description = isAceConflict ? $"Could not use '{dataSource}'; file already in use." : "Could not use ''; file already in use.",
                HelpContext = 5003045,
                SqlState = "3045",
                NativeError = isAceConflict ? -534643712 : -67044352,
            };
        }
        if (holderKind == EngineKind.Dao
            && !holderExclusive
            && !holderReadOnly
            && (exclusive || shareDenyWrite)
            && LockFile.TryReadActiveSharedHolder(fullPath, out string? lockUser, out string? lockMachine))
        {
            // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1
            // calls b:70, b:92 ACCDB; b:176, b:198 Jet 4 MDB): ADO Mode=12 or Mode=8 against an active
            // DAO shared RW holder fails 0x80004005 (helpContext=5003045, IID_IDBInitialize).
            bool isAccdb = conflictFormat != FileFormat.Jet4;
            return BuildSharedHolderConflictOutcome(isAccdb, lockUser!, lockMachine!, persistSecurityInfo);
        }
        return new AsyncOpenOutcome
        {
            Kind = AsyncOpenOutcomeKind.Refusal,
            Refusal = Failure.NotImplemented(exclusive || shareDenyWrite
                ? $"Connection.Open with Mode={(shareDenyWrite ? 8 : 12)} while the file is already open in this process (conflict not recorded)"
                : "Connection.Open while the file is already open exclusively in this process (conflict not recorded)"),
        };
    }

    private static void DisposeValues(Dictionary<string, OwnedVariant> map)
    {
        foreach (OwnedVariant value in map.Values)
        {
            value.Dispose();
        }
        map.Clear();
    }

    private static unsafe string ReadText(OwnedVariant variant) =>
        variant.Type == VarType.Bstr ? Args.Text((nint)variant.Pointer) ?? "" : "";

    private static unsafe int ReadInt32(OwnedVariant variant, int fallback) =>
        variant.Type switch
        {
            VarType.I4 => (int)variant.Pointer->Int64,
            VarType.I2 => (short)variant.Pointer->Int64,
            _ => fallback,
        };

    private static unsafe bool ReadBool(OwnedVariant variant, bool fallback) =>
        variant.Type == VarType.Bool ? (short)variant.Pointer->Int64 != 0 : fallback;

    protected override void OnFinalRelease()
    {
        // Dispose the STA dispatcher first so no queued or cancel-time events fire during teardown.
        DisposeStaDispatcher();
        _pendingAsyncConnectFailure = null;
        _pendingAsyncExecuteFailure = null;
        if (_asyncExecute is { } activeExec)
        {
            try
            {
                activeExec.Cancel(out _);
            }
            catch
            {
                // OnFinalRelease is invoked across [UnmanagedCallersOnly] IUnknown::Release and must never throw.
            }
            _asyncExecute = null;
        }
        IConnectionAsyncOperation[] asyncRecordsets;
        lock (_activeAsyncRecordsets)
        {
            asyncRecordsets = _activeAsyncRecordsets.Count > 0 ? [.. _activeAsyncRecordsets] : [];
        }
        foreach (IConnectionAsyncOperation op in asyncRecordsets)
        {
            try
            {
                op.Cancel(out _);
            }
            catch
            {
                // OnFinalRelease is invoked across [UnmanagedCallersOnly] IUnknown::Release and must never throw.
            }
        }
        if (_asyncConnect is { } pendingConnect)
        {
            _asyncConnect = null;
            AdoAsyncTestHooks.ReleaseIfPaused();
            try
            {
                AsyncOpenOutcome outcome = pendingConnect.Task.GetAwaiter().GetResult();
                if (outcome.Shared is { } shared)
                {
                    AdoFilePool.CancelAcquire(shared);
                }
            }
            catch
            {
                // Never propagate a faulted background open task across native IUnknown::Release.
            }
            finally
            {
                DisposeValues(pendingConnect.Request.InitValues);
            }
        }
        _session?.CloseOnFinalRelease();
        _session = null;
        _errors?.Release();
        _properties?.Release();
        base.OnFinalRelease();
    }

    private static bool HasNonDefaultOleDbServices(AdoOpenSession session) =>
        ReadInt32(session.OpenInitValues["OLE DB Services"], -6) != -6;

    private static bool TryAcquireAdoUpdateExternalPages(
        AdoOpenSession session,
        BoundAction plan,
        IReadOnlyList<NativeVariant?>? values,
        LockWaitPolicy waitPolicy,
        out List<ulong>? acquiredPages,
        out MappedProviderError? lockError)
    {
        acquiredPages = null;
        lockError = null;
        if (session.ReadOnly
            || !session.Core.HasExternalLockFile
            || plan.Kind != ActionKind.Update
            || plan.UpdateSelect is not null
            || session.Sql.IsLinkedTargetTable(plan.TargetTable))
        {
            return true;
        }
        if (plan.Parameters.Count > 0 && (values is null || values.Count < plan.Parameters.Count))
        {
            return true;
        }

        HashSet<ulong> targetPages = [];
        using (TableCursor? cursor = session.Sql.OpenCursor(plan.TargetTable, out _))
        {
            if (cursor is null)
            {
                return true;
            }
            AdoUpdatePredicateRow? rowAdapter = plan.Where is not null ? new AdoUpdatePredicateRow(cursor, values) : null;
            using ExpressionEvaluator? whereEval = plan.Where?.CreateEvaluator();
            for (MoveOutcome step = cursor.MoveFirst(); step == MoveOutcome.Moved; step = cursor.MoveNext())
            {
                if (whereEval is not null)
                {
                    RowTest verdict = whereEval.Test(rowAdapter!);
                    if (verdict == RowTest.Failed)
                    {
                        // Defer expression/subquery failures to ActionExecutor.Execute.
                        return true;
                    }
                    if (verdict == RowTest.NoMatch)
                    {
                        continue;
                    }
                }
                if (cursor.CurrentRow is { } current)
                {
                    targetPages.Add(current.Page);
                }
            }
        }

        if (targetPages.Count == 0)
        {
            return true;
        }

        List<ulong> sortedPages = [.. targetPages];
        sortedPages.Sort();
        List<ulong> held = new(sortedPages.Count);
        foreach (ulong page in sortedPages)
        {
            // In-process contention is handled by ActionExecutor / FileSessionCoordinator so DAO vs ADO
            // attribution (3260 vs 3218; evidence/r-txn-1/local-dao-ado-two-rows) stays exact.
            // In explicit page-locking mode (Mode = 0), let ADO-vs-ADO OS page locks surface peer user/machine
            // identically to cross-process (r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb).
            EngineKind? inProcessDeferKind = session.LockingMode == 0 ? EngineKind.Dao : null;
            if (session.Core.IsExternalPageLockHeldInProcessByOther(page, inProcessDeferKind))
            {
                for (int i = held.Count - 1; i >= 0; i--)
                {
                    session.Core.ReleaseExternalPageLock(held[i]);
                }
                return true;
            }
            if (!session.Core.TryAcquireExternalPageLock(page, waitPolicy, out string holderUser, out string holderMachine, out ExternalPageLockConflict pageConflict))
            {
                for (int i = held.Count - 1; i >= 0; i--)
                {
                    session.Core.ReleaseExternalPageLock(held[i]);
                }
                if (session.Core.IsExternalPageLockHeldInProcessByOther(page, inProcessDeferKind))
                {
                    return true;
                }
                // evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb (9e1e971ea2.a1
                // calls b:23, b:160) & evidence/r-q103-ready-gate/lock-xproc-3proc-slots-and-ado-dao-interop-accdb-mdb
                // (312b016bb8.a1 calls b:109..110, b:282..283): when the database's active locking mode is page-level
                // (established by DAO or ADO Mode = 0), cross-process page-lock conflict on ADO Connection.Execute UPDATE
                // reports peer user & machine on 0x80004005 / 5003218 / IID_ICommand;
                // evidence/r-q2-ado-misc/results-timeout-lock-wait (2e260b57a7.a1 calls 14-58),
                // evidence/r-q2-ado-misc/async-lock-wait-cancel (fbc13f5702.a1 calls 14-33),
                // evidence/r-oledb-odbc/txn-two-process (5e012e129f.a1 calls b:13-24):
                // when an ADO row-level opener established row-locking mode on the database, Execute UPDATE reports
                // bare "Could not update; currently locked." on 0x80004005 / 5003218 / IID_ICommand.
                lockError = pageConflict == ExternalPageLockConflict.PageLocked
                    && !session.Core.IsDatabaseRowLockModeActive()
                    ? AdoSqlErrors.CurrentlyLockedOnCommandByUser(holderUser, holderMachine)
                    : AdoSqlErrors.CurrentlyLockedOnCommand(session: null);
                return false;
            }
            held.Add(page);
        }

        ulong[] refreshTargets = new ulong[held.Count + 1];
        refreshTargets[0] = 0UL;
        for (int i = 0; i < held.Count; i++)
        {
            refreshTargets[i + 1] = held[i];
        }
        try
        {
            session.Core.RefreshExternallyModifiedPages(refreshTargets);
        }
        catch
        {
            for (int i = held.Count - 1; i >= 0; i--)
            {
                session.Core.ReleaseExternalPageLock(held[i]);
            }
            throw;
        }
        acquiredPages = held;
        return true;
    }
}

/// <summary>ADO DataTypeEnum values and the VARTYPE a value of each is held in (II-02 values; ADO-PARAM, ADO-PROPS).</summary>
internal static class AdoValues
{
    /// <summary>The VARTYPE of a DataTypeEnum value, for the types the records exercise; null for the others.</summary>
    public static VarType? VarTypeOf(int dataType) => dataType switch
    {
        2 => VarType.I2, // adSmallInt
        3 => VarType.I4, // adInteger
        4 => VarType.R4, // adSingle
        5 => VarType.R8, // adDouble
        6 => VarType.Currency, // adCurrency
        7 => VarType.Date, // adDate
        8 => VarType.Bstr, // adBSTR
        11 => VarType.Bool, // adBoolean
        14 or 131 => VarType.Decimal, // adDecimal, adNumeric
        17 => VarType.UI1, // adUnsignedTinyInt
        20 => VarType.I8, // adBigInt
        72 => VarType.Bstr, // adGUID
        // evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb 8045641c6c.a1 calls 58, 86, 100, 114, 128:
        // adChar(129), adWChar(130), and adVarChar(200) convert Parameter.Value to VT_BSTR alongside adVarWChar(202)/adLongVarWChar(203).
        129 or 130 => VarType.Bstr, // adChar, adWChar
        135 => VarType.Date, // adDBTimeStamp (r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb #189/#209/#215)
        200 or 202 or 203 => VarType.Bstr, // adVarChar, adVarWChar, adLongVarWChar
        _ => null,
    };
}

internal static partial class ProviderProbeNative
{
    [System.Runtime.InteropServices.LibraryImport("ole32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    public static partial int CLSIDFromProgID(string lpszProgID, out Guid pclsid);
}
