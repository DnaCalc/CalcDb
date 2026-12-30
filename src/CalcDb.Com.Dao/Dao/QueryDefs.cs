using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Foundation;
using CalcDb.Format;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Sql.Spill;

namespace CalcDb.Com.Dao;

internal enum QueryDefMode
{
    Saved,
    Draft,
    Temporary,
}

/// <summary>
/// A DAO QueryDef (II-06 §§8–11; R-CAT-1 CAT-Q, R-DAO-1 DAO-QUERY, W-07/saved-definition): saved (read from its
/// catalog row and MSysQueries role rows, or created via <c>Database.CreateQueryDef(name, sql)</c> /
/// <c>QueryDefs.Append</c>), draft (<c>CreateQueryDef()</c> before <c>Append</c>), or temporary
/// (<c>CreateQueryDef("", sql)</c>, <c>#Temporary QueryDef#</c>, writing no bytes). One class serves all three states
/// so <c>QueryDefs.Append(draft)</c> transitions the same COM instance in place (<c>r-cat-1/temporary-querydef</c>,
/// <c>r-dao-1-err-1/draft-querydef</c>).
/// </summary>
internal sealed unsafe class QueryDefObject : DaoObject
{
    public const string TemporaryName = "#Temporary QueryDef#";

    private static readonly InterfaceDecl Decl = DaoTypes.QueryDef;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, q => Text(q.CurrentName)))
        .Put("Name", (self, args) => { nint value = args[^1]; return Live(self, q => q.PutName(value)); })
        .Get("Type", (self, args) => Live(self, q => q.ReadType()))
        .Get("SQL", (self, args) => Live(self, q => q.Sql()))
        .Put("SQL", (self, args) => { nint value = args[^1]; return Live(self, q => q.PutSql(value)); })
        .Get("Connect", (self, args) => Live(self, q => Text(q.CurrentConnect)))
        .Put("Connect", (self, args) => { nint value = args[^1]; return Live(self, q => q.PutConnect(value)); })
        .Get("ReturnsRecords", (self, args) => Live(self, q => Bool(true)))
        .Put("ReturnsRecords", (self, args) => { nint value = args[^1]; return Live(self, q => q.PutReturnsRecords(value)); })
        .Get("Updatable", (self, args) => Live(self, q => q.Database.InheritedWritable
            ? DatabaseObject.InheritedWriteRefusal("QueryDef.Updatable")
            : Bool(!q.Database.ReadOnly)))
        .Get("DateCreated", (self, args) => Live(self, q => q._query is { } s ? CatalogDates.Date(s.Entry.DateCreateBits) : CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefDraftDate", "DateCreated on an unsaved QueryDef"))))
        .Get("LastUpdated", (self, args) => Live(self, q => q._query is { } s ? CatalogDates.Date(s.Entry.DateUpdateBits) : CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefDraftDate", "LastUpdated on an unsaved QueryDef"))))
        .Get("ODBCTimeout", (self, args) => Live(self, q => q.StoredOr("ODBCTimeout", Int16(60))))
        .Get("MaxRecords", (self, args) => Live(self, q => q._mode == QueryDefMode.Temporary ? Int32(q._temporaryMaxRecords ?? 0) : q.StoredOr("MaxRecords", Int32(0))))
        .Put("MaxRecords", (self, args) => { nint value = args[^1]; return Live(self, q => q.PutMaxRecords(value)); })
        .Get("RecordsAffected", (self, args) => Live(self, q => Int32(q._recordsAffected)))
        .Get("StillExecuting", (self, args) => Live(self, q => q.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("CacheSize", (self, args) => Live(self, q => q.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("Prepare", (self, args) => Live(self, q => q.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("hStmt", (self, args) => Live(self, q => q.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("Parameters", (self, args) => Live(self, q => q.ParametersCollectionResult()))
        .Get("Fields", (self, args) => Live(self, q => q.FieldsCollection()))
        .Get("Properties", (self, args) => Live(self, q => q.PropertiesCollection()))
        .Method("CreateProperty", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint type = args.Length > 1 ? args[1] : 0;
            nint value = args.Length > 2 ? args[2] : 0;
            nint ddl = args.Length > 3 ? args[3] : 0;
            return Live(self, q => PropertyObject.CreateDraft(q.Engine, q.Source, name, type, value, ddl));
        })
        .Method("OpenRecordset", (self, args) => { nint type = args.Length > 0 ? args[0] : 0, options = args.Length > 1 ? args[1] : 0, lockEdit = args.Length > 2 ? args[2] : 0; return Live(self, q => q.OpenRecordset(type, options, lockEdit)); })
        .Method("Execute", (self, args) => { nint options = args.Length > 0 ? args[0] : 0; return Live(self, q => q.Execute(options)); })
        .Method("Close", (self, args) => Live(self, q => CallResult.Nothing));

    private readonly DatabaseObject _database;
    private DefinitionCollection? _owner;
    private QueryDefMode _mode;
    private SavedQuery? _query;
    private PropertyMap? _stored;
    private string? _storedFailure;
    private string _draftName = "";
    private string _rawSql = "";
    private string _connect = "";
    private bool _deleted;
    private int? _sessionTypeOverride;
    private string? _savedSqlOverride;
    private DefinitionCollection? _parameters;
    private QueryFieldsObject? _fields;
    private DefinitionCollection? _emptyFields;
    private PropertiesObject? _properties;
    private BoundSelect? _plan;
    private PreboundSelectMetadata? _planMetadata;
    private SelectRecordsetObject.PlanRef? _planRef;
    private bool _planIsIdentitySql;
    private BoundAction? _action;
    private IReadOnlyList<ResultColumn>? _fieldSnapshot;
    private bool?[]? _fieldSnapshotUpdatable;
    private IReadOnlyList<UnresolvedQueryColumn>? _unresolvedFieldSnapshot;
    private ExpressionHostContext? _fieldSnapshotHostContext;
    private bool _fieldSnapshotMaterialized;
    private int _recordsAffected;
    private SqlFailure? _planFailure;
    private bool _planMade;
    private NativeVariant?[] _values = [];
    private bool[] _parameterTypeMismatch = [];
    private bool[] _unusableTextParameter = [];
    private int _sqlGeneration;
    private int _planGeneration = -1;
    private long _planCacheGeneration = -1;
    private ExpressionHostContext? _planHostContext;
    private int _catalogEpoch;
    private int? _temporaryMaxRecords;
    private Isam.Transactions.ExplicitFrame[]? _temporaryOpenLevels;
    private bool _rolledBackInvalid;
    private bool _rolledBackNotRecorded;
    private bool _released;

    internal bool IsReleased => _released;

    /// <summary>Wrap an already-saved QueryDef owned by <paramref name="owner"/> (or created in this session).</summary>
    public QueryDefObject(
        DefinitionCollection? owner,
        DatabaseObject database,
        SavedQuery query,
        bool createdInSession = false,
        int? sessionTypeOverride = null,
        string? savedSqlOverride = null)
        : base(Decl, Vtable, database.Engine, "DAO.QueryDef")
    {
        _database = database;
        _owner = owner;
        _mode = QueryDefMode.Saved;
        _query = query;
        _sessionTypeOverride = sessionTypeOverride ?? (createdInSession ? 0 : null);
        _savedSqlOverride = savedSqlOverride;
        if (owner is not null)
        {
            owner.AddRef();
        }
        else
        {
            database.AddRef();
        }
        _stored = database.StoredProperties(query.Entry, out _storedFailure);
        _catalogEpoch = database.ExternalCatalogEpoch;
    }

    public QueryDefObject(DefinitionCollection owner, SavedQuery query)
        : this(owner, owner.Database, query, createdInSession: false)
    {
    }

    /// <summary>Create an unsaved Draft (<c>CreateQueryDef()</c>) or Temporary (<c>CreateQueryDef("", sql)</c>) QueryDef.</summary>
    public QueryDefObject(DatabaseObject database, QueryDefMode mode, string sql)
        : base(Decl, Vtable, database.Engine, "DAO.QueryDef")
    {
        if (mode == QueryDefMode.Saved)
        {
            throw new ArgumentException("Use the SavedQuery constructor for saved QueryDefs.", nameof(mode));
        }
        _database = database;
        _mode = mode;
        _rawSql = sql;
        if (mode == QueryDefMode.Temporary && database.Workspace.Transactions.Depth > 0)
        {
            _temporaryOpenLevels = [.. database.Workspace.Transactions.Frames];
            database.TrackTemporaryQueryDef(this);
        }
        database.AddRef();
    }

    public QueryDefMode Mode => _mode;

    public int? ObjectId => _query?.Entry.Id;

    public int? SessionTypeOverride => _sessionTypeOverride;

    internal int SqlGeneration => _sqlGeneration;

    internal int CatalogEpoch => _catalogEpoch;

    internal string SavedName => CurrentName;

    public string DraftName => _draftName;

    public string DraftSql => _rawSql;

    public string DraftConnect => _connect;

    private string CurrentName => _mode switch
    {
        QueryDefMode.Saved => _query!.Name,
        QueryDefMode.Draft => _draftName,
        QueryDefMode.Temporary => TemporaryName,
        _ => "",
    };

    internal bool IsSaved => _mode == QueryDefMode.Saved;

    private string CurrentConnect => _mode == QueryDefMode.Saved
        ? (_query!.Family == QueryFamily.PassThrough ? _query.TypeRow?.Name1 ?? "" : "")
        : _connect;

    private QueryFamily? EffectiveFamily => _mode == QueryDefMode.Saved
        ? _query!.Family
        : QueryDefinitionCompiler.ClassifyFamily(_rawSql, _connect);

    internal DatabaseObject Database => _database;

    public override bool Invalid => IsFinalReleased || _deleted || Database.Closed;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) =>
        member.Name is "Fields" or "Parameters" or "Properties";

    /// <summary>
    /// Mark this saved QueryDef as deleted by <c>QueryDefs.Delete</c>: every subsequent member access on this
    /// wrapper and on its held <c>Parameters</c>, <c>Parameter</c>, <c>Fields</c>, <c>Field</c>, and <c>Properties</c>
    /// fails 3420 (<c>r-cat-1/held-querydef-lifetime</c>, <c>r-def-cursor-dao/err-held-querydef-after-delete</c>).
    /// </summary>
    public void MarkDeleted() => _deleted = true;

    /// <summary>
    /// A Rollback of a transaction level inside which this temporary QueryDef was created
    /// (r-txn-1b/temp-querydef-recordset-rollback #22): outermost rollback invalidates it so
    /// <c>OpenRecordset</c> fails 3420 from <c>DAO.Database</c> without an <c>IErrorInfo</c>;
    /// inner-level rollbacks and unrecorded members stay refused by name.
    /// </summary>
    internal void RolledBack(Isam.Transactions.ExplicitFrame level, bool outermost)
    {
        if (_temporaryOpenLevels is not null && Array.IndexOf(_temporaryOpenLevels, level) >= 0)
        {
            if (!_rolledBackNotRecorded
                && _temporaryOpenLevels.Length == 1
                && outermost
                && Database.Profile.Format != FileFormat.Jet4)
            {
                _rolledBackInvalid = true;
            }
            else
            {
                _rolledBackInvalid = false;
                _rolledBackNotRecorded = true;
            }
        }
    }

    protected override Operation? Find(MemberDecl member)
    {
        if (_rolledBackInvalid && !Invalid)
        {
            if (member.Name is "Close" or "OpenRecordset" or "Execute"
                || (member.Kind == InvokeKind.PropertyGet && member.Name is "SQL" or "Name" or "RecordsAffected"))
            {
                return base.Find(member);
            }
            return (self, args) => CallResult.Fail(Failure.NotModelled(
                "NotModelled.Txn.TempQueryDefAfterRollback",
                $"QueryDef.{member.Name} on a temporary QueryDef after its creating transaction level rolled back (not recorded)"));
        }
        if (_rolledBackNotRecorded && !Invalid && member.Name is not ("Close" or "OpenRecordset"))
        {
            return (self, args) => CallResult.Fail(Failure.NotModelled(
                "NotModelled.Txn.TempQueryDefAfterRollback",
                $"QueryDef.{member.Name} on a temporary QueryDef after its creating transaction level rolled back (not recorded)"));
        }
        return base.Find(member);
    }

    /// <summary>
    /// Transition a Draft QueryDef to Saved in place when <c>QueryDefs.Append(draft)</c> publishes it, preserving
    /// COM identity (<c>r-cat-1/temporary-querydef</c> [55]-[58], <c>r-q39-querydef-bytes/draft-append-accdb</c>).
    /// </summary>
    public void TransitionToSaved(DefinitionCollection? owner, SavedQuery saved)
    {
        _mode = QueryDefMode.Saved;
        _query = saved;
        _sessionTypeOverride = 0;
        _savedSqlOverride = null;
        _catalogEpoch = _database.ExternalCatalogEpoch;
        _stored = _database.StoredProperties(saved.Entry, out _storedFailure);
        _properties = null;
        ResetPlan();
        AttachCollectionOwner(owner);
    }

    internal void AttachCollectionOwner(DefinitionCollection? owner)
    {
        if (owner is not null && _owner is null)
        {
            owner.AddRef();
            _owner = owner;
            _database.Release();
        }
    }

    /// <summary>
    /// Apply a published <c>QueryDef.SQL</c> put to this live saved wrapper: keeps pre-change session <c>Type</c>
    /// until reopen (<c>r-cat-1b/qd-sql-change-type-tracking</c>, <c>r-q39/sql-put-type-change-accdb</c>), keeps the
    /// verbatim SQL until reopen (<c>r-cat-1/held-sql-replace</c>, <c>r-dao-1-err-1/query-sql-rewrite</c>), reloads
    /// the catalog row (<c>LastUpdated</c>) and <c>MSysQueries</c> plan, and rebinds held <c>Parameters</c> in place
    /// so the collection keeps its COM identity, surviving held <c>Parameter</c> objects keep their identity, old
    /// <c>Type</c>, and old <c>Value</c>, and removed <c>Parameter</c> objects become permanently invalid (3420).
    /// </summary>
    internal void ApplyRename(SavedQuery updated)
    {
        _query = updated;
        _stored = _database.StoredProperties(updated.Entry, out _storedFailure);
        _properties = null;
    }

    /// <summary>
    /// Refresh this held QueryDef wrapper after <c>QueryDefs.Refresh()</c> following an external catalog change
    /// (<c>r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb</c> calls 65-68;
    /// <c>r-q2-cat-txn-lock/read-schema-held-querydef-late</c> calls 16-24, 44-52): keeps COM identity while
    /// replacing the underlying saved query definition and clearing any stale session SQL/type overrides.
    /// </summary>
    internal void RebindAfterRefresh(SavedQuery updated, int catalogEpoch)
    {
        _query = updated;
        _savedSqlOverride = null;
        _sessionTypeOverride = null;
        _catalogEpoch = catalogEpoch;
        _stored = _database.StoredProperties(updated.Entry, out _storedFailure);
        _properties = null;
        Opened = false;
        ResetPlan();
    }

    public void ApplySavedSqlUpdate(SavedQuery updated, string? verbatimSql)
    {
        _sessionTypeOverride ??= _query?.Family is { } oldFamily ? (int)oldFamily : null;
        _query = updated;
        _savedSqlOverride = verbatimSql;
        _catalogEpoch = _database.ExternalCatalogEpoch;
        _stored = _database.StoredProperties(updated.Entry, out _storedFailure);
        _properties = null;
        Opened = false;
        _sqlGeneration++;

        IReadOnlyList<(string Name, DaoObject Wrapper)> priorHeld = _parameters?.SnapshotHeld() ?? [];
        List<(string Name, ParameterObject Param)> priorParams = new(priorHeld.Count);
        Dictionary<int, int> heldDaoTypeByBoundIndex = [];
        foreach ((string name, DaoObject wrapper) in priorHeld)
        {
            if (wrapper is ParameterObject param)
            {
                priorParams.Add((name, param));
                heldDaoTypeByBoundIndex.TryAdd(param.BoundIndex, param.ParameterInfo.DaoType);
            }
        }

        Dictionary<string, (NativeVariant Value, int DaoType, bool UnusableText)> priorValuesByName = new(StringComparer.OrdinalIgnoreCase);
        if (BoundParameters is { } oldBound)
        {
            int count = Math.Min(oldBound.Count, _values.Length);
            for (int i = 0; i < count; i++)
            {
                if (_values[i] is { } existingValue)
                {
                    int daoType = heldDaoTypeByBoundIndex.TryGetValue(i, out int heldType) ? heldType : oldBound[i].DaoType;
                    bool unusable = (uint)i < (uint)_unusableTextParameter.Length && _unusableTextParameter[i];
                    string key = Unbracketed(oldBound[i].Name);
                    if (priorValuesByName.TryGetValue(key, out var prior))
                    {
                        NativeVariant dup = prior.Value;
                        SqlParameters.Release(ref dup);
                    }
                    priorValuesByName[key] = (existingValue, daoType, unusable);
                    _values[i] = null;
                }
            }
        }

        for (int i = 0; i < _values.Length; i++)
        {
            if (_values[i] is { } leftover)
            {
                SqlParameters.Release(ref leftover);
                _values[i] = null;
            }
        }
        _values = [];
        _parameterTypeMismatch = [];
        _unusableTextParameter = [];
        ReleasePlan();
        ClearFieldsSnapshot();
        _action?.Dispose();
        _action = null;
        _planFailure = null;
        _planMade = false;
        _planCacheGeneration = -1;
        _planHostContext = null;

        if (_parameters is null)
        {
            ReleasePriorValues(priorValuesByName);
            return;
        }

        QueryFamily? family = EffectiveFamily;
        if (family is QueryFamily.PassThrough or QueryFamily.DataDefinition)
        {
            InvalidatePriorParameters(priorParams, priorValuesByName);
            _parameters.Rebind([], static (_, _) => throw new InvalidOperationException("no parameters"));
            return;
        }

        Plan();
        if (BoundParameters is not { } newBound)
        {
            InvalidatePriorParameters(priorParams, priorValuesByName);
            // evidence/r-expr-1/a-optional-arguments (7b1e2e3cf6.a1 #84.count, #85, #123.count, #124):
            // Both Crosstab and Select QueryDefs surface deterministic ACE bind failures on Parameters.Count / Item.
            bool deny = family is QueryFamily.Crosstab or QueryFamily.Select && _planFailure is { IsNotModelled: false };
            string? gap = deny ? null : _planFailure is { } f
                ? $"the Parameters of '{CurrentName}' whose SQL does not bind here: {f.NotModelled ?? f.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)} {f.Message}"
                : $"the Parameters of a {family?.ToString() ?? "unclassified"} query (the binder reads SELECT; W-07/actions)";
            (int Number, string Text)? denied = deny ? (_planFailure!.Number, _planFailure.Message) : null;
            _parameters.Rebind([], static (_, _) => throw new InvalidOperationException("no parameters"), gap: gap, denied: denied);
            return;
        }

        if (!TryFilterVisibleParameters(newBound, out List<(Sql.QueryParameter Param, int BoundIndex)> visible, out string? qVisibilityGap))
        {
            InvalidatePriorParameters(priorParams, priorValuesByName);
            _parameters.Rebind([], static (_, _) => throw new InvalidOperationException("no parameters"), gap: qVisibilityGap);
            return;
        }

        Dictionary<string, int> newByName = new(visible.Count, StringComparer.OrdinalIgnoreCase);
        for (int vi = 0; vi < visible.Count; vi++)
        {
            int b = visible[vi].BoundIndex;
            newByName.TryAdd(Unbracketed(newBound[b].Name), b);
        }

        List<string> newNames = new(visible.Count);
        List<string> exactNames = new(visible.Count);
        List<Sql.QueryParameter> effectiveParams = new(visible.Count);
        List<int> boundIndices = new(visible.Count);
        Dictionary<int, DaoObject> preserved = [];
        HashSet<int> usedNewBound = [];

        foreach ((string oldName, ParameterObject param) in priorParams)
        {
            if (newByName.TryGetValue(oldName, out int newBoundIndex) && usedNewBound.Add(newBoundIndex))
            {
                int collectionOrdinal = newNames.Count;
                newNames.Add(oldName);
                exactNames.Add(newBound[newBoundIndex].Name);
                effectiveParams.Add(param.ParameterInfo);
                boundIndices.Add(newBoundIndex);
                param.Rebind(newBoundIndex);
                preserved[collectionOrdinal] = param;
                if (priorValuesByName.Remove(oldName, out (NativeVariant Value, int DaoType, bool UnusableText) carried))
                {
                    _values[newBoundIndex] = carried.Value;
                    _unusableTextParameter[newBoundIndex] = carried.UnusableText;
                }
                if (param.ParameterInfo.DaoType != newBound[newBoundIndex].DaoType)
                {
                    _parameterTypeMismatch[newBoundIndex] = true;
                }
            }
            else
            {
                param.Invalidate();
            }
        }

        for (int vi = 0; vi < visible.Count; vi++)
        {
            int b = visible[vi].BoundIndex;
            if (usedNewBound.Add(b))
            {
                string paramName = Unbracketed(newBound[b].Name);
                newNames.Add(paramName);
                exactNames.Add(newBound[b].Name);
                effectiveParams.Add(newBound[b]);
                boundIndices.Add(b);
                if (priorValuesByName.Remove(paramName, out (NativeVariant Value, int DaoType, bool UnusableText) carried))
                {
                    _values[b] = carried.Value;
                    _unusableTextParameter[b] = carried.UnusableText;
                    if (carried.DaoType != newBound[b].DaoType)
                    {
                        _parameterTypeMismatch[b] = true;
                    }
                }
            }
        }

        ReleasePriorValues(priorValuesByName);

        SqlFailure? declarations = _plan?.ParametersFailure ?? _action?.ParametersFailure;
        var exactParamNames = new CollectionNames(exactNames);
        _parameters.Rebind(
            newNames,
            (c, i) => new ParameterObject(c, this, effectiveParams[i], boundIndices[i]),
            preservedHeld: preserved,
            gap: declarations is { IsNotModelled: true } open ? $"{open.NotModelled}: {open.Message}" : null,
            countDenied: declarations is { IsNotModelled: false } ace ? (ace.Number, ace.Message) : null,
            itemGap: declarations is { IsNotModelled: false } ? "Parameters.Item of a statement declaring one name with two types (Count fails 3060; Item is not recorded)" : null,
            alternateNameLookup: name => exactParamNames.Find(name));
    }

    private static void InvalidatePriorParameters(
        List<(string Name, ParameterObject Param)> priorParams,
        Dictionary<string, (NativeVariant Value, int DaoType, bool UnusableText)> priorValuesByName)
    {
        foreach ((_, ParameterObject param) in priorParams)
        {
            param.Invalidate();
        }
        ReleasePriorValues(priorValuesByName);
    }

    private static void ReleasePriorValues(Dictionary<string, (NativeVariant Value, int DaoType, bool UnusableText)> priorValuesByName)
    {
        foreach ((NativeVariant value, _, _) in priorValuesByName.Values)
        {
            NativeVariant dropped = value;
            SqlParameters.Release(ref dropped);
        }
        priorValuesByName.Clear();
    }

    private static CallResult Live(ComObject self, Func<QueryDefObject, CallResult> op)
    {
        var q = (QueryDefObject)self;
        return q.Invalid ? q.Fail(3420, DaoErrors.ObjectInvalid) : op(q);
    }

    private CallResult ReadType()
    {
        // r-cat-1b/qd-view-*, r-cat-1b/qd-sql-change-type-tracking, r-q39-querydef-bytes/sql-put-type-change-accdb,
        // evidence/r-q-fmt-sort/query-props-accdb (06338a8d15.a1 calls 51..53, 63, 65[4].0..1):
        // the QueryDef wrapper returned by CreateQueryDef / QueryDefs.Append keeps Type = 0 while held, and a saved
        // QueryDef whose SQL/Connect changes family keeps its pre-change session Type until reopen; a fresh QueryDef
        // materialized from db.QueryDefs after the created wrapper is released reads the saved MSysQueries family.
        if (_mode == QueryDefMode.Saved && _sessionTypeOverride is int sessionType)
        {
            return Int16(sessionType);
        }
        if (_mode == QueryDefMode.Draft)
        {
            return Int16(0);
        }
        if (_mode == QueryDefMode.Temporary)
        {
            // r-cat-1/temporary-querydef records Type = 0 for a temporary SELECT; non-SELECT temporary Type is not recorded.
            return EffectiveFamily == QueryFamily.Select
                ? Int16(0)
                : CallResult.Fail(Failure.NotModelled("NotModelled.TemporaryQueryDefNonSelectType", "QueryDef.Type on a temporary non-SELECT QueryDef (not recorded)"));
        }
        return _query!.Family is { } f
            ? Int16((int)f)
            : CallResult.Fail(Failure.NotModelled("NotModelled.QueryFamily", $"QueryDef.Type of flag class 0x{_query.FlagClass:X2}"));
    }

    private CallResult PutName(nint value)
    {
        if (_mode == QueryDefMode.Temporary)
        {
            // r-dao-1-err-1/draft-querydef [52]: setting Name on a temporary QueryDef fails 3219 from DAO.QueryDef.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (_mode == QueryDefMode.Saved)
        {
            if (!TryReadText(value, out string newName))
            {
                return Fail(3421, DaoErrors.ConversionError);
            }
            return _database.RenameQueryDef(this, _query!, newName);
        }
        if (!TryReadText(value, out string text))
        {
            return Fail(3421, DaoErrors.ConversionError);
        }
        _draftName = text;
        return CallResult.Nothing;
    }

    private CallResult PutSql(nint value)
    {
        if (!TryReadText(value, out string text))
        {
            return Fail(3421, DaoErrors.ConversionError);
        }
        if (_mode == QueryDefMode.Saved)
        {
            return Database.UpdateQueryDefSql(this, _query!, text);
        }
        _rawSql = text;
        ResetPlan();
        return CallResult.Nothing;
    }

    private CallResult PutConnect(nint value)
    {
        if (!TryReadText(value, out string text))
        {
            return Fail(3421, DaoErrors.ConversionError);
        }
        if (_mode == QueryDefMode.Saved)
        {
            return Database.UpdateQueryDefConnect(this, _query!, text);
        }
        _connect = text;
        ResetPlan();
        return CallResult.Nothing;
    }

    private CallResult PutReturnsRecords(nint value)
    {
        bool? flag = Args.Bool(value, omitted: true);
        if (flag is null)
        {
            return Fail(3421, DaoErrors.ConversionError);
        }
        if (_mode == QueryDefMode.Saved)
        {
            if (Database.ReadOnly)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefReturnsRecordsPutReadOnly", "QueryDef.ReturnsRecords put on a read-only Database is not recorded"));
            }
            if (Database.InheritedWritable)
            {
                return DatabaseObject.InheritedWriteRefusal("QueryDef.ReturnsRecords put");
            }
            // r-cat-1b/qd-returnsrecords-put calls 7, 24; r-q45/qd-put-connect-returns-*:
            // setting ReturnsRecords on a saved QueryDef succeeds, writes no bytes, and keeps ReturnsRecords = True.
            return CallResult.Nothing;
        }
        if (!flag.Value)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefReturnsRecordsFalse", "QueryDef.ReturnsRecords = False on a draft/temporary QueryDef (not recorded in r-q39)"));
        }
        return CallResult.Nothing;
    }

    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion)
    {
        if (Invalid)
        {
            return Failure.Dao(3420, Source, DaoErrors.ObjectInvalid);
        }
        if (member.Kind != InvokeKind.PropertyPut || member.Name != "MaxRecords" || _mode != QueryDefMode.Temporary)
        {
            return null;
        }
        return conversion.Reason switch
        {
            ArgumentConversionReason.TypeMismatch => Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true },
            ArgumentConversionReason.Overflow => Failure.NotModelled("NotModelled.QueryDefMaxRecordsOverflow", "QueryDef.MaxRecords put with numeric overflow (not recorded)"),
            _ => null,
        };
    }

    private CallResult PutMaxRecords(nint value)
    {
        if (_mode == QueryDefMode.Temporary)
        {
            // r-fix-cursor-dao/querydef-maxrecords-odbctimeout calls 8..82:
            // temporary SELECT QueryDef MaxRecords stores any Int32 (including -1) in memory; non-convertible inputs fail 3421 with IErrorInfo.
            int hr = 0;
            if (value == 0 || !OwnedVariant.TryChangeScalar(Args.Cell(value), VarType.I4, SessionLocale.Lcid, out NativeVariant converted, out hr))
            {
                return value != 0 && hr == HResults.DISP_E_OVERFLOW
                    ? CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefMaxRecordsOverflow", "QueryDef.MaxRecords put with numeric overflow (not recorded)"))
                    : Fail(3421, DaoErrors.ConversionError, publishesErrorInfo: true);
            }
            _temporaryMaxRecords = (int)converted.Int64;
            return CallResult.Nothing;
        }
        if (_mode != QueryDefMode.Saved)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefMaxRecordsPutUnsaved", "QueryDef.MaxRecords put on a draft QueryDef is not recorded"));
        }
        if (EffectiveFamily != QueryFamily.Select)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefMaxRecordsPutFamily", $"QueryDef.MaxRecords put on a {EffectiveFamily?.ToString() ?? "unclassified"} QueryDef is not recorded"));
        }
        if (Database.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefMaxRecordsPutReadOnly", "QueryDef.MaxRecords put on a read-only Database is not recorded"));
        }
        if (Database.InheritedWritable)
        {
            return DatabaseObject.InheritedWriteRefusal("QueryDef.MaxRecords put");
        }
        VarType vt = value == 0 ? VarType.Empty : (VarType)Args.Cell(value)->Vt & ~VarType.ByRef;
        if (vt != VarType.I4 || Args.Int32(value, omitted: null) is not int maxRecords || maxRecords < 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefMaxRecordsPutValue", $"QueryDef.MaxRecords put of non-negative VT_I4 only is recorded (got {vt})"));
        }
        CatalogEntry entry = Database.Catalog.Entries.FirstOrDefault(e => e.Id == _query!.Entry.Id) ?? _query!.Entry;
        byte[] payload = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payload, maxRecords);
        var prop = new StoredProperty("MaxRecords", Flags: 0x01, NativeType: NativeTypes.Long, Payload: payload);
        bool exists = _stored?.Properties.Any(p => string.Equals(p.Name, "MaxRecords", StringComparison.OrdinalIgnoreCase)) == true;
        CallResult persisted = Database.MutateUserProperty(
            entry.Root,
            $"QueryDef '{_query!.Name}'",
            PropertySectionKind.ObjectValues,
            "",
            "MaxRecords",
            prop,
            isAppend: !exists);
        if (persisted.Failure is not null)
        {
            return persisted;
        }
        CatalogEntry refreshed = Database.Catalog.Entries.FirstOrDefault(e => e.Id == _query.Entry.Id) ?? entry;
        _stored = Database.StoredProperties(refreshed, out _storedFailure);
        return CallResult.Nothing;
    }

    internal static bool TryReadText(nint arg, out string text)
    {
        text = "";
        if (arg == 0)
        {
            return true;
        }
        VarType vt = Args.TypeOf(arg);
        if ((vt & ~VarType.ByRef) == VarType.Null)
        {
            return false;
        }
        if (vt == VarType.Bstr && Args.Cell(arg)->Pointer == 0)
        {
            text = "";
            return true;
        }
        if (Args.Text(arg) is { } s)
        {
            text = s;
            return true;
        }
        return false;
    }

    private List<(string Name, ParameterObject Param)> SnapshotHeldParameters()
    {
        if (_parameters is null)
        {
            return [];
        }
        IReadOnlyList<(string Name, DaoObject Wrapper)> held = _parameters.SnapshotHeld();
        List<(string Name, ParameterObject Param)> result = new(held.Count);
        foreach ((string name, DaoObject wrapper) in held)
        {
            if (wrapper is ParameterObject param)
            {
                result.Add((name, param));
            }
        }
        return result;
    }

    private void DetachAndInvalidateParametersCollection()
    {
        if (_parameters is null)
        {
            return;
        }
        foreach ((_, ParameterObject param) in SnapshotHeldParameters())
        {
            param.Invalidate();
        }
        _parameters = null;
    }

    private void ResetPlan(bool detachParameters = false)
    {
        _sqlGeneration++;
        List<(string Name, ParameterObject Param)>? priorParams = null;
        if (detachParameters)
        {
            DetachAndInvalidateParametersCollection();
        }
        else if (_parameters is not null)
        {
            priorParams = SnapshotHeldParameters();
        }
        for (int i = 0; i < _values.Length; i++)
        {
            if (_values[i] is { } value)
            {
                SqlParameters.Release(ref value);
                _values[i] = null;
            }
        }
        _values = [];
        _parameterTypeMismatch = [];
        _unusableTextParameter = [];
        ReleasePlan();
        ClearFieldsSnapshot();
        _action?.Dispose();
        _action = null;
        _planFailure = null;
        _planMade = false;
        _planCacheGeneration = -1;
        _planHostContext = null;

        if (!detachParameters && _parameters is not null)
        {
            if (EffectiveFamily is not (QueryFamily.PassThrough or QueryFamily.DataDefinition))
            {
                PlanCore();
            }
            RebindParametersAfterPlan(priorParams ?? []);
        }
    }

    private bool HasParameterTypeMismatch()
    {
        for (int i = 0; i < _parameterTypeMismatch.Length; i++)
        {
            if (_parameterTypeMismatch[i])
            {
                return true;
            }
        }
        return false;
    }

    private CallResult Sql()
    {
        if (_mode != QueryDefMode.Saved)
        {
            return Text(_rawSql);
        }
        if (_savedSqlOverride is not null)
        {
            return Text(_savedSqlOverride);
        }
        RenderedSql sql = QueryDefinitionCompiler.RenderSql(_query!);
        return sql.Text is { } text ? Text(text) : CallResult.Fail(Failure.NotModelled("NotModelled.QuerySqlShape", $"QueryDef.SQL of '{_query!.Name}': {sql.NotModelled}"));
    }

    private string? EffectiveSqlText() => _mode == QueryDefMode.Saved ? QueryDefinitionCompiler.RenderSql(_query!).Text : _rawSql;

    /// <summary>
    /// OpenRecordset(Type, Options): the saved or temporary query's recordset, as Database.OpenRecordset opens it, with
    /// this QueryDef's parameter values (DAO-QUERY: without values 3061; d1e/query-parameter-values: pId = "2" opens
    /// row 2; r-cat-1/temporary-querydef, r-fix-wire-ado/param-select-text-fresh).
    /// </summary>
    private CallResult OpenRecordset(nint typeArg, nint optionsArg, nint lockEditArg = 0)
    {
        NativeVariant typeDeref = typeArg != 0 ? ByRefValues.Dereference(Args.Cell(typeArg)) : default;
        bool typeMissing = typeArg == 0 || TypedCall.IsMissing(&typeDeref);
        NativeVariant optionsDeref = optionsArg != 0 ? ByRefValues.Dereference(Args.Cell(optionsArg)) : default;
        bool optionsMissing = optionsArg == 0 || TypedCall.IsMissing(&optionsDeref);
        NativeVariant lockEditDeref = lockEditArg != 0 ? ByRefValues.Dereference(Args.Cell(lockEditArg)) : default;
        bool lockEditMissing = lockEditArg == 0 || TypedCall.IsMissing(&lockEditDeref);
        if (_rolledBackInvalid)
        {
            // r-txn-1b/temp-querydef-recordset-rollback call 22: OpenRecordset(dbOpenDynaset) on a temporary QueryDef
            // created inside a rolled-back depth-1 transaction fails 3420 from DAO.Database without IErrorInfo;
            // other Type/Options/LockEdit shapes stay refused by name.
            if (!typeMissing
                && (VarType)typeDeref.Vt is not (VarType.Empty or VarType.Null)
                && Args.Int32((nint)(&typeDeref), omitted: null) == 2
                && optionsMissing
                && lockEditMissing)
            {
                return CallResult.Fail(Failure.Dao(3420, "DAO.Database", DaoErrors.ObjectInvalid));
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.Txn.TempQueryDefAfterRollback",
                "QueryDef.OpenRecordset with unrecorded arguments on a temporary QueryDef after rollback"));
        }
        if (_rolledBackNotRecorded)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.Txn.TempQueryDefAfterRollback",
                "QueryDef.OpenRecordset on a temporary QueryDef after an unrecorded transaction rollback"));
        }
        if (!typeMissing)
        {
            VarType typeVt = (VarType)typeDeref.Vt;
            if (typeVt == VarType.Empty)
            {
                // r-wire/opt-querydef-calls call 30: VT_EMPTY Type fails DAO 3001 ("Invalid argument.") from DAO.QueryDef without IErrorInfo.
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            if (typeVt == VarType.Null)
            {
                // r-wire/opt-querydef-calls call 35: VT_NULL Type fails DAO 3421 ("Data type conversion error.") from DAO.QueryDef without IErrorInfo.
                return Fail(3421, DaoErrors.ConversionError);
            }
        }
        int? type = typeMissing ? null : Args.Int32((nint)(&typeDeref), omitted: null);
        int? options = optionsMissing ? 0 : Args.Int32((nint)(&optionsDeref), omitted: 0);
        if (options is null || (!typeMissing && type is null))
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.OpenRecordset with a Type or Options argument that is not numeric"));
        }
        if (type is 16)
        {
            // r-def-cursor-dao/open-dynamic-and-option-matrix call 123: dbOpenDynamic (16) fails 3001 from DAO.QueryDef.
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        if (!lockEditMissing)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.QueryDefOpenRecordsetLockEdit", $"QueryDef.OpenRecordset with non-missing LockEdit ({(VarType)lockEditDeref.Vt}) is not recorded"));
        }
        CallResult result;
        if (_mode != QueryDefMode.Saved)
        {
            // r-sql-13b/params-positions calls 269..292 (ps11): temporary parameterized UNION QueryDef opens snapshot (type 4, options 0).
            if (EffectiveFamily is not (QueryFamily.Select or QueryFamily.Crosstab)
                && !(EffectiveFamily == QueryFamily.Union && type == 4 && options.Value == 0))
            {
                return CallResult.Fail(Failure.NotImplemented($"QueryDef.OpenRecordset of an unsaved {EffectiveFamily?.ToString() ?? "unclassified"} query"));
            }
            if (Database.Workspace.Transactions.Depth == 0)
            {
                Database.RefreshIfPageTimeoutExpired();
            }
            BoundSelect? plan = Plan();
            IReadOnlyList<NativeVariant?> openValues = EffectiveParameterValues();
            if (plan is not null
                && _planMetadata is { } tempMeta
                && _planRef is { } tempPlanRef
                && !_planIsIdentitySql
                && !Database.Sql.HasAnyLinkedTables)
            {
                if (SelectRoute.TryOpenPrebound(Database, plan, tempMeta, tempPlanRef, type, options.Value, out CallResult preboundResult, openValues, fromTempQueryDef: _mode == QueryDefMode.Temporary))
                {
                    result = preboundResult;
                }
                else
                {
                    // Gate 4 B-2: mark plan stale instead of clearing _planMade so the next Plan()/Parameters
                    // call enters IsPlanStale, preserving caller parameter values and rebinding held ParameterObjects.
                    _planGeneration = -1;
                    result = SelectRoute.Open(Database, _rawSql, type, options.Value, openValues, fromTempQueryDef: _mode == QueryDefMode.Temporary);
                }
            }
            else
            {
                result = SelectRoute.Open(Database, _rawSql, type, options.Value, openValues, fromTempQueryDef: _mode == QueryDefMode.Temporary);
            }
        }
        else
        {
            if (HasParameterTypeMismatch())
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryDefExecuteAfterParameterTypeChange",
                    "opening a QueryDef after QueryDef.SQL changed a surviving parameter's declared type is not recorded (r-cat-1/held-sql-replace)"));
            }
            if (Database.Workspace.Transactions.Depth == 0)
            {
                Database.RefreshIfPageTimeoutExpired();
            }
            BoundSelect? plan = Plan();
            IReadOnlyList<NativeVariant?> openValues = EffectiveParameterValues();
            if (HasParameterTypeMismatch())
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryDefExecuteAfterParameterTypeChange",
                    "opening a QueryDef after QueryDef.SQL changed a surviving parameter's declared type is not recorded (r-cat-1/held-sql-replace)"));
            }
            bool allowRecordedDaoBigIntParameters = EffectiveFamily == QueryFamily.Select
                && Database.Profile.IsAce
                && !Database.ReadOnly
                && !Database.InheritedWritable
                && Database.Workspace.Transactions.Depth == 0
                && !typeMissing
                && typeDeref.Vt is (ushort)VarType.I2 or (ushort)VarType.I4
                && type == 4
                && (optionsMissing || (optionsDeref.Vt is (ushort)VarType.I2 or (ushort)VarType.I4 && options.Value == 0));
            bool eligibleSavedFamily = EffectiveFamily is QueryFamily.Select or QueryFamily.Crosstab
                || (EffectiveFamily == QueryFamily.Union && (Database.Profile.IsAce ? type is 2 or 4 : type == 4) && options.Value == 0);
            if (eligibleSavedFamily
                && plan is not null
                && _planMetadata is { } savedMeta
                && _planRef is { } savedPlanRef
                && !_planIsIdentitySql
                && !Database.Sql.HasAnyLinkedTables)
            {
                if (SelectRoute.TryOpenPrebound(Database, plan, savedMeta, savedPlanRef, type, options.Value, out CallResult preboundResult, openValues, name: _query!.Name, queryEntry: _query!.Entry, allowRecordedDaoBigIntParameters: allowRecordedDaoBigIntParameters))
                {
                    result = preboundResult;
                }
                else
                {
                    // Gate 4 B-2: mark plan stale instead of clearing _planMade so the next Plan()/Parameters
                    // call enters IsPlanStale, preserving caller parameter values and rebinding held ParameterObjects.
                    _planGeneration = -1;
                    result = QueryDefinitionCompiler.RenderSql(_query!).Text is { } refreshedText
                        ? SelectRoute.Open(Database, refreshedText, type, options.Value, openValues, name: _query!.Name, queryEntry: _query!.Entry, allowRecordedDaoBigIntParameters: allowRecordedDaoBigIntParameters)
                        : Database.OpenSaved(_query!, type, options.Value);
                }
            }
            else
            {
                result = eligibleSavedFamily
                    && plan is not null && QueryDefinitionCompiler.RenderSql(_query!).Text is { } text
                    ? SelectRoute.Open(Database, text, type, options.Value, openValues, name: _query!.Name, queryEntry: _query!.Entry, allowRecordedDaoBigIntParameters: allowRecordedDaoBigIntParameters)
                    : Database.OpenSaved(_query!, type, options.Value);
            }
        }
        Opened |= result.Failure is null;
        return result;
    }

    /// <summary>Whether a recordset of this QueryDef was opened: QueryDef.Fields is recorded before an open only (SQL-META).</summary>
    public bool Opened { get; private set; }

    /// <summary>
    /// The select or action query's SQL bound once (W-06/parser-binder-scan, W-07/actions); works for both Saved
    /// (rendered via <see cref="QuerySql"/>) and Temporary/Draft (raw SQL) QueryDefs.
    /// </summary>
    private bool IsPlanStale =>
        _planMade
        && (_planGeneration != Database.SqlSchemaGeneration
            || _planCacheGeneration != Database.Session.PlanCache.CurrentSchemaGeneration
            || !ReferenceEquals(_planHostContext, Database.EffectiveHostContext));

    public BoundSelect? Plan()
    {
        if (IsPlanStale)
        {
            bool hostContextChanged = !ReferenceEquals(_planHostContext, Database.EffectiveHostContext);
            List<(string Name, ParameterObject Param)>? priorParams = _parameters is not null
                ? SnapshotHeldParameters()
                : null;
            Dictionary<string, (NativeVariant Value, bool TypeMismatch, bool UnusableText)>? preserved = null;
            if (BoundParameters is { } oldBound)
            {
                int count = Math.Min(oldBound.Count, _values.Length);
                for (int i = 0; i < count; i++)
                {
                    if (_values[i] is { } existingValue)
                    {
                        preserved ??= new Dictionary<string, (NativeVariant, bool, bool)>(StringComparer.OrdinalIgnoreCase);
                        string key = Unbracketed(oldBound[i].Name);
                        bool mismatch = (uint)i < (uint)_parameterTypeMismatch.Length && _parameterTypeMismatch[i];
                        bool unusable = (uint)i < (uint)_unusableTextParameter.Length && _unusableTextParameter[i];
                        if (preserved.TryGetValue(key, out var prior))
                        {
                            NativeVariant dup = prior.Value;
                            SqlParameters.Release(ref dup);
                        }
                        preserved[key] = (existingValue, mismatch, unusable);
                        _values[i] = null;
                    }
                }
            }
            for (int i = 0; i < _values.Length; i++)
            {
                if (_values[i] is { } leftover)
                {
                    SqlParameters.Release(ref leftover);
                    _values[i] = null;
                }
            }
            if (hostContextChanged)
            {
                ClearFieldsSnapshot();
            }
            _values = [];
            _parameterTypeMismatch = [];
            _unusableTextParameter = [];
            ReleasePlan();
            _action?.Dispose();
            _action = null;
            _planFailure = null;
            _planMade = false;
            _planCacheGeneration = -1;
            _planHostContext = null;

            BoundSelect? rebound = PlanCore();
            if (preserved is not null)
            {
                if (BoundParameters is { } newBound)
                {
                    for (int i = 0; i < newBound.Count; i++)
                    {
                        string key = Unbracketed(newBound[i].Name);
                        if (preserved.Remove(key, out var kept))
                        {
                            _values[i] = kept.Value;
                            _parameterTypeMismatch[i] = kept.TypeMismatch;
                            _unusableTextParameter[i] = kept.UnusableText;
                        }
                    }
                }
                foreach (var unused in preserved.Values)
                {
                    NativeVariant copy = unused.Value;
                    SqlParameters.Release(ref copy);
                }
            }
            if (_parameters is not null)
            {
                RebindParametersAfterPlan(priorParams ?? []);
            }
            return rebound;
        }
        return PlanCore();
    }

    private void RebindParametersAfterPlan(List<(string Name, ParameterObject Param)> priorParams)
    {
        if (_parameters is null)
        {
            return;
        }
        QueryFamily? family = EffectiveFamily;
        if (family is QueryFamily.PassThrough or QueryFamily.DataDefinition)
        {
            foreach ((_, ParameterObject param) in priorParams)
            {
                param.Invalidate();
            }
            _parameters.Rebind([], static (_, _) => throw new InvalidOperationException("no parameters"));
            return;
        }
        if (BoundParameters is not { } newBound)
        {
            foreach ((_, ParameterObject param) in priorParams)
            {
                param.Invalidate();
            }
            bool deny = family is QueryFamily.Crosstab or QueryFamily.Select && _planFailure is { IsNotModelled: false };
            string? gap = deny ? null : _planFailure is { } f
                ? $"the Parameters of '{CurrentName}' whose SQL does not bind here: {f.NotModelled ?? f.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)} {f.Message}"
                : $"the Parameters of a {family?.ToString() ?? "unclassified"} query (the binder reads SELECT; W-07/actions)";
            (int Number, string Text)? denied = deny ? (_planFailure!.Number, _planFailure.Message) : null;
            _parameters.Rebind([], static (_, _) => throw new InvalidOperationException("no parameters"), gap: gap, denied: denied);
            return;
        }

        if (!TryFilterVisibleParameters(newBound, out List<(Sql.QueryParameter Param, int BoundIndex)> visibleBound, out string? questionVisibilityGap))
        {
            foreach ((_, ParameterObject param) in priorParams)
            {
                param.Invalidate();
            }
            _parameters.Rebind([], static (_, _) => throw new InvalidOperationException("no parameters"), gap: questionVisibilityGap);
            return;
        }

        Dictionary<string, int> newByName = new(visibleBound.Count, StringComparer.OrdinalIgnoreCase);
        for (int v = 0; v < visibleBound.Count; v++)
        {
            newByName.TryAdd(Unbracketed(visibleBound[v].Param.Name), visibleBound[v].BoundIndex);
        }

        List<string> newNames = new(visibleBound.Count);
        List<string> exactNames = new(visibleBound.Count);
        List<Sql.QueryParameter> effectiveParams = new(visibleBound.Count);
        List<int> boundIndices = new(visibleBound.Count);
        Dictionary<int, DaoObject> preserved = [];
        HashSet<int> usedNewBound = [];

        foreach ((string oldName, ParameterObject param) in priorParams)
        {
            if (newByName.TryGetValue(oldName, out int newBoundIndex) && usedNewBound.Add(newBoundIndex))
            {
                int collectionOrdinal = newNames.Count;
                newNames.Add(oldName);
                exactNames.Add(newBound[newBoundIndex].Name);
                effectiveParams.Add(param.ParameterInfo);
                boundIndices.Add(newBoundIndex);
                param.Rebind(newBoundIndex);
                preserved[collectionOrdinal] = param;
                if (param.ParameterInfo.DaoType != newBound[newBoundIndex].DaoType)
                {
                    _parameterTypeMismatch[newBoundIndex] = true;
                }
            }
            else
            {
                param.Invalidate();
            }
        }

        for (int v = 0; v < visibleBound.Count; v++)
        {
            int b = visibleBound[v].BoundIndex;
            if (usedNewBound.Add(b))
            {
                string paramName = Unbracketed(newBound[b].Name);
                newNames.Add(paramName);
                exactNames.Add(newBound[b].Name);
                effectiveParams.Add(newBound[b]);
                boundIndices.Add(b);
            }
        }

        SqlFailure? declarations = _plan?.ParametersFailure ?? _action?.ParametersFailure;
        var exactParamNames = new CollectionNames(exactNames);
        _parameters.Rebind(
            newNames,
            (c, i) => new ParameterObject(c, this, effectiveParams[i], boundIndices[i]),
            preservedHeld: preserved,
            gap: declarations is { IsNotModelled: true } open ? $"{open.NotModelled}: {open.Message}" : null,
            countDenied: declarations is { IsNotModelled: false } ace ? (ace.Number, ace.Message) : null,
            itemGap: declarations is { IsNotModelled: false } ? "Parameters.Item of a statement declaring one name with two types (Count fails 3060; Item is not recorded)" : null,
            alternateNameLookup: name => exactParamNames.Find(name));
    }

    private void ReleasePlan()
    {
        BoundSelect? plan = _plan;
        SelectRecordsetObject.PlanRef? planRef = _planRef;
        _plan = null;
        _planMetadata = null;
        _planRef = null;
        _planIsIdentitySql = false;
        if (plan is not null && (planRef is null || planRef.Release()))
        {
            plan.Dispose();
        }
    }

    private BoundSelect? PlanCore()
    {
        if (!_planMade)
        {
            _planMade = true;
            _planGeneration = Database.SqlSchemaGeneration;
            _planCacheGeneration = Database.Session.PlanCache.CurrentSchemaGeneration;
            _planHostContext = Database.EffectiveHostContext;
            QueryFamily? family = EffectiveFamily;
            if (family is QueryFamily.Select or QueryFamily.Crosstab or QueryFamily.Union or QueryFamily.Delete or QueryFamily.Update or QueryFamily.Append or QueryFamily.MakeTable
                && EffectiveSqlText() is { Length: > 0 } text)
            {
                if (family is QueryFamily.Select or QueryFamily.Crosstab or QueryFamily.Union)
                {
                    _planIsIdentitySql = IdentitySqlParser.TryParse(text, out _, out _, out _);
                    _plan = SelectRoute.PreparePrebound(Database, text, out _planMetadata, out _planFailure);
                    _planRef = _plan is not null ? new SelectRecordsetObject.PlanRef() : null;
                }
                else
                {
                    _action = BoundAction.Prepare(text, Database.Sql, out _planFailure);
                }
                int paramCount = BoundParameters?.Count ?? 0;
                _values = paramCount > 0 ? new NativeVariant?[paramCount] : [];
                _parameterTypeMismatch = paramCount > 0 ? new bool[paramCount] : [];
                _unusableTextParameter = paramCount > 0 ? new bool[paramCount] : [];
            }
        }
        return _plan;
    }

    /// <summary>
    /// Output column names parsed from an unstarred SELECT whose plan failed with 3061 (missing column in nested
    /// query/table), so <c>QueryDef.Fields</c> still reports <c>Count</c>, <c>Name</c>, and <c>Type = 0</c>
    /// (evidence/r-cat-1/nested-querydef calls 17–19).
    /// </summary>
    internal readonly record struct UnresolvedQueryColumn(string Name, int DaoType);

    /// <summary>
    /// Output columns parsed from an unstarred SELECT whose plan failed with 3061: resolves surviving base-table
    /// columns from catalog tables, returns <c>Type = 9</c> (<c>dbBinary</c>) for a column missing directly from a
    /// base table (<c>r-cat-1/drop-column</c> 22[1].1), and <c>Type = 0</c> when missing through a nested QueryDef
    /// (<c>r-cat-1/nested-querydef</c> 18[0].1).
    /// </summary>
    internal bool AreFromSourcesBaseTablesOnly()
    {
        if (EffectiveFamily == QueryFamily.Select && EffectiveSqlText() is { Length: > 0 } text)
        {
            using SelectSyntax? syntax = SqlParser.Parse(text, out _);
            if (syntax is not null && !syntax.IsUnion)
            {
                return CollectBaseTables(syntax.From) is not null;
            }
        }
        return false;
    }

    internal IReadOnlyList<UnresolvedQueryColumn>? UnresolvedColumnsList()
    {
        if (Plan() is not null || _planFailure is not { Number: 3061 } || EffectiveFamily != QueryFamily.Select || EffectiveSqlText() is not { Length: > 0 } text)
        {
            return null;
        }
        using SelectSyntax? syntax = SqlParser.Parse(text, out _);
        if (syntax is null || syntax.IsUnion || syntax.Items.Count == 0)
        {
            return null;
        }
        List<(string Scope, string TableName, TableDefinition Table)>? baseTables = CollectBaseTables(syntax.From);
        List<SelectItem> items = syntax.Items;
        var cols = new UnresolvedQueryColumn[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            SelectItem item = items[i];
            if (item.Star)
            {
                return null;
            }
            string rawName = "";
            string outName;
            if (item.Alias is { Length: > 0 } alias)
            {
                outName = alias;
                if (item.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { Length: > 0 } exprName })
                {
                    rawName = exprName;
                }
            }
            else if (item.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { Length: > 0 } rn })
            {
                rawName = rn;
                int dot = rawName.LastIndexOf('.');
                outName = dot >= 0 && dot + 1 < rawName.Length ? rawName[(dot + 1)..] : rawName;
            }
            else
            {
                return null;
            }

            int daoType = 0;
            if (baseTables is not null)
            {
                daoType = ResolveBaseTableColumnDaoType(baseTables, rawName) ?? 9;
            }
            cols[i] = new UnresolvedQueryColumn(outName, daoType);
        }
        return cols;
    }

    private List<(string Scope, string TableName, TableDefinition Table)>? CollectBaseTables(IReadOnlyList<SourceSyntax> from)
    {
        var list = new List<(string, string, TableDefinition)>();
        foreach (SourceSyntax source in from)
        {
            if (!CollectSourceTables(source, list))
            {
                return null;
            }
        }
        return list.Count > 0 ? list : null;
    }

    private bool CollectSourceTables(SourceSyntax source, List<(string Scope, string TableName, TableDefinition Table)> list)
    {
        switch (source)
        {
            case NamedSource ns:
                if (Database.Sql.Table(ns.Name) is not { } table)
                {
                    return false;
                }
                list.Add((ns.ScopeName, ns.Name, table));
                return true;
            case JoinSource join:
                return CollectSourceTables(join.Left, list) && CollectSourceTables(join.Right, list);
            default:
                return false;
        }
    }

    private static int? ResolveBaseTableColumnDaoType(List<(string Scope, string TableName, TableDefinition Table)> baseTables, string rawName)
    {
        if (rawName.Length == 0)
        {
            return null;
        }
        int dot = rawName.LastIndexOf('.');
        string? prefix = dot > 0 ? rawName[..dot] : null;
        string colName = dot >= 0 && dot + 1 < rawName.Length ? rawName[(dot + 1)..] : rawName;
        int? matched = null;
        foreach ((string scope, string tableName, TableDefinition table) in baseTables)
        {
            if (prefix is not null
                && !string.Equals(prefix, scope, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(prefix, tableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            ColumnDescriptor? col = table.Columns.FirstOrDefault(c => string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase));
            if (col is not null && ColumnFacts.DaoType(col) is int daoType)
            {
                if (matched is not null)
                {
                    return null;
                }
                matched = daoType;
            }
        }
        return matched;
    }

    private void ClearFieldsSnapshot()
    {
        _fieldSnapshot = null;
        _fieldSnapshotUpdatable = null;
        _unresolvedFieldSnapshot = null;
        _fieldSnapshotHostContext = null;
        _fieldSnapshotMaterialized = false;
    }

    internal IReadOnlyList<ResultColumn>? FieldSnapshotColumns => _fieldSnapshot;

    internal IReadOnlyList<UnresolvedQueryColumn>? UnresolvedFieldSnapshotColumns => _unresolvedFieldSnapshot;

    internal bool HasMaterializedFields => _fieldSnapshotMaterialized;

    /// <summary>
    /// Lazily materialize <c>QueryDef.Fields</c> on first <c>Count</c>/<c>Item</c>/enumeration (or re-materialize on
    /// explicit <c>Fields.Refresh()</c>), per <c>evidence/r-q120-dao-field-info-and-querydef-fields/qdf-lifecycle-*</c>,
    /// <c>qdf-schema-alter-*</c>, and <c>qdf-transform-projections-*</c>.
    /// </summary>
    internal CallResult? MaterializeFieldsSnapshot(QueryFieldsObject fields, bool isRefresh)
    {
        ExpressionHostContext? currentHost = Database.EffectiveHostContext;
        if (!isRefresh && _fieldSnapshotMaterialized && ReferenceEquals(_fieldSnapshotHostContext, currentHost))
        {
            return null;
        }
        BoundSelect? plan = Plan();
        if (plan is not null)
        {
            if (plan.IsCrosstab)
            {
                if (plan.HasFixedCrosstabPivotIn)
                {
                    IReadOnlyList<ResultColumn> fixedCols = plan.FixedCrosstabColumns();
                    _fieldSnapshot = fixedCols;
                    _fieldSnapshotUpdatable = new bool?[fixedCols.Count];
                    Array.Fill(_fieldSnapshotUpdatable, false);
                    _unresolvedFieldSnapshot = null;
                    _fieldSnapshotHostContext = currentHost;
                    _fieldSnapshotMaterialized = true;
                    return null;
                }
                if (plan.Parameters.Count > 0)
                {
                    // qdf-transform-projections-{accdb,mdb} calls 90..140: parameterized dynamic TRANSFORM has Count = 0
                    // (before/after param set, during/after OpenRecordset) and Fields.Refresh() fails 3061 from DAO.Fields.
                    if (isRefresh)
                    {
                        return fields.Fail(3061, $"Too few parameters. Expected {plan.Parameters.Count}.");
                    }
                    _fieldSnapshot = [];
                    _fieldSnapshotUpdatable = [];
                    _unresolvedFieldSnapshot = null;
                    _fieldSnapshotHostContext = currentHost;
                    _fieldSnapshotMaterialized = true;
                    return null;
                }
                SqlExecutionOptions execOptions = Database.Session.CreateOnDemandExecutionOptions(usePlanCache: Database.Sql.PlanCache is not null);
                using ISqlTempStore? tempStore = execOptions.TempStore;
                using SelectCursor? cursor = SelectCursor.Open(plan, Database.Sql, ResultKind.Snapshot, parameters: null, execOptions, out SqlFailure? openFail);
                if (cursor is null)
                {
                    return openFail switch
                    {
                        { IsNotModelled: false } => fields.Fail(openFail.Number, openFail.Message),
                        { NotModelled: { } code } => CallResult.Fail(Failure.NotModelled(code, openFail.Message)),
                        _ => CallResult.Fail(Failure.NotImplemented(openFail?.Message ?? $"QueryDef.Fields of crosstab '{CurrentName}'")),
                    };
                }
                _fieldSnapshot = [.. cursor.Columns];
                _fieldSnapshotUpdatable = new bool?[cursor.Columns.Count];
                Array.Fill(_fieldSnapshotUpdatable, false);
                _unresolvedFieldSnapshot = null;
                _fieldSnapshotHostContext = currentHost;
                _fieldSnapshotMaterialized = true;
                return null;
            }
            var cols = new ResultColumn[plan.Columns.Count];
            var flags = new bool?[plan.Columns.Count];
            for (int i = 0; i < cols.Length; i++)
            {
                cols[i] = plan.Columns[i];
                flags[i] = plan.TryColumnDataUpdatable(i, ResultKind.Dynaset, out _);
            }
            _fieldSnapshot = cols;
            _fieldSnapshotUpdatable = flags;
            _unresolvedFieldSnapshot = null;
            _fieldSnapshotHostContext = currentHost;
            _fieldSnapshotMaterialized = true;
            return null;
        }
        if (UnresolvedColumnsList() is { Count: > 0 } unresolved)
        {
            _fieldSnapshot = null;
            _fieldSnapshotUpdatable = null;
            _unresolvedFieldSnapshot = [.. unresolved];
            _fieldSnapshotHostContext = currentHost;
            _fieldSnapshotMaterialized = true;
            return null;
        }
        QueryFamily? family = EffectiveFamily;
        return CallResult.Fail(Failure.NotImplemented(_planFailure is { } f
            ? $"QueryDef.Fields of '{CurrentName}' whose SQL does not bind here: {f.NotModelled ?? f.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)} {f.Message}"
            : $"QueryDef.Fields of a {family?.ToString() ?? "unclassified"} query (the binder reads SELECT; W-06, W-07)"));
    }

    internal bool? SnapshotColumnDataUpdatable(int ordinal) =>
        _fieldSnapshotUpdatable is { } flags && (uint)ordinal < (uint)flags.Length ? flags[ordinal] : null;

    internal bool HasUnresolvedColumns() =>
        (Plan() is null && UnresolvedColumnsList() is { Count: > 0 })
        || (Plan() is { Columns.Count: > 0 } plan
            && plan.Columns.Any(c => c is { Origin: ColumnOrigin.Parameter, TypeRule: ColumnTypeRule.NotModelled, FieldType: null }));

    /// <summary>The bound statement's parameters (a select's or an action's), or null when neither bound.</summary>
    private IReadOnlyList<Sql.QueryParameter>? BoundParameters => _plan?.Parameters ?? _action?.Parameters;

    /// <summary>The value assigned to parameter <paramref name="index"/>, or false if <paramref name="index"/> is out of range (DAO-QUERY: an untouched Parameter reads Empty).</summary>
    public bool TryGetParameterValue(int index, out NativeVariant? value)
    {
        if ((uint)index >= (uint)_values.Length)
        {
            value = null;
            return false;
        }
        value = _values[index];
        return true;
    }

    /// <summary>Keep an adapted value (owned by this QueryDef), freeing the one it replaces; releases <paramref name="adapted"/> and returns false if <paramref name="index"/> is out of range.</summary>
    public bool TrySetParameterValue(int index, NativeVariant adapted, bool unusableTextValue = false)
    {
        if ((uint)index >= (uint)_values.Length)
        {
            SqlParameters.Release(ref adapted);
            return false;
        }
        if (_values[index] is { } old)
        {
            SqlParameters.Release(ref old);
        }
        _values[index] = adapted;
        if ((uint)index < (uint)_unusableTextParameter.Length)
        {
            _unusableTextParameter[index] = unusableTextValue;
        }
        return true;
    }

    private IReadOnlyList<NativeVariant?> EffectiveParameterValues()
    {
        bool anyUnusable = false;
        for (int i = 0; i < _unusableTextParameter.Length; i++)
        {
            if (_unusableTextParameter[i])
            {
                anyUnusable = true;
                break;
            }
        }
        if (!anyUnusable)
        {
            return _values;
        }
        NativeVariant?[] copy = (NativeVariant?[])_values.Clone();
        for (int i = 0; i < _unusableTextParameter.Length && i < copy.Length; i++)
        {
            if (_unusableTextParameter[i])
            {
                copy[i] = null;
            }
        }
        return copy;
    }

    /// <summary>
    /// QueryDef.Fields before an open: bound columns for SELECT (qualified.md SQL-META); empty (Count 0) for
    /// non-row-returning families (r-cat-1b/qd-view-update, qd-view-passthrough, qd-view-delete, qd-view-append,
    /// qd-view-make-table, qd-view-ddl).
    /// </summary>
    private CallResult FieldsCollection()
    {
        QueryFamily? family = EffectiveFamily;
        if (family is QueryFamily.Update or QueryFamily.Delete or QueryFamily.Append or QueryFamily.MakeTable
            or QueryFamily.DataDefinition or QueryFamily.PassThrough)
        {
            _fields = null;
            if (_emptyFields is { } existingEmpty)
            {
                return Object(existingEmpty);
            }
            var createdEmpty = new DefinitionCollection(
                DaoTypes.Fields,
                "DAO.Fields",
                Database,
                [],
                (c, i) => throw new InvalidOperationException("no fields"),
                parentOwner: this,
                onParentReleased: ClearEmptyFieldsCache)
            {
                IsOwnerInvalid = () => Invalid,
            };
            _emptyFields = createdEmpty;
            CallResult emptyResult = Object(createdEmpty);
            createdEmpty.Release();
            return emptyResult;
        }
        if (!ReferenceEquals(_fieldSnapshotHostContext, Database.EffectiveHostContext) && _fieldSnapshotMaterialized)
        {
            ClearFieldsSnapshot();
        }
        // r-wire/ident-collections calls 24-25; r-q120-dao-field-info-and-querydef-fields/qdf-schema-alter-*:
        // QueryDef.Fields returns the same COM identity while held and materializes lazily on first Count/Item/enumeration.
        if (_fields is not null)
        {
            return Object(_fields);
        }
        var fields = new QueryFieldsObject(this);
        _fields = fields;
        CallResult result = Object(fields);
        fields.Release();
        return result;
    }

    internal void FieldsReleased(QueryFieldsObject fields)
    {
        if (ReferenceEquals(_fields, fields))
        {
            _fields = null;
        }
    }

    private void ClearEmptyFieldsCache(DefinitionCollection collection)
    {
        if (ReferenceEquals(_emptyFields, collection))
        {
            _emptyFields = null;
        }
    }

    private void ClearParametersCache(DefinitionCollection collection)
    {
        if (ReferenceEquals(_parameters, collection))
        {
            _parameters = null;
        }
    }

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }

    /// <summary>
    /// Execute(Options): a row-returning query (select, crosstab, union) is 3065 from DAO.QueryDef, before any parameter is
    /// asked for (r-cat-1b/qd-execute-on-row-returning: QSel, QXtab, QUni, QParam). A delete, update or append query runs
    /// its bound plan with this QueryDef's parameter values (missing ones: 3061 from DAO.QueryDef,
    /// r-cat-1b/qd-execute-param-action; temporary INSERT: r-q-wire/feff-accdb-param).
    /// </summary>
    private CallResult Execute(nint optionsArg)
    {
        if (_rolledBackInvalid)
        {
            // r-txn-1b/temp-querydef-execute-rollback call 22 & temp-querydef-parameter-rollback call 23:
            // Execute(128) on an UPDATE temporary QueryDef after depth-1 rollback clears RecordsAffected to 0 and fails 3420 from DAO.QueryDef.
            if (EffectiveFamily == QueryFamily.Update && optionsArg != 0 && Args.Int32(optionsArg, omitted: null) == 128)
            {
                _recordsAffected = 0;
                return Fail(3420, DaoErrors.ObjectInvalid);
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.Txn.TempQueryDefAfterRollback",
                "QueryDef.Execute with unrecorded arguments or query family on a temporary QueryDef after rollback"));
        }
        QueryFamily? family = EffectiveFamily;
        if (family is QueryFamily.Select or QueryFamily.Crosstab or QueryFamily.Union
            || (family == QueryFamily.PassThrough && _mode == QueryDefMode.Saved))
        {
            if (Database.PendingDeferredTableDefRefusal("NotModelled.ExecuteWithPendingDeferredTableDef", "QueryDef.Execute") is { } deferredRefusal)
            {
                return deferredRefusal;
            }
            _recordsAffected = 0;
            return Fail(3065, SelectRoute.CannotExecuteSelect);
        }
        if (Args.Int32(optionsArg, omitted: 0) is not { } options)
        {
            // r-wire/opt-querydef-calls calls 11-12: VT_NULL Options fails DAO 3421 from DAO.QueryDef without IErrorInfo
            // and leaves RecordsAffected unchanged.
            return Args.TypeOf(optionsArg) == VarType.Null
                ? Fail(3421, DaoErrors.ConversionError)
                : CallResult.Fail(Failure.NotImplemented("QueryDef.Execute with an Options argument that is not numeric (not recorded)"));
        }
        Plan();
        if (HasParameterTypeMismatch())
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryDefExecuteAfterParameterTypeChange",
                "executing a QueryDef after QueryDef.SQL changed a surviving parameter's declared type is not recorded (r-cat-1/held-sql-replace)"));
        }
        if (_action is { } action)
        {
            // r-fix-wire-ado/create-param #1078-#1132: LongText unusable BSTRs keep/read Parameter.Value, then fail 3061 on Execute.
            // evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb (20a9cbf2ff.a2 #192): saved shared ACCDB
            // Append QueryDef Execute(128) at depth 0 admits the recorded BigInt INSERT VALUES shape.
            bool allowRecordedDaoBigIntParameters = _mode == QueryDefMode.Saved
                && EffectiveFamily == QueryFamily.Append
                && Database.Profile.IsAce
                && !Database.Exclusive
                && !Database.ReadOnly
                && !Database.InheritedWritable
                && Database.Workspace.Transactions.Depth == 0
                && options == 128;
            return ActionRoute.Execute(Database, this, action, options, EffectiveParameterValues(), ref _recordsAffected, allowRecordedDaoBigIntParameters);
        }
        if (_planFailure is { } failure)
        {
            return ActionRoute.Failed(Database, this, failure, ref _recordsAffected);
        }
        if (_mode == QueryDefMode.Saved)
        {
            return ActionRoute.ExecuteSaved(Database, this, _query!, options, null, ref _recordsAffected);
        }
        return CallResult.Fail(Failure.NotImplemented($"QueryDef.Execute of an unsaved {family?.ToString() ?? "unclassified"} query"));
    }

    /// <summary>A built-in the blob stores (flag 01: ODBCTimeout, MaxRecords), else the value ACE shows for an unset one.</summary>
    private CallResult StoredOr(string name, CallResult unset)
    {
        if (_mode != QueryDefMode.Saved)
        {
            return unset;
        }
        if (_storedFailure is { } failure)
        {
            return CallResult.Fail(Failure.NotImplemented($"QueryDef.{name} when the property blob cannot be read: {failure}"));
        }
        StoredProperty? stored = _stored?.Properties.FirstOrDefault(p => p.Name == name);
        return stored is null ? unset : PropertyObject.StoredValue(stored);
    }

    /// <summary>
    /// Parameters (qualified.md R-DAO-1 DAO-QUERY, R-SQL-3 SQL-META parameters): works on both Saved and Temporary
    /// QueryDefs. Pass-through and DDL queries have none (Count 0).
    /// </summary>
    private CallResult ParametersCollectionResult()
    {
        if (_parameters is { } existing)
        {
            if (IsPlanStale)
            {
                Plan();
            }
            return Object(existing);
        }
        DefinitionCollection created = CreateParametersCollection();
        _parameters = created;
        CallResult result = Object(created);
        created.Release();
        return result;
    }

    private DefinitionCollection CreateParametersCollection()
    {
        QueryFamily? family = EffectiveFamily;
        if (family is QueryFamily.PassThrough or QueryFamily.DataDefinition)
        {
            return new DefinitionCollection(
                DaoTypes.Parameters,
                "DAO.Parameters",
                Database,
                [],
                (c, i) => throw new InvalidOperationException("no parameters"),
                parentOwner: this,
                onParentReleased: ClearParametersCache)
            {
                ClosedSource = "DAO.QueryDef", // 3420 after Close from the owner (r-dao-1-err-1/life-database-workspace-close)
                IsOwnerInvalid = () => Invalid,
            };
        }
        Plan();
        if (BoundParameters is not { } parameters)
        {
            // evidence/r-expr-1/a-optional-arguments (7b1e2e3cf6.a1 #84.count, #85, #123.count, #124):
            // Both Crosstab and Select QueryDefs surface deterministic ACE bind failures on Parameters.Count / Item.
            bool deny = family is QueryFamily.Crosstab or QueryFamily.Select && _planFailure is { IsNotModelled: false };
            return new DefinitionCollection(
                DaoTypes.Parameters,
                "DAO.Parameters",
                Database,
                [],
                (c, i) => throw new InvalidOperationException("no parameters"),
                parentOwner: this,
                onParentReleased: ClearParametersCache)
            {
                ClosedSource = "DAO.QueryDef",
                IsOwnerInvalid = () => Invalid,
                Denied = deny ? (_planFailure!.Number, _planFailure.Message) : null,
                Gap = deny ? null : _planFailure is { } f
                    ? $"the Parameters of '{CurrentName}' whose SQL does not bind here: {f.NotModelled ?? f.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)} {f.Message}"
                    : $"the Parameters of a {family?.ToString() ?? "unclassified"} query (the binder reads SELECT; W-07/actions)",
            };
        }
        SqlFailure? declarations = _plan?.ParametersFailure ?? _action?.ParametersFailure;
        if (!TryFilterVisibleParameters(parameters, out List<(Sql.QueryParameter Param, int BoundIndex)> visible, out string? questionVisibilityGap))
        {
            return new DefinitionCollection(
                DaoTypes.Parameters,
                "DAO.Parameters",
                Database,
                [],
                (c, i) => throw new InvalidOperationException("no parameters"),
                parentOwner: this,
                onParentReleased: ClearParametersCache)
            {
                ClosedSource = "DAO.QueryDef",
                IsOwnerInvalid = () => Invalid,
                Gap = questionVisibilityGap,
            };
        }
        var exactParamNames = new CollectionNames([.. visible.Select(v => v.Param.Name)]);
        return new DefinitionCollection(
            DaoTypes.Parameters,
            "DAO.Parameters",
            Database,
            [.. visible.Select(v => Unbracketed(v.Param.Name))],
            (c, i) => new ParameterObject(c, this, visible[i].Param, visible[i].BoundIndex),
            parentOwner: this,
            onParentReleased: ClearParametersCache)
        {
            ClosedSource = "DAO.QueryDef", // 3420 after Close from the owner (r-dao-1-err-1/life-database-workspace-close)
            IsOwnerInvalid = () => Invalid,
            // evidence/r-fix-expr-sql/parameters-values-set call 26 & d131660665.a1 calls 72-74:
            // implicit bracketed parameter "[p]" resolves both by "[p]" and by unbracketed "p".
            AlternateNameLookup = name => exactParamNames.Find(name),
            Gap = declarations is { IsNotModelled: true } open ? $"{open.NotModelled}: {open.Message}" : null,
            CountDenied = declarations is { IsNotModelled: false } ace ? (ace.Number, ace.Message) : null,
            ItemGap = declarations is { IsNotModelled: false } ? "Parameters.Item of a statement declaring one name with two types (Count fails 3060; Item is not recorded)" : null,
        };
    }

    /// <summary>The name a parameter is looked up by: without outer brackets on a single bracketed segment (multi-segment bracketed paths stay intact).</summary>
    private static string Unbracketed(string name) =>
        name is ['[', .., ']'] && name.IndexOf(']', 1) == name.Length - 1 ? name[1..^1] : name;

    /// <summary>
    /// The 14 built-ins, then the stored ones (r-cat-1/querydefs QProp: Description, Text, after Prepare). A row-returning
    /// single-table SELECT also lists its table's properties (R-PRESERVE-1 PRES-QUERY-PROPS); where that table stores
    /// any, the inherited entries are not modelled.
    /// </summary>
    private CallResult PropertiesCollection()
    {
        if (_mode != QueryDefMode.Saved)
        {
            return PropertiesObject.CachedResult(
                ref _properties,
                () => new PropertiesObject(this, BuiltInProperties.QueryDef, holdsOwner: true, onOwnerReleased: ClearPropertiesCache));
        }
        if (_storedFailure is { } failure)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Properties when the property blob cannot be read: " + failure));
        }
        PropertyMap? inherited = Database.InheritedTableProperties(_query!, out string? inheritedFailure);
        if (inheritedFailure is not null)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Properties when the source table's property blob cannot be read: " + inheritedFailure));
        }
        return PropertiesObject.CachedResult(ref _properties, () =>
        {
            var host = new PropertyMutationHost(
                Append: prop => MutateUserProperty(prop.Name, prop, isAppend: true),
                Update: prop => MutateUserProperty(prop.Name, prop, isAppend: false),
                Delete: name => MutateUserProperty(name, propertyValue: null, isAppend: false),
                Refresh: () =>
                {
                    Database.RefreshIfPageTimeoutExpired();
                    CatalogEntry entry = Database.Catalog.Entries.FirstOrDefault(e => e.Id == _query!.Entry.Id) ?? _query!.Entry;
                    _stored = Database.StoredProperties(entry, out _storedFailure);
                    if (_storedFailure is { } refreshFailure)
                    {
                        return (null, CallResult.Fail(Failure.NotImplemented("QueryDef.Properties when the property blob cannot be read: " + refreshFailure)));
                    }
                    PropertyMap? refreshedInherited = Database.InheritedTableProperties(_query!, out string? refreshedInheritedFailure);
                    if (refreshedInheritedFailure is not null)
                    {
                        return (null, CallResult.Fail(Failure.NotImplemented("QueryDef.Properties when the source table's property blob cannot be read: " + refreshedInheritedFailure)));
                    }
                    return (BuiltInProperties.WithInherited(BuiltInProperties.QueryDef, _stored, refreshedInherited), null);
                });
            return new PropertiesObject(
                this,
                BuiltInProperties.WithInherited(BuiltInProperties.QueryDef, _stored, inherited),
                host,
                holdsOwner: true,
                onOwnerReleased: ClearPropertiesCache);
        });
    }

    private CallResult MutateUserProperty(string propertyName, StoredProperty? propertyValue, bool isAppend)
    {
        CatalogEntry entry = Database.Catalog.Entries.FirstOrDefault(e => e.Id == _query!.Entry.Id) ?? _query!.Entry;
        CallResult result = Database.MutateUserProperty(entry.Root, $"QueryDef '{CurrentName}'", PropertySectionKind.ObjectValues, "", propertyName, propertyValue, isAppend);
        if (result.Failure is null)
        {
            _stored = Database.StoredProperties(entry, out _storedFailure);
        }
        return result;
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _released = true;
        _emptyFields = null;
        _properties = null;
        ResetPlan(detachParameters: true);
        if (_owner is not null)
        {
            _owner.Released(this);
            _owner.Release();
        }
        else
        {
            if (_temporaryOpenLevels is not null)
            {
                _database.ForgetTemporaryQueryDef(this);
            }
            if (ObjectId is int objectId)
            {
                _database.ForgetPendingQueryDef(objectId, this);
            }
            _database.Release();
        }
    }

    private bool TryFilterVisibleParameters(
        IReadOnlyList<Sql.QueryParameter> parameters,
        out List<(Sql.QueryParameter Param, int BoundIndex)> visible,
        out string? gap)
    {
        visible = new List<(Sql.QueryParameter Param, int BoundIndex)>(parameters.Count);
        gap = null;
        int questionCount = 0;
        int declaredCount = 0;
        int undeclaredNamedCount = 0;
        for (int i = 0; i < parameters.Count; i++)
        {
            Sql.QueryParameter p = parameters[i];
            if (p.Declared)
            {
                declaredCount++;
            }
            else if (p.Name == "?")
            {
                questionCount++;
            }
            else
            {
                undeclaredNamedCount++;
            }
        }
        if (questionCount == 0)
        {
            for (int i = 0; i < parameters.Count; i++)
            {
                visible.Add((parameters[i], i));
            }
            return true;
        }
        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 197-274):
        // On ACCDB saved SELECT QueryDefs with positional '?' markers:
        // - Q_ParamQ ('?' only, no declared/named params): Parameters exposes 0 items (Item(0) -> 3265, OpenRecordset -> 3061 Expected N).
        // - Q_ParamDeclQ (PARAMETERS + '?' only, no undeclared named params): Parameters exposes only declared params (OpenRecordset -> 3061 Expected decl+q).
        // - Q_ParamMixed (single '?' + undeclared named param, no PARAMETERS): Parameters exposes both "?" and the named param so OpenRecordset executes cleanly.
        if (!Database.Profile.IsAce || _mode != QueryDefMode.Saved || EffectiveFamily != QueryFamily.Select)
        {
            gap = $"NotModelled.QueryDefQuestionParameterVisibility: positional '?' visibility in QueryDef.Parameters on {(Database.Profile.IsAce ? "ACCDB" : "MDB")} {_mode} {EffectiveFamily?.ToString() ?? "unclassified"} query is not recorded";
            return false;
        }
        if (undeclaredNamedCount == 0)
        {
            for (int i = 0; i < parameters.Count; i++)
            {
                if (parameters[i].Declared)
                {
                    visible.Add((parameters[i], i));
                }
            }
            return true;
        }
        if (declaredCount == 0 && questionCount == 1)
        {
            for (int i = 0; i < parameters.Count; i++)
            {
                visible.Add((parameters[i], i));
            }
            return true;
        }
        gap = $"NotModelled.QueryDefQuestionParameterVisibility: positional '?' visibility in QueryDef.Parameters with {declaredCount} declared, {undeclaredNamedCount} undeclared named, and {questionCount} '?' marker(s) is not recorded";
        return false;
    }
}

