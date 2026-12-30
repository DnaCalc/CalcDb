using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

/// <summary>
/// Full semantic cache key for a compiled, immutable <see cref="ExpressionProgram"/> (Master Plan <c>Perf-7</c>).
/// Captures the expression source text, catalog schema generation, table/field/domain scope identity, collation/locale
/// identity, <see cref="ExpressionUse"/> consumer policy, and whether a host context was supplied at bind time so
/// semantically distinct compilations never collide.
/// </summary>
public readonly record struct ExpressionProgramCacheKey(
    string Source,
    long SchemaGeneration,
    string TableOrScopeKey,
    string CollationKey,
    ExpressionUse Use,
    bool HasHostContext = false);

/// <summary>
/// Thread-safe, bounded-LRU cache of compiled, immutable <see cref="ExpressionProgram"/> instances ready for
/// <c>FieldValidationRuleValidator</c>, <c>DefaultValue</c>, <c>Database.CompileExpression</c>, and
/// <c>DomainEvaluator</c> reuse (Master Plan <c>Perf-7</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Host-function lease invariant:</b> <see cref="ExpressionProgramCache"/> ONLY retains non-null programs with
/// <c>program.BoundHostFunctions.Count == 0</c>. An <see cref="ExpressionProgram"/> that binds host functions holds
/// retained <see cref="Host.BoundFunction"/> / <see cref="Host.IHostInvokerOwner"/> leases until the owner calls
/// <see cref="ExpressionProgram.ReleaseHostFunctions"/>. Caching such programs inside a long-lived LRU cache would
/// pin host/COM/VBA invoker leases indefinitely or leak them on silent LRU eviction without deterministic release.
/// Consequently, <see cref="GetOrAdd"/> returns host-function-bound programs directly to the caller without inserting
/// them into the cache so the caller preserves sole ownership and deterministic release semantics.
/// </para>
/// <para>
/// All cached <see cref="ExpressionProgram"/> instances are pure-managed and immutable; callers must still create an
/// independent <see cref="ExpressionEvaluator"/> via <see cref="ExpressionProgram.CreateEvaluator"/> per concurrent
/// execution.
/// </para>
/// </remarks>
public sealed class ExpressionProgramCache
{
    public const int DefaultCapacity = 256;

    private sealed class CacheNode
    {
        public required ExpressionProgramCacheKey Key { get; init; }
        public required ExpressionProgram Value { get; init; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<ExpressionProgramCacheKey, LinkedListNode<CacheNode>> _map;
    private readonly LinkedList<CacheNode> _lru = [];
    private readonly Dictionary<string, long> _scopeEpochs = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _capacity;
    private long _schemaGeneration = 1;
    private long _invalidationSeq;
    private long _clearSeq;
    private long _hits;
    private long _misses;
    private long _evictions;
    private long _invalidations;

    public ExpressionProgramCache(int capacity = DefaultCapacity)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Expression program cache capacity must be at least 1.");
        }

        _capacity = capacity;
        _map = new Dictionary<ExpressionProgramCacheKey, LinkedListNode<CacheNode>>(Math.Min(capacity, 64));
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
    /// Builds a deterministic collation/context identity string suitable for
    /// <see cref="ExpressionProgramCacheKey.CollationKey"/> from an <see cref="ExpressionContext"/>.
    /// </summary>
    public static string BuildCollationKey(ExpressionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string dbOrder = context.DatabaseOrder?.Identity ?? "None";
        string textOrder = context.TextOrder?.Identity ?? "None";
        return $"Lcid:{context.Lcid}|DB:{dbOrder}|Text:{textOrder}|Cmp:{context.Compare}|Fold:{(context.FoldsAtOpen ? '1' : '0')}|A92:{(context.Ansi92Like ? '1' : '0')}";
    }

