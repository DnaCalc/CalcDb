using System.Collections.Immutable;
using System.Text;

using CalcDb.Expressions;
using CalcDb.Sql.Specialization;

namespace CalcDb.Sql.Planning;

/// <summary>SQL LIKE wildcard mode participating in <see cref="PlanCacheKey"/> identity (II-11 §32, W-14).</summary>
public enum SqlWildcardMode : byte
{
    /// <summary>Access/Jet ANSI-89 wildcards (<c>*</c>, <c>?</c>, <c>#</c>).</summary>
    Ansi89 = 0,

    /// <summary>ANSI-92 wildcards (<c>%</c>, <c>_</c>).</summary>
    Ansi92 = 1,
}

/// <summary>
/// Full semantic cache key for an immutable <see cref="CachedQueryPlan"/> (II-11 §32, W-14 Phase 4).
/// Any change in normalized SQL / QueryDef ID, catalog schema generation, wildcard mode, session locale/collation,
/// cursor kind, or workload family produces a distinct cache key so stale or semantically mismatched plans are
/// never reused.
/// </summary>
public readonly record struct PlanCacheKey(
    string QueryKey,
    long SchemaGeneration,
    SqlWildcardMode WildcardMode,
    uint SessionLcid,
    string CollationKey,
    ResultKind CursorKind,
    WorkloadFamily WorkloadFamily,
    bool WithOwnerAccess = false,
    bool HasHostContext = false);

/// <summary>
/// Immutable cached planner artifact storing the compiled <see cref="Planning.PhysicalPlan"/> and shared
/// <see cref="InstalledPlanTemplate"/> (II-11 §32: "A topology shared as an immutable description still has
/// distinct execution IDs and state"). Never holds mutable per-execution state or disposed <see cref="BoundSelect"/>
/// references: call <see cref="BeginExecution"/> to obtain a fresh <see cref="PlanExecutionTracker"/> with a distinct
/// <see cref="PlanExecutionTracker.ExecutionId"/>.
/// </summary>
public sealed class CachedQueryPlan
{
    internal CachedQueryPlan(
        PlanCacheKey key,
        PhysicalPlan physicalPlan,
        ImmutableHashSet<string> referencedTables)
    {
        Key = key;
        PhysicalPlan = physicalPlan;
        ReferencedTables = referencedTables;
    }

    public PlanCacheKey Key { get; }
    public PhysicalPlan PhysicalPlan { get; }
    public InstalledPlanTemplate Template => PhysicalPlan.Template;
    public long SchemaGeneration => Key.SchemaGeneration;
    public IReadOnlySet<string> ReferencedTables { get; }

    /// <summary>Starts a fresh per-execution diagnostic tracker with a unique <see cref="PlanExecutionTracker.ExecutionId"/>.</summary>
    public PlanExecutionTracker BeginExecution() => PhysicalPlan.Template.BeginExecution();

    /// <summary>Captures a pre-execution <c>K-PLAN</c> snapshot (<see cref="InstalledPlanDiagnostic.HasExecuted"/> == false).</summary>
    public InstalledPlanDiagnostic CapturePreExecutionDiagnostic() => BeginExecution().CaptureSnapshot();
}

/// <summary>
/// Thread-safe, bounded-LRU cache of immutable <see cref="CachedQueryPlan"/> objects (Book v1.3 RC-66, W-14 Phase 4).
/// Keyed by <see cref="PlanCacheKey"/> and cleanly invalidated on catalog DDL (<see cref="InvalidateSchema"/> or
/// table-scoped <see cref="InvalidateTable"/>).
/// </summary>
public sealed class PreparedPlanCache
{
    public const int DefaultCapacity = 256;