/// <summary>
/// A Parameter of a select QueryDef (qualified.md R-DAO-1 DAO-QUERY; d1e/query-parameter-values): Name as declared, Type
/// its DAO type, Direction 1 (dbParamInput) for a declared one, and Value: VT_EMPTY until assigned, then the value as
/// <see cref="SqlParameters.Adapt"/> converts it to the declared type (Empty reads VT_I4 0 for a Long, Null VT_NULL, "2"
/// VT_I4 2). A value the type refuses is 3421 "Data type conversion error." from DAO.Parameter without an IErrorInfo and
/// keeps the old value; a value Adapt does not model is named.
/// </summary>
internal sealed unsafe class ParameterObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Parameter;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, p => Text(p._parameter.Name)))
        .Get("Type", (self, args) => Live(self, p => Int16(p._parameter.DaoType)))
        // r-q77-lab-ready-gate/...d131660665.a1 calls 60, 65, 70: implicit bracketed parameters also report Direction = 1 (dbParamInput).
        .Get("Direction", (self, args) => Live(self, p => Int16(1)))
        .Get("Value", (self, args) => Live(self, p => !p._query.TryGetParameterValue(p._boundIndex, out NativeVariant? value)
            ? p.Fail(3420, DaoErrors.ObjectInvalid)
            : value is { } existing ? SqlResults.Of(existing, "Parameter.Value") : CallResult.OfScalar(VarType.Empty, 0)))
        .Put("Value", (self, args) => { nint value = args[^1]; return Live(self, p => p.Assign(value)); })
        .Get("Properties", (self, args) => Live(self, p => p.PropertiesCollection()));

    private readonly DefinitionCollection _owner;
    private readonly QueryDefObject _query;
    private readonly Sql.QueryParameter _parameter;
    private int _boundIndex;
    private bool _invalidated;
    private PropertiesObject? _properties;

    public ParameterObject(DefinitionCollection owner, QueryDefObject query, Sql.QueryParameter parameter, int boundIndex) : base(Decl, Vtable, owner.Engine, "DAO.Parameter")
    {
        _owner = owner;
        _query = query;
        _parameter = parameter;
        _boundIndex = boundIndex;
        owner.AddRef();
        query.AddRef(); // its value lives on the QueryDef (CAT-V: one instance's values are shared by its Parameters)
    }

    public Sql.QueryParameter ParameterInfo => _parameter;

    public int BoundIndex => _boundIndex;

    public void Rebind(int boundIndex) => _boundIndex = boundIndex;

    /// <summary>Permanently invalidate this Parameter wrapper after a SQL rewrite drops its name (r-dao-1-err-1/query-sql-rewrite).</summary>
    public void Invalidate() => _invalidated = true;

    private CallResult Assign(nint value)
    {
        // Dispatch.cs translates VT_ERROR DISP_E_PARAMNOTFOUND (Missing) to 0 for VT_VARIANT parameters;
        // also check raw/ByRef VT_ERROR DISP_E_PARAMNOTFOUND directly.
        // r-expr-1/a-parameter-inputs (d375f6c653.a1 calls 30-31 [Long], 109-110 [Text], 172-173 [undeclared Text]):
        // assigning Missing (VT_ERROR -2147352572) stores VT_NULL.
        if (value == 0 || TypedCall.IsMissing(Args.Cell(value)))
        {
            return AssignMissing();
        }
        NativeVariant incoming = ByRefValues.Dereference(Args.Cell(value));
        if (incoming.Type == VarType.Error && *(int*)&incoming.Int64 == HResults.DISP_E_PARAMNOTFOUND)
        {
            return AssignMissing();
        }
        if (_parameter.DaoType == 20 && incoming.Type == VarType.I4)
        {
            // evidence/r-q79-ready-gate/querydef-bigint-dt2-sql-readback (121853796c.a1 calls 78-80):
            // DateTime2 parameter (DaoType 20, colliding with dbDecimal) coerces VT_I4 to VT_DECIMAL on Value put/get
            // and still behaves as unbound 3061 ("Too few parameters. Expected 1.") at OpenRecordset.
            NativeVariant src = incoming;
            if (!OwnedVariant.TryChangeScalar(&src, VarType.Decimal, _owner.Database.Sql.Context.Lcid, out NativeVariant decValue, out _))
            {
                return Fail(3421, SqlParameters.ConversionError);
            }
            return _query.TrySetParameterValue(_boundIndex, decValue, unusableTextValue: false)
                ? CallResult.Nothing
                : Fail(3420, DaoErrors.ObjectInvalid);
        }
        if (_parameter.DaoType == 10
            && incoming.Type is VarType.I2 or VarType.UI1 or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Bool or VarType.Date)
        {
            // r-expr-1/a-parameter-inputs (d375f6c653.a1 #212-253: R8, Bool -> "-1", Date -> "06:00:00", Currency, UI1, I2),
            // r-expr-1/b-floating-fidelity (c580cdca94.a1 #100-149: R8/R4 -0 -> "-0", R8 NaN -> "nan", +Inf -> "inf", -Inf -> "-inf", subnormals),
            // r-expr-1/b-integer-conversion (4a417fa48a.a1 #106-155: R8 15-digit rounding, Currency),
            // r-expr-1/c-date-payloads (28a1b72090.a1 #160-189: Date -0.25/0.25 -> "06:00:00", R8 -0.25/0.25),
            // r-sql-13b/params-value-readback (1f3eed4e11.a1 #270/#276) & r-sql-13b/params-values-other (17ff544a8f.a1 #270/#334/#350) for declared Text:
            // DAO Text parameters coerce these scalars to VT_BSTR under the session LCID (flags=0 so Bool -> "-1"/"0").
            if (incoming.Type == VarType.R4 && !float.IsFinite(BitConverter.Int32BitsToSingle((int)incoming.Int64)))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.ParameterValue",
                    $"a non-finite VT_R4 value for a parameter of DAO type {_parameter.DaoType}"));
            }
            if (!TryCoerceTextScalar(incoming, _owner.Database.Sql.Context.Lcid, out NativeVariant textValue))
            {
                return Fail(3421, SqlParameters.ConversionError);
            }
            if (Bstrs.Chars(textValue.Pointer).Length > 255)
            {
                SqlParameters.Release(ref textValue);
                return Fail(3271, DaoErrors.InvalidPropertyValue);
            }
            return _query.TrySetParameterValue(_boundIndex, textValue, unusableTextValue: false)
                ? CallResult.Nothing
                : Fail(3420, DaoErrors.ObjectInvalid);
        }
        bool unusableTextForSelect = false;
        if (_parameter.DaoType is 10 or 12 && incoming.Type == VarType.Bstr)
        {
            if (Bstrs.Chars(incoming.Pointer).Length > 255)
            {
                // r-fix-wire-ado/param-select-text-fresh #231, create-param #1022, #1148, #1166, #1184, #1202:
                // assigning a BSTR longer than 255 UTF-16 code units to Text or LongText Parameter.Value fails 3271 without IErrorInfo.
                return Fail(3271, DaoErrors.InvalidPropertyValue);
            }
            uint byteLen = DaoLongValueChunks.BstrByteLength(incoming.Pointer);
            if (_parameter.DaoType == 10 && byteLen > 0 && (byteLen & 1) != 0)
            {
                // r-def-expr-sql/str-parameter-compare-and-length (4eef9022d1.a1 #178-#181: 3-byte 410042 -> "A", LenB=2),
                // r-fix-wire-ado/param-select-text-fresh (#167-#173: 1-byte 41 -> "", #183-#189: 3-byte 410042 -> "A",
                // #199-#205: 3-byte fffefd -> "\uFEFF"): DAO Text (DaoType 10) truncates odd-byte BSTRs to whole UTF-16
                // code units (byteLen & ~1) on assignment; 1-byte odd BSTR stores empty VT_BSTR "", not VT_NULL.
                NativeVariant truncated = MakeOwnedBstrVariant(new string(Bstrs.Chars(incoming.Pointer)));
                return _query.TrySetParameterValue(_boundIndex, truncated, unusableTextValue: false)
                    ? CallResult.Nothing
                    : Fail(3420, DaoErrors.ObjectInvalid);
            }
            if (_parameter.DaoType == 12 && byteLen > 0 && IsUnusableTextBstr(incoming.Pointer, byteLen))
            {
                // r-fix-wire-ado/param-select-text-fresh #279-315: LongText (DaoType 12) lone UTF-16 surrogates (0xD800/0xDC00)
                // and odd-byte BSTR (0x41) keep/read Parameter.Value, then fail 3061 at QueryDef.OpenRecordset; Text (10) opens cleanly (#103-210).
                unusableTextForSelect = true;
            }
        }
        SqlFailure? refused = SqlParameters.Adapt(_parameter, incoming, _owner.Database.Sql.Context, out NativeVariant adapted);
        if (refused is not null)
        {
            return refused.IsNotModelled ? CallResult.Fail(Failure.NotModelled(refused.NotModelled!, refused.Message)) : Fail(refused.Number, refused.Message);
        }
        return _query.TrySetParameterValue(_boundIndex, adapted, unusableTextForSelect)
            ? CallResult.Nothing
            : Fail(3420, DaoErrors.ObjectInvalid);
    }

    private CallResult AssignMissing()
    {
        if (_parameter.DaoType is 4 or 10)
        {
            return _query.TrySetParameterValue(_boundIndex, new NativeVariant { Vt = (ushort)VarType.Null }, unusableTextValue: false)
                ? CallResult.Nothing
                : Fail(3420, DaoErrors.ObjectInvalid);
        }
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.ParameterValue",
            $"a Missing (VT_ERROR DISP_E_PARAMNOTFOUND) value for a parameter of DAO type {_parameter.DaoType}"));
    }

    private static bool TryCoerceTextScalar(in NativeVariant incoming, uint lcid, out NativeVariant result)
    {
        // r-expr-1/b-floating-fidelity (c580cdca94.a1 #100-133): ACE formats negative zero as "-0",
        // NaN as "nan", +Infinity as "inf", and -Infinity as "-inf".
        if (incoming.Type == VarType.R8)
        {
            double d = incoming.Double;
            if (double.IsNaN(d))
            {
                result = MakeOwnedBstrVariant("nan");
                return true;
            }
            if (double.IsPositiveInfinity(d))
            {
                result = MakeOwnedBstrVariant("inf");
                return true;
            }
            if (double.IsNegativeInfinity(d))
            {
                result = MakeOwnedBstrVariant("-inf");
                return true;
            }
            if (BitConverter.DoubleToInt64Bits(d) == unchecked((long)0x8000_0000_0000_0000L))
            {
                result = MakeOwnedBstrVariant("-0");
                return true;
            }
        }
        else if (incoming.Type == VarType.R4)
        {
            int bits = (int)incoming.Int64;
            if (bits == unchecked((int)0x8000_0000))
            {
                result = MakeOwnedBstrVariant("-0");
                return true;
            }
        }
        NativeVariant src = incoming;
        using OwnedVariant? converted = OwnedVariant.ChangeType(&src, VarType.Bstr, lcid, 0, out int hr);
        if (converted is null || hr < 0)
        {
            result = default;
            return false;
        }
        NativeVariant owned = default;
        converted.TransferTo(&owned);
        result = owned;
        return true;
    }

    private static NativeVariant MakeOwnedBstrVariant(string text)
    {
        using OwnedVariant owned = OwnedVariant.FromText(text);
        NativeVariant cell = default;
        owned.TransferTo(&cell);
        return cell;
    }

    private static bool IsUnusableTextBstr(nint bstr, uint byteLen)
    {
        if ((byteLen & 1) != 0)
        {
            return true;
        }
        ReadOnlySpan<char> chars = Bstrs.Chars(bstr);
        for (int i = 0; i < chars.Length; i++)
        {
            char ch = chars[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= chars.Length || !char.IsLowSurrogate(chars[i + 1]))
                {
                    return true;
                }
                i++;
            }
            else if (char.IsLowSurrogate(ch))
            {
                return true;
            }
        }
        return false;
    }

    public override bool Invalid => _invalidated || _query.Invalid;

    protected override OperationTable Table => Operations;

    private static CallResult Live(ComObject self, Func<ParameterObject, CallResult> op)
    {
        var p = (ParameterObject)self;
        return p.Invalid ? p.Fail(3420, DaoErrors.ObjectInvalid) : op(p);
    }

    private CallResult PropertiesCollection() =>
        PropertiesObject.CachedResult(
            ref _properties,
            () => new PropertiesObject(this, BuiltInProperties.Parameter((short)_parameter.DaoType), holdsOwner: true, onOwnerReleased: ClearPropertiesCache));

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _properties = null;
        _owner.Released(this);
        _owner.Release();
        _query.Release();
    }
}