    /// <summary>
    /// Attempts a zero-allocation O(1) cache lookup for <paramref name="key"/>; refreshes LRU recency on hit.
    /// </summary>
    public bool TryGet(in ExpressionProgramCacheKey key, out ExpressionProgram? program)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out LinkedListNode<CacheNode>? node))
            {
                _hits++;
                MoveToFrontUnsafe(node);
                program = node.Value.Value;
                return true;
            }

            _misses++;
            program = null;
            return false;
        }
    }

    /// <summary>
    /// Looks up <paramref name="key"/> in the bounded LRU cache or invokes <paramref name="compile"/> outside the lock
    /// on miss.
    /// </summary>
    /// <remarks>
    /// Only non-null programs with <c>BoundHostFunctions.Count == 0</c> are admitted into the cache; programs that bind
    /// host functions are returned uncached so host invoker leases are never retained indefinitely or leaked on eviction.
    /// Likewise, programs compiled under an obsolete <see cref="ExpressionProgramCacheKey.SchemaGeneration"/> or across
    /// a concurrent <see cref="InvalidateSchema"/>, <see cref="InvalidateScope"/>, or <see cref="Clear"/> are returned
    /// directly without poisoning the cache.
    /// </remarks>
    public ExpressionProgram? GetOrAdd(in ExpressionProgramCacheKey key, Func<ExpressionProgram?> compile)
    {
        ArgumentNullException.ThrowIfNull(compile);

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

        ExpressionProgram? compiled = compile();
        if (compiled is null || compiled.BoundHostFunctions.Count > 0)
        {
            // Never cache null (failed) compilations or host-function-bound programs whose retained leases require
            // deterministic caller-owned ReleaseHostFunctions().
            return compiled;
        }

        lock (_lock)
        {
            if (key.SchemaGeneration < _schemaGeneration || _clearSeq > startInvalidationSeq)
            {
                return compiled;
            }

            if (!string.IsNullOrEmpty(key.TableOrScopeKey)
                && _scopeEpochs.TryGetValue(key.TableOrScopeKey, out long scopeSeq)
                && scopeSeq > startInvalidationSeq)
            {
                return compiled;
            }

            if (_map.TryGetValue(key, out LinkedListNode<CacheNode>? raced))
            {
                MoveToFrontUnsafe(raced);
                return raced.Value.Value;
            }

            InsertFrontUnsafe(key, compiled);
            return compiled;
        }
    }

    /// <summary>
    /// Clears all cached programs and atomically advances <see cref="CurrentSchemaGeneration"/> (for example after DDL
    /// or database schema changes). Returns the new <see cref="CurrentSchemaGeneration"/>.
    /// </summary>
    public long InvalidateSchema()
    {
        lock (_lock)
        {
            _schemaGeneration++;
            _invalidationSeq++;
            _scopeEpochs.Clear();
            _invalidations += Math.Max(1, _map.Count);
            _map.Clear();
            _lru.Clear();
            return _schemaGeneration;
        }
    }

    /// <summary>
    /// Evicts every cached program whose <see cref="ExpressionProgramCacheKey.TableOrScopeKey"/> matches
    /// <paramref name="tableOrScopeKey"/> (case-insensitive) while preserving unrelated scopes. Also records a
    /// per-scope invalidation epoch so concurrent in-flight compilations for that scope cannot re-admit stale programs.
    /// Returns the number of evicted entries.
    /// </summary>
    public int InvalidateScope(string tableOrScopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableOrScopeKey);

        lock (_lock)
        {
            _invalidationSeq++;
            _scopeEpochs[tableOrScopeKey] = _invalidationSeq;

            int removed = 0;
            LinkedListNode<CacheNode>? cur = _lru.First;
            while (cur is not null)
            {
                LinkedListNode<CacheNode>? next = cur.Next;
                if (string.Equals(cur.Value.Key.TableOrScopeKey, tableOrScopeKey, StringComparison.OrdinalIgnoreCase))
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

    /// <summary>Clears all cached entries without advancing <see cref="CurrentSchemaGeneration"/>.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _clearSeq = ++_invalidationSeq;
            _map.Clear();
            _lru.Clear();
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

    private void InsertFrontUnsafe(in ExpressionProgramCacheKey key, ExpressionProgram value)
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