    private sealed class CacheNode
    {
        public required PlanCacheKey Key { get; init; }
        public required CachedQueryPlan Value { get; init; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<PlanCacheKey, LinkedListNode<CacheNode>> _map;
    private readonly LinkedList<CacheNode> _lru = [];
    private readonly Dictionary<string, long> _tableEpochs = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _capacity;
    private long _schemaGeneration = 1;
    private long _invalidationSeq;
    private long _hits;
    private long _misses;
    private long _evictions;
    private long _invalidations;

    public PreparedPlanCache(int capacity = DefaultCapacity)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Plan cache capacity must be at least 1.");
        }
        _capacity = capacity;
        _map = new Dictionary<PlanCacheKey, LinkedListNode<CacheNode>>(Math.Min(capacity, 64));
    }

    public int Capacity => _capacity;

    public int Count
    {
        get { lock (_lock) return _map.Count; }
    }

    public long CurrentSchemaGeneration
    {
        get { lock (_lock) return _schemaGeneration; }
    }

    public long Hits
    {
        get { lock (_lock) return _hits; }
    }

    public long Misses
    {
        get { lock (_lock) return _misses; }
    }

    public long Evictions
    {
        get { lock (_lock) return _evictions; }
    }

    public long Invalidations
    {
        get { lock (_lock) return _invalidations; }
    }