/// <summary>
/// QueryDef.Fields of a row-returning query (qualified.md R-SQL-3 SQL-META;
/// <c>evidence/r-q120-dao-field-info-and-querydef-fields/qdf-lifecycle-*</c>, <c>qdf-schema-alter-*</c>,
/// <c>qdf-transform-projections-*</c>): lazily materialized on first <c>Count</c>/<c>Item</c>/enumeration (independent
/// of <c>OpenRecordset</c>/<c>Close</c>), cached on the <c>QueryDef</c> until <c>Fields.Refresh()</c>, with held
/// <c>Field</c> COM identity tracked by column name (<c>3420</c> when dropped after <c>Refresh()</c>).
/// </summary>
internal sealed unsafe class QueryFieldsObject : DaoObject, IDaoEnumerableCollection
{
    private static readonly InterfaceDecl Decl = DaoTypes.Fields;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => Live(self, f => f.CountResult()))
        .Get("Item", (self, args) => { nint index = args[0]; return Live(self, f => f.Item(index)); })
        .Method("_NewEnum", (self, args) => Live(self, f => f.NewEnumChecked()))
        .Method("Append", (self, args) => { nint arg = args[0]; return Live(self, f => f.Append(arg)); })
        .Method("Delete", (self, args) => Live(self, f => f.Fail(3273, DaoErrors.MethodNotApplicable))) // r-dao-1b/coll-append-delete-unsupported call 38
        .Method("Refresh", (self, args) => Live(self, f => f.Refresh()));

    private readonly record struct FieldIdentityKey(string Name, int Occurrence);

    private sealed class FieldIdentityKeyComparer : IEqualityComparer<FieldIdentityKey>
    {
        public static readonly FieldIdentityKeyComparer Instance = new();

        public bool Equals(FieldIdentityKey x, FieldIdentityKey y) =>
            x.Occurrence == y.Occurrence && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(FieldIdentityKey obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name), obj.Occurrence);
    }

    private IReadOnlyList<ResultColumn>? _namesFor;
    private IReadOnlyList<QueryDefObject.UnresolvedQueryColumn>? _unresolvedNamesFor;
    private CollectionNames? _names;
    private int _heldGeneration;
    private readonly Dictionary<FieldIdentityKey, QueryFieldObject> _held = new(FieldIdentityKeyComparer.Instance);

    /// <summary>A collection per Fields get; holds its QueryDef, whose lazily materialized snapshot its columns are.</summary>
    public QueryFieldsObject(QueryDefObject query) : base(Decl, Vtable, query.Engine, "DAO.Fields")
    {
        Query = query;
        _heldGeneration = query.SqlGeneration;
        query.AddRef();
    }

    protected override void OnFinalRelease()
    {
        Query.FieldsReleased(this);
        Query.Release();
    }

    public QueryDefObject Query { get; }

    public IReadOnlyList<ResultColumn> Columns => Query.FieldSnapshotColumns ?? [];

    public IReadOnlyList<QueryDefObject.UnresolvedQueryColumn> UnresolvedColumns =>
        Query.FieldSnapshotColumns is null ? Query.UnresolvedFieldSnapshotColumns ?? [] : [];

    public int ColumnCount => Columns is { Count: > 0 } cols ? cols.Count : UnresolvedColumns.Count;

    public override bool Invalid => Query.Invalid;

    protected override OperationTable Table => Operations;

    public static CallResult Live<T>(T self, Func<T, CallResult> op, QueryDefObject query) where T : DaoObject =>
        query.Invalid ? self.Fail(3420, DaoErrors.ObjectInvalid) : op(self);

    private static CallResult Live(ComObject self, Func<QueryFieldsObject, CallResult> op)
    {
        var f = (QueryFieldsObject)self;
        return Live(f, op, f.Query);
    }

    private CallResult? EnsureMaterialized()
    {
        if (_heldGeneration != Query.SqlGeneration)
        {
            _heldGeneration = Query.SqlGeneration;
            _namesFor = null;
            _unresolvedNamesFor = null;
            _names = null;
            _held.Clear();
        }
        CallResult? error = Query.MaterializeFieldsSnapshot(this, isRefresh: false);
        if (error is not null)
        {
            return error;
        }
        SyncNames();
        return null;
    }

    private CallResult CountResult() =>
        EnsureMaterialized() is { } err ? err : Int16(ColumnCount);

    private CallResult NewEnumChecked() =>
        EnsureMaterialized() is { } err ? err : NewEnumResult(this);

    private CallResult Append(nint arg)
    {
        // evidence/r-q120-dao-field-info-and-querydef-fields/qdf-lifecycle-{accdb,mdb} calls 2217-2228:
        // Missing -> 3001 with IErrorInfo; Null -> 3421 with IErrorInfo; live DAO Field -> 3273 without IErrorInfo.
        if (arg == 0)
        {
            return Fail(3001, DaoErrors.InvalidArgument, publishesErrorInfo: true);
        }
        VarType vt = Args.TypeOf(arg);
        if (vt == VarType.Null)
        {
            return Fail(3421, DaoErrors.ConversionError, publishesErrorInfo: true);
        }
        if (Args.ObjectOf<DaoObject>(arg) is { } obj && ReferenceEquals(obj.Declaration, DaoTypes.Field3))
        {
            return Fail(3273, DaoErrors.MethodNotApplicable);
        }
        return CallResult.Fail(Failure.NotModelled(
            "NotModelled.QueryDefFieldsAppend",
            $"QueryDef.Fields.Append with argument VarType {vt} is not recorded"));
    }

    private CallResult Refresh()
    {
        if (_heldGeneration != Query.SqlGeneration)
        {
            _heldGeneration = Query.SqlGeneration;
            _namesFor = null;
            _unresolvedNamesFor = null;
            _names = null;
            _held.Clear();
        }
        if (Query.MaterializeFieldsSnapshot(this, isRefresh: true) is { } err)
        {
            return err;
        }
        SyncNames();
        ReconcileHeldByName();
        return CallResult.Nothing;
    }

    private void SyncNames()
    {
        IReadOnlyList<ResultColumn> cols = Columns;
        if (cols.Count > 0)
        {
            if (!ReferenceEquals(_namesFor, cols))
            {
                _namesFor = cols;
                _unresolvedNamesFor = null;
                _names = new CollectionNames([.. cols.Select(c => c.Name)]);
            }
        }
        else
        {
            IReadOnlyList<QueryDefObject.UnresolvedQueryColumn> unresolved = UnresolvedColumns;
            if (!ReferenceEquals(_unresolvedNamesFor, unresolved) || _names is null)
            {
                _unresolvedNamesFor = unresolved;
                _namesFor = null;
                _names = new CollectionNames([.. unresolved.Select(u => u.Name)]);
            }
        }
    }

    private void ReconcileHeldByName()
    {
        if (_held.Count == 0)
        {
            return;
        }
        var currentOrdinals = new Dictionary<FieldIdentityKey, int>(FieldIdentityKeyComparer.Instance);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int count = ColumnCount;
        for (int i = 0; i < count; i++)
        {
            string name = NameAt(i);
            seen.TryGetValue(name, out int occ);
            seen[name] = occ + 1;
            currentOrdinals[new FieldIdentityKey(name, occ)] = i;
        }
        List<FieldIdentityKey>? dropped = null;
        foreach (KeyValuePair<FieldIdentityKey, QueryFieldObject> entry in _held)
        {
            if (currentOrdinals.TryGetValue(entry.Key, out int newOrdinal))
            {
                entry.Value.Ordinal = newOrdinal;
            }
            else
            {
                entry.Value.Invalidate();
                (dropped ??= []).Add(entry.Key);
            }
        }
        if (dropped is not null)
        {
            foreach (FieldIdentityKey key in dropped)
            {
                _held.Remove(key);
            }
        }
    }

    private string NameAt(int ordinal) =>
        Columns.Count > 0 ? Columns[ordinal].Name : UnresolvedColumns[ordinal].Name;

    private FieldIdentityKey IdentityKeyAt(int ordinal)
    {
        string name = NameAt(ordinal);
        int occurrence = 0;
        for (int i = 0; i < ordinal; i++)
        {
            if (string.Equals(NameAt(i), name, StringComparison.OrdinalIgnoreCase))
            {
                occurrence++;
            }
        }
        return new FieldIdentityKey(name, occurrence);
    }

    private CallResult Item(nint index)
    {
        if (EnsureMaterialized() is { } err)
        {
            return err;
        }
        int? ordinal = CollectionLookup.Find(index, _names!, out bool objectIndex);
        if (objectIndex)
        {
            return CallResult.Fail(Failure.NotImplemented("QueryDef.Fields.Item with an object index"));
        }
        if (ordinal is not int i)
        {
            return Fail(3265, DaoErrors.ItemNotFound);
        }
        FieldIdentityKey key = IdentityKeyAt(i);
        if (_held.TryGetValue(key, out QueryFieldObject? held))
        {
            held.Ordinal = i;
            return Object(held);
        }
        var field = new QueryFieldObject(this, i, key.Name, key.Occurrence);
        _held[key] = field;
        CallResult result = Object(field);
        field.Release();
        return result;
    }

    public void Released(string name, int occurrence, QueryFieldObject field)
    {
        var key = new FieldIdentityKey(name, occurrence);
        if (_held.TryGetValue(key, out QueryFieldObject? current) && ReferenceEquals(current, field))
        {
            _held.Remove(key);
        }
    }

    bool IDaoEnumerableCollection.IsEnumInvalid => Invalid;
    string IDaoEnumerableCollection.EnumClosedSource => Source;
    int IDaoEnumerableCollection.EnumCount
    {
        get
        {
            EnsureMaterialized();
            return ColumnCount;
        }
    }
    void IDaoEnumerableCollection.AddRefCollection() => AddRef();
    void IDaoEnumerableCollection.ReleaseCollection() => Release();

    nint IDaoEnumerableCollection.EnumDispatchAt(int index)
    {
        EnsureMaterialized();
        nint dispatch;
        FieldIdentityKey key = IdentityKeyAt(index);
        if (_held.TryGetValue(key, out QueryFieldObject? held))
        {
            held.Ordinal = index;
            held.QueryInterface(ComIids.IDispatch, &dispatch);
            return dispatch;
        }
        var field = new QueryFieldObject(this, index, key.Name, key.Occurrence);
        _held[key] = field;
        field.QueryInterface(ComIids.IDispatch, &dispatch);
        field.Release();
        return dispatch;
    }
}

/// <summary>
/// A column of a row-returning QueryDef (<c>r-dao-1b/querydef-fields-members</c>,
/// <c>r-q120-dao-field-info-and-querydef-fields/*</c>; qualified.md R-SQL-3 SQL-META): Name, Type, Size, Attributes,
/// CollatingOrder, CollectionIndex (0), DataUpdatable, OrdinalPosition, SourceTable, SourceField, Required,
/// AllowZeroLength, DefaultValue, ValidationRule, ValidationText, Expression (""), Properties (24 built-ins + base
/// column stored properties), and ACE's standard definition-field refusals (Value 3219 with IErrorInfo,
/// ComplexType/ForeignName/ValidateOnSet 3219, FieldSize 3267, OriginalValue/VisibleValue 3251).
/// </summary>
internal sealed unsafe class QueryFieldObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Field3;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, f => Text(f.FieldName)))
        .Get("Type", (self, args) => Live(self, f => f.IsUnresolved
            ? Int16(f.UnresolvedDaoType)
            : f.ResolvedFieldType() is int type
                ? Int16(type)
                : CallResult.Fail(Failure.NotModelled(f.Column.TypeOpen ?? "NotModelled.ExpressionFieldType", $"QueryDef Field.Type of the column {f.Column.Name}"))))
        .Get("Size", (self, args) => Live(self, f => f.ResolvedOnly("Size", () => f.Size())))
        .Get("Attributes", (self, args) => Live(self, f => f.ResolvedOnly("Attributes", () => f.Attributes())))
        .Get("CollatingOrder", (self, args) => Live(self, f => f.ResolvedOnly("CollatingOrder", () => f.CollatingOrder())))
        .Get("CollectionIndex", (self, args) => Live(self, f => f.ResolvedOnly("CollectionIndex", () => f.RecordedMember("CollectionIndex", () => Int16(0)))))
        .Get("OrdinalPosition", (self, args) => Live(self, f => f.ResolvedOnly("OrdinalPosition", () => f.RecordedMember("OrdinalPosition", () => Int16(f.Ordinal)))))
        .Get("DataUpdatable", (self, args) => Live(self, f => f.ResolvedOnly("DataUpdatable", () => f.DataUpdatable())))
        .Get("SourceTable", (self, args) => Live(self, f => f.ResolvedOnly("SourceTable", () => f.OriginText(f.Column.DaoSourceTable, "SourceTable"))))
        .Get("SourceField", (self, args) => Live(self, f => f.ResolvedOnly("SourceField", () => f.OriginText(f.Column.DaoSourceField, "SourceField"))))
        .Get("AllowZeroLength", (self, args) => Live(self, f => f.ResolvedOnly("AllowZeroLength", () => f.BaseStored("AllowZeroLength", Bool(false)))))
        .Get("Required", (self, args) => Live(self, f => f.ResolvedOnly("Required", () => f.BaseStored("Required", Bool(false)))))
        .Get("DefaultValue", (self, args) => Live(self, f => f.ResolvedOnly("DefaultValue", () => f.BaseStored("DefaultValue", Text("")))))
        .Get("ValidationRule", (self, args) => Live(self, f => f.ResolvedOnly("ValidationRule", () => f.BaseStored("ValidationRule", Text("")))))
        .Get("ValidationText", (self, args) => Live(self, f => f.ResolvedOnly("ValidationText", () => f.BaseStored("ValidationText", Text("")))))
        .Get("Expression", (self, args) => Live(self, f => f.ResolvedOnly("Expression", () => f.RecordedMember("Expression", () => Text("")))))
        .Get("ComplexType", (self, args) => Live(self, f => f.ResolvedOnly("ComplexType", () => f.RecordedMember("ComplexType", () => f.Fail(3219, DaoErrors.InvalidOperation)))))
        .Get("ForeignName", (self, args) => Live(self, f => f.ResolvedOnly("ForeignName", () => f.RecordedMember("ForeignName", () => f.Fail(3219, DaoErrors.InvalidOperation)))))
        .Get("ValidateOnSet", (self, args) => Live(self, f => f.ResolvedOnly("ValidateOnSet", () => f.RecordedMember("ValidateOnSet", () => f.Fail(3219, DaoErrors.InvalidOperation)))))
        .Get("Value", (self, args) => Live(self, f => f.ResolvedOnly("Value", () => f.RecordedMember("Value", () => f.Fail(3219, DaoErrors.InvalidOperation, publishesErrorInfo: true)))))
        .Get("FieldSize", (self, args) => Live(self, f => f.ResolvedOnly("FieldSize", () => f.RecordedMember("FieldSize", () => f.Fail(3267, DaoErrors.RecordsetFieldOnly)))))
        .Get("OriginalValue", (self, args) => Live(self, f => f.ResolvedOnly("OriginalValue", () => f.RecordedMember("OriginalValue", () => f.Fail(3251, DaoErrors.NotSupportedForType)))))
        .Get("VisibleValue", (self, args) => Live(self, f => f.ResolvedOnly("VisibleValue", () => f.RecordedMember("VisibleValue", () => f.Fail(3251, DaoErrors.NotSupportedForType)))))
        .Get("Properties", (self, args) => Live(self, f => f.ResolvedOnly("Properties", () => f.PropertiesCollection())));

    private readonly QueryFieldsObject _fields;
    private readonly string _cachedName;
    private readonly int _cachedOccurrence;
    private readonly int _generation;
    private bool _invalidated;
    private PropertiesObject? _properties;

    internal int Ordinal { get; set; }

    public QueryFieldObject(QueryFieldsObject fields, int ordinal, string cachedName, int cachedOccurrence) : base(Decl, Vtable, fields.Engine, "DAO.Field")
    {
        _fields = fields;
        Ordinal = ordinal;
        _cachedName = cachedName;
        _cachedOccurrence = cachedOccurrence;
        _generation = fields.Query.SqlGeneration;
        fields.AddRef();
    }

    internal void Invalidate() => _invalidated = true;

    private bool IsUnresolved =>
        (_fields.Columns.Count == 0 && (uint)Ordinal < (uint)_fields.UnresolvedColumns.Count)
        || ((uint)Ordinal < (uint)_fields.Columns.Count
            && _fields.Columns[Ordinal] is { Origin: ColumnOrigin.Parameter, TypeRule: ColumnTypeRule.NotModelled, FieldType: null });

    private string FieldName => _fields.Columns.Count > 0 ? Column.Name : _fields.UnresolvedColumns[Ordinal].Name;

    private int UnresolvedDaoType => _fields.Columns.Count == 0 && (uint)Ordinal < (uint)_fields.UnresolvedColumns.Count
        ? _fields.UnresolvedColumns[Ordinal].DaoType
        : _fields.Query.AreFromSourcesBaseTablesOnly() ? 9 : 0;

    private ResultColumn Column => _fields.Columns[Ordinal];

    private bool IsMultiColAllNullIIf => Column.IsAllNullIIf && _fields.Columns.Count > 1 && Ordinal > 0;

    private int? ResolvedFieldType() =>
        IsMultiColAllNullIIf
            ? 9
            : Column is { TypeRule: ColumnTypeRule.Bound, FieldType: int type }
                ? type
                : null;

    private CallResult ResolvedOnly(string member, Func<CallResult> op) =>
        IsUnresolved
            ? CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldMember", $"QueryDef Field.{member} of unresolved column {FieldName} is not recorded"))
            : op();

    public override bool Invalid => _invalidated || _fields.Invalid;

    protected override OperationTable Table => Operations;

    private static CallResult Live(ComObject self, Func<QueryFieldObject, CallResult> op)
    {
        var f = (QueryFieldObject)self;
        return QueryFieldsObject.Live(
            f,
            field => field._generation != field._fields.Query.SqlGeneration
                ? CallResult.Fail(Failure.NotModelled(
                    "NotModelled.HeldQueryFieldAfterSqlPut",
                    "accessing a held QueryDef.Field after QueryDef.SQL rewrite is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"))
                : field._invalidated || (uint)field.Ordinal >= (uint)field._fields.ColumnCount
                    ? field.Fail(3420, DaoErrors.ObjectInvalid)
                    : op(field),
            f._fields.Query);
    }

    private bool? ColumnDataUpdatable() => _fields.Query.SnapshotColumnDataUpdatable(Ordinal);

    private bool IsRecordedQueryField() =>
        Column.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey or ColumnOrigin.Expression
            or ColumnOrigin.Aggregate or ColumnOrigin.Union or ColumnOrigin.DerivedColumn
        || Column.IsCrosstabPivot;

    private CallResult RecordedMember(string member, Func<CallResult> op) =>
        IsRecordedQueryField()
            ? op()
            : CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldMember", $"QueryDef Field.{member} of {Column.Origin} column {Column.Name} is not recorded"));

    private CallResult Size()
    {
        if (IsMultiColAllNullIIf)
        {
            return Int32(0);
        }
        if (Column.Size is int s)
        {
            return Int32(s);
        }
        if (Column.UnderlyingSourceColumn() is { } sc && ColumnFacts.Size(sc.Column) is int colSize)
        {
            return Int32(colSize);
        }
        int? type = ResolvedFieldType();
        if (Column.Origin is ColumnOrigin.Expression or ColumnOrigin.Aggregate)
        {
            return type switch
            {
                3 => Int32(2),
                4 => Int32(4),
                5 or 7 or 8 => Int32(8),
                // evidence/r-q120-dao-field-info-and-querydef-fields/qdf-transform-projections-{accdb,mdb}:
                // Text expressions (Left(S, 3)) and Text aggregates (Min(S)) report Size = 0 on QueryDef.Fields.
                10 => Int32(0),
                20 => Int32(16),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldSize", $"QueryDef Field.Size of {Column.Origin} column {Column.Name} (type {type})")),
            };
        }
        if (Column.Origin == ColumnOrigin.Union)
        {
            return type switch
            {
                4 => Int32(4),
                10 => Int32(255),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldSize", $"QueryDef Field.Size of Union column {Column.Name} (type {type})")),
            };
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldSize", $"QueryDef Field.Size of column {Column.Name}"));
    }

    private CallResult DataUpdatable() =>
        ColumnDataUpdatable() is bool updatable
            ? Bool(updatable)
            : CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldDataUpdatable", $"QueryDef Field.DataUpdatable of {Column.Origin} column {Column.Name} is not recorded"));

    private CallResult Attributes()
    {
        if (IsMultiColAllNullIIf)
        {
            return Int32(1);
        }
        if (Column.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey or ColumnOrigin.DerivedColumn
            && Column.UnderlyingSourceColumn() is { } sc)
        {
            if (ColumnDataUpdatable() is not bool updatable)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldAttributes", $"QueryDef Field.Attributes of {Column.Origin} column {Column.Name} is not recorded"));
            }
            return ColumnFacts.Attributes(sc.Column, updatable) is int attrs
                ? Int32(attrs)
                : CallResult.Fail(Failure.NotModelled("NotModelled.FieldAttributes", $"QueryDef Field.Attributes of column {Column.Name}"));
        }
        int? type = ResolvedFieldType();
        if (Column.IsCrosstabPivot)
        {
            return type switch
            {
                3 or 4 or 5 or 7 or 8 or 20 => Int32(1),
                10 => Int32(2),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldAttributes", $"QueryDef Field.Attributes of pivot column {Column.Name} (type {type})")),
            };
        }
        if (Column.Origin == ColumnOrigin.Expression)
        {
            return type switch
            {
                4 => Int32(1),
                10 => Int32(2),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldAttributes", $"QueryDef Field.Attributes of Expression column {Column.Name} (type {type})")),
            };
        }
        if (Column.Origin == ColumnOrigin.Aggregate)
        {
            return type switch
            {
                4 or 7 => Int32(1),
                10 => Int32(2),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldAttributes", $"QueryDef Field.Attributes of Aggregate column {Column.Name} (type {type})")),
            };
        }
        if (Column.Origin == ColumnOrigin.Union)
        {
            return type switch
            {
                4 => Int32(1),
                10 => Int32(2),
                _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldAttributes", $"QueryDef Field.Attributes of Union column {Column.Name} (type {type})")),
            };
        }
        if (Column.Origin == ColumnOrigin.DerivedColumn && type == 4)
        {
            return Int32(1);
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldAttributes", $"QueryDef Field.Attributes of {Column.Origin} column {Column.Name} is not recorded"));
    }

    internal static int CalculatedFieldAttributes(byte resultType, bool updatable)
    {
        int fixedOrVar = resultType is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer
            or NativeTypes.Long or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double
            or NativeTypes.DateTime or NativeTypes.Numeric
            ? 1
            : 2;
        return fixedOrVar | (updatable ? 32 : 0);
    }

    private CallResult CollatingOrder()
    {
        if (Column.UnderlyingSourceColumn() is { } sc)
        {
            return ColumnFacts.TryCollatingOrder(sc.Column, out int co)
                ? Int32(co)
                : CallResult.Fail(Failure.NotModelled("NotModelled.FieldCollatingOrder", $"QueryDef Field.CollatingOrder of column '{sc.Column.Name}' with sort TypeInfo 0x{sc.Column.TypeInfo:X8} (sort order is not recorded)"));
        }
        if (IsRecordedQueryField())
        {
            return _fields.Query.Database.Header.SortOrder is { Reserved: 0 } dbSort && dbSort != NewDatabaseRequest.UnsupportedLang9999Sort
                ? Int32(dbSort.Identifier)
                : CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldCollatingOrder", $"QueryDef Field.CollatingOrder of {Column.Origin} column {Column.Name} with unrecorded sort order {_fields.Query.Database.Header.SortOrder}"));
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldCollatingOrder", $"QueryDef Field.CollatingOrder of {Column.Origin} column {Column.Name} is not recorded"));
    }

    private CallResult OriginText(string? value, string member) => Column.Origin switch
    {
        ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey or ColumnOrigin.Expression or ColumnOrigin.Aggregate or ColumnOrigin.DerivedColumn when value is not null => Text(value),
        ColumnOrigin.Union => Text(""),
        _ => CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldSource", $"QueryDef Field.{member} of {Column.Origin} column {Column.Name} is not recorded")),
    };

    private PropertyBlob? BaseTableBlob(string tableName, out string? failure)
    {
        failure = null;
        DatabaseObject db = _fields.Query.Database;
        CatalogEntry? entry = db.Catalog.LocalTables(db.Format)
            .FirstOrDefault(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        return entry is null ? null : db.Blob(entry, out failure);
    }

    private CallResult BaseStored(string propName, CallResult unset)
    {
        if (Column.UnderlyingSourceColumn() is { } sc)
        {
            PropertyBlob? blob = BaseTableBlob(sc.TableName, out string? failure);
            if (failure is not null)
            {
                return CallResult.Fail(Failure.NotImplemented($"QueryDef Field.{propName} when table '{sc.TableName}' property blob cannot be read: {failure}"));
            }
            return ColumnFacts.Stored(blob, sc.Column, propName, unset);
        }
        if (IsRecordedQueryField())
        {
            return unset;
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.QueryFieldProperty", $"QueryDef Field.{propName} of {Column.Origin} column {Column.Name} is not recorded"));
    }

    private CallResult PropertiesCollection()
    {
        if (ResolvedFieldType() is not int type || !IsRecordedQueryField())
        {
            return CallResult.Fail(Failure.NotModelled(Column.TypeOpen ?? "NotModelled.QueryFieldProperties", $"QueryDef Field.Properties of {Column.Origin} column {Column.Name} is not recorded"));
        }
        if (_properties is { } existing)
        {
            return Object(existing);
        }
        PropertyMap? columnMap = null;
        if (Column.UnderlyingSourceColumn() is { } sc)
        {
            PropertyBlob? blob = BaseTableBlob(sc.TableName, out string? failure);
            if (failure is not null)
            {
                return CallResult.Fail(Failure.NotImplemented($"QueryDef Field.Properties when table '{sc.TableName}' property blob cannot be read: {failure}"));
            }
            columnMap = blob?.Map(PropertySectionKind.ColumnValues, sc.Column.Name);
        }
        // r-dao-1b/querydef-fields-members, r-q120-dao-field-info-and-querydef-fields/qdf-*:
        // QueryDef.Field.Properties exposes 24 built-in properties (+ stored column properties on base columns).
        int count = BuiltInProperties.With(BuiltInProperties.TableDefField((short)type), columnMap).Length;
        return PropertiesObject.CachedResult(
            ref _properties,
            () => new PropertiesObject(this, count, "QueryDef.Field.Properties entries are not enumerated in r-dao-1b/querydef-fields-members", holdsOwner: true, onOwnerReleased: ClearPropertiesCache));
    }

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _properties = null;
        _fields.Released(_cachedName, _cachedOccurrence, this);
        _fields.Release();
    }
}

/// <summary>The catalog DateCreate and DateUpdate bits as VT_DATE, exactly (TableDef, QueryDef, Document dates).</summary>
internal static class CatalogDates
{
    public static CallResult Date(ulong? bits) => bits is ulong b
        ? CallResult.OfScalar(Foundation.VarType.Date, (long)b)
        : CallResult.Fail(Failure.NotImplemented("a catalog date of a row without that field"));
}