    /// <summary>
    /// Normalizes a SQL string for cache-key identity by collapsing runs of unquoted ASCII whitespace to single spaces
    /// and trimming leading/trailing whitespace and trailing semicolons while preserving quoted literals, date literals,
    /// bracketed identifiers (<c>[...]</c>), and backtick-quoted identifiers (<c>`...`</c>) verbatim.
    /// </summary>
    public static string NormalizeQueryKey(string sqlOrQueryDefId)
    {
        ArgumentNullException.ThrowIfNull(sqlOrQueryDefId);
        ReadOnlySpan<char> span = sqlOrQueryDefId.AsSpan().Trim();
        while (span.Length > 0 && span[^1] == ';')
        {
            span = span[..^1].TrimEnd();
        }
        if (span.Length == 0)
        {
            return "";
        }

        var sb = new StringBuilder(span.Length);
        char quote = '\0';
        bool prevSpace = false;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (quote != '\0')
            {
                sb.Append(c);
                if (quote == '[')
                {
                    if (c == ']')
                    {
                        quote = '\0';
                    }
                }
                else if (c == quote)
                {
                    if (quote is '\'' or '"' or '`' && i + 1 < span.Length && span[i + 1] == quote)
                    {
                        sb.Append(span[++i]);
                    }
                    else
                    {
                        quote = '\0';
                    }
                }
                continue;
            }

            if (c is '\'' or '"' or '`')
            {
                quote = c;
                prevSpace = false;
                sb.Append(c);
                continue;
            }
            if (c == '#')
            {
                // Gate 4 m-3: Access Double type suffix (e.g. 1# or 1.5#) follows a digit/period and is NOT a date literal.
                bool isNumericSuffix = i > 0 && (char.IsAsciiDigit(span[i - 1]) || span[i - 1] == '.');
                if (!isNumericSuffix)
                {
                    quote = '#';
                }
                prevSpace = false;
                sb.Append(c);
                continue;
            }
            if (c == '[')
            {
                quote = '[';
                prevSpace = false;
                sb.Append(c);
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            prevSpace = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Builds a deterministic <see cref="PlanCacheKey"/> from a bound query and database context.</summary>
    public PlanCacheKey BuildKey(
        BoundSelect bound,
        ISqlDatabase database,
        ResultKind cursorKind = ResultKind.Snapshot,
        WorkloadFamily workloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
        string? queryKey = null,
        long? schemaGenerationOverride = null)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(database);

        // Gate 4 B-1: stamp bound-time SchemaGeneration so a pre-DDL BoundSelect can NEVER be admitted under a post-DDL generation.
        long effectiveGen = schemaGenerationOverride
            ?? (bound.BoundSchemaGeneration > 0
                ? bound.BoundSchemaGeneration
                : Math.Max(CurrentSchemaGeneration, database.SchemaGeneration));
        string normalized = NormalizeQueryKey(queryKey ?? bound.Source);
        SqlWildcardMode wildcard = bound.Ansi92Like ? SqlWildcardMode.Ansi92 : SqlWildcardMode.Ansi89;
        uint lcid = bound.Context.Lcid;
        string dbOrder = bound.Context.DatabaseOrder?.Identity ?? "None";
        string textOrder = bound.Context.TextOrder?.Identity ?? "None";
        string collationKey = $"DB:{dbOrder}|Text:{textOrder}|Cmp:{bound.Context.Compare}|Use:{bound.Context.Use}";
        return new PlanCacheKey(
            normalized,
            effectiveGen,
            wildcard,
            lcid,
            collationKey,
            cursorKind,
            workloadFamily,
            WithOwnerAccess: bound.WithOwnerAccess,
            HasHostContext: bound.HostContext is not null);
    }

    /// <summary>Attempts a cache lookup; refreshes LRU recency on hit.</summary>
    public bool TryGet(PlanCacheKey key, out CachedQueryPlan? cached)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out LinkedListNode<CacheNode>? node))
            {
                _hits++;
                MoveToFrontUnsafe(node);
                cached = node.Value.Value;
                return true;
            }
            _misses++;
            cached = null;
            return false;
        }
    }

    /// <summary>
    /// Looks up <paramref name="key"/> in the bounded LRU cache or compiles via <paramref name="planFactory"/> on miss.
    /// Compilation runs outside the lock; if a concurrent schema or table invalidation happened while compiling, the
    /// stale result is returned to the caller without polluting the cache.
    /// </summary>
    public CachedQueryPlan GetOrAdd(
        PlanCacheKey key,
        Func<PhysicalPlan> planFactory,
        IReadOnlyCollection<string>? referencedTables = null) =>
        GetOrAddCore(
            key,
            planFactory,
            referencedTables is null ? null : () => referencedTables);

    private CachedQueryPlan GetOrAddCore(
        PlanCacheKey key,
        Func<PhysicalPlan> planFactory,
        Func<IReadOnlyCollection<string>>? referencedTablesFactory)
    {
        ArgumentNullException.ThrowIfNull(planFactory);

        long startInvalidationSeq;
        lock (_lock)
        {
            if (_map.TryGetValue(key, out LinkedListNode<CacheNode>? existing))
            {
                _hits++;
                MoveToFrontUnsafe(existing);
                return existing.Value.Value;
            }
            _misses++;
            startInvalidationSeq = _invalidationSeq;
        }

        // Gate 4 M-2: detach transient BoundSelect / OptimizedLogicalPlan before admitting to cache.
        PhysicalPlan compiled = planFactory().DetachForCache();
        IReadOnlyCollection<string>? collected = referencedTablesFactory?.Invoke();
        var tables = collected is null
            ? ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase)
            : collected.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        var entry = new CachedQueryPlan(key, compiled, tables);

        lock (_lock)
        {
            // Never admit a plan compiled under an obsolete schema generation or concurrently invalidated table.
            if (key.SchemaGeneration < _schemaGeneration)
            {
                return entry;
            }
            foreach (string tbl in tables)
            {
                if (_tableEpochs.TryGetValue(tbl, out long tableSeq) && tableSeq > startInvalidationSeq)
                {
                    return entry;
                }
            }

            if (_map.TryGetValue(key, out LinkedListNode<CacheNode>? raced))
            {
                MoveToFrontUnsafe(raced);
                return raced.Value.Value;
            }

            InsertFrontUnsafe(key, entry);
            return entry;
        }
    }

    /// <summary>
    /// End-to-end cached compilation entry point for the unified W-14 planner pipeline
    /// (<see cref="LogicalPlanBuilder"/> -&gt; <see cref="LogicalOptimizer"/> -&gt; <see cref="AccessPathSelector"/>).
    /// </summary>
    public CachedQueryPlan GetOrPlan(
        BoundSelect bound,
        ISqlDatabase database,
        ResultKind cursorKind = ResultKind.Snapshot,
        WorkloadFamily workloadFamily = WorkloadFamily.BulkSqlResidentOrSpilled,
        string? queryKey = null,
        CatalogStatisticsProvider? stats = null,
        SqlCostModel? costModel = null,
        long? schemaGenerationOverride = null)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(database);

        PlanCacheKey key = BuildKey(bound, database, cursorKind, workloadFamily, queryKey, schemaGenerationOverride);
        return GetOrAddCore(
            key,
            () =>
            {
                LogicalPlan logical = LogicalPlanBuilder.Build(bound, database, cursorKind);
                OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical);
                var selector = new AccessPathSelector(stats, costModel);
                return selector.Plan(optimized, workloadFamily, planGeneration: key.SchemaGeneration);
            },
            () => CollectReferencedTables(bound));
    }

    /// <summary>
    /// Invalidates the entire cache (for example after <c>ALTER TABLE</c>, <c>CREATE INDEX</c>, <c>DROP INDEX</c>,
    /// or <c>DROP TABLE</c>) and advances <see cref="CurrentSchemaGeneration"/> atomically.
    /// </summary>
    public long InvalidateSchema()
    {
        lock (_lock)
        {
            _schemaGeneration++;
            _invalidationSeq++;
            _tableEpochs.Clear();
            _invalidations += Math.Max(1, _map.Count);
            _map.Clear();
            _lru.Clear();
            return _schemaGeneration;
        }
    }

    /// <summary>
    /// Invalidates every cached plan referencing <paramref name="tableName"/> (case-insensitive) while preserving
    /// cached plans for unrelated tables. Concurrent compilations touching <paramref name="tableName"/> are barred
    /// from re-populating stale entries via per-table invalidation epochs.
    /// </summary>
    public int InvalidateTable(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        lock (_lock)
        {
            _invalidationSeq++;
            _tableEpochs[tableName] = _invalidationSeq;
            int removed = 0;
            LinkedListNode<CacheNode>? cur = _lru.First;
            while (cur is not null)
            {
                LinkedListNode<CacheNode>? next = cur.Next;
                if (cur.Value.Value.ReferencedTables.Contains(tableName))
                {
                    _map.Remove(cur.Value.Key);
                    _lru.Remove(cur);
                    removed++;
                }
                cur = next;
            }
            _invalidations += removed;
            return removed;
        }
    }

    /// <summary>Clears all cached entries without changing <see cref="CurrentSchemaGeneration"/>.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    /// <summary>Recursively collects all base table and saved-query names referenced anywhere in <paramref name="bound"/>.</summary>
    public static HashSet<string> CollectReferencedTables(BoundSelect bound)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        VisitBound(bound, tables);
        return tables;

        static void VisitBound(BoundSelect b, HashSet<string> acc)
        {
            for (int i = 0; i < b.Sources.Count; i++)
            {
                SourceSlot src = b.Sources[i];
                if (!string.IsNullOrEmpty(src.SavedQueryName))
                {
                    acc.Add(src.SavedQueryName);
                }
                if (src.Subquery is { } sub)
                {
                    VisitBound(sub, acc);
                }
                else if (!string.IsNullOrEmpty(src.TableName))
                {
                    acc.Add(src.TableName);
                }
            }
            for (int i = 0; i < b.Subqueries.Count; i++)
            {
                VisitBound(b.Subqueries[i].Plan, acc);
            }
            if (b.Arms is { } arms)
            {
                for (int i = 0; i < arms.Count; i++)
                {
                    VisitBound(arms[i], acc);
                }
            }
        }
    }

    private void MoveToFrontUnsafe(LinkedListNode<CacheNode> node)
    {
        if (!ReferenceEquals(_lru.First, node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    private void InsertFrontUnsafe(PlanCacheKey key, CachedQueryPlan value)
    {
        while (_map.Count >= _capacity && _lru.Last is { } oldest)
        {
            _map.Remove(oldest.Value.Key);
            _lru.RemoveLast();
            _evictions++;
        }
        var node = new LinkedListNode<CacheNode>(new CacheNode { Key = key, Value = value });
        _lru.AddFirst(node);
        _map[key] = node;
    }
}
