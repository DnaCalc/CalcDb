using System.Globalization;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave R5 unit tests for <see cref="ExpressionProgramCache"/> and <see cref="ExpressionProgramCacheKey"/>
/// (Master Plan <c>Perf-7</c>): bounded LRU hit/miss/eviction accounting, <c>SchemaGeneration</c> and
/// <see cref="ExpressionProgramCache.InvalidateScope"/> invalidation and stale-admission guards, concurrent
/// <see cref="ExpressionProgramCache.GetOrAdd"/> + <see cref="ExpressionProgram.CreateEvaluator"/> execution,
/// and non-retention of host-function-bound programs (<c>BoundHostFunctions.Count &gt; 0</c>) to prevent lease leaks.
/// </summary>
public sealed class ExpressionProgramCacheTests
{
    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.Query);

    private static readonly ExpressionContext ValidationContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.ValidationRule);

    private static readonly ExpressionContext DefaultValueContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.DefaultValue);

    [Fact]
    public void Cache_hit_miss_and_bounded_Lru_eviction_accounting()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExpressionProgramCache(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExpressionProgramCache(-5));

        var defaultCache = new ExpressionProgramCache();
        Assert.Equal(ExpressionProgramCache.DefaultCapacity, defaultCache.Capacity);
        Assert.Equal(256, defaultCache.Capacity);
        Assert.Equal(1, defaultCache.CurrentSchemaGeneration);

        var cache = new ExpressionProgramCache(capacity: 2);
        string collationKey = ExpressionProgramCache.BuildCollationKey(QueryContext);
        var schema = CreateXSchema();

        var k1 = new ExpressionProgramCacheKey("[x] + 1", cache.CurrentSchemaGeneration, "Orders", collationKey, ExpressionUse.Query);
        var k2 = new ExpressionProgramCacheKey("[x] + 2", cache.CurrentSchemaGeneration, "Orders", collationKey, ExpressionUse.Query);
        var k3 = new ExpressionProgramCacheKey("[x] + 3", cache.CurrentSchemaGeneration, "Orders", collationKey, ExpressionUse.Query);

        // Initial miss via TryGet.
        Assert.False(cache.TryGet(k1, out ExpressionProgram? missing));
        Assert.Null(missing);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.Hits);
        Assert.Equal(1, cache.Misses);

        // Compile and cache k1.
        int compileCalls = 0;
        ExpressionProgram? p1 = cache.GetOrAdd(k1, () =>
        {
            compileCalls++;
            return CompileOrThrow(k1.Source, schema, QueryContext);
        });
        Assert.NotNull(p1);
        Assert.Equal(1, compileCalls);
        Assert.Equal(1, cache.Count);
        Assert.Equal(0, cache.Hits);
        Assert.Equal(2, cache.Misses);

        // Hit via GetOrAdd does not recompile and returns the identical immutable program.
        ExpressionProgram? p1Again = cache.GetOrAdd(k1, () =>
        {
            compileCalls++;
            return CompileOrThrow(k1.Source, schema, QueryContext);
        });
        Assert.Same(p1, p1Again);
        Assert.Equal(1, compileCalls);
        Assert.Equal(1, cache.Hits);
        Assert.Equal(2, cache.Misses);

        // Insert k2 (reaches capacity 2, no eviction yet).
        ExpressionProgram? p2 = cache.GetOrAdd(k2, () => CompileOrThrow(k2.Source, schema, QueryContext));
        Assert.NotNull(p2);
        Assert.Equal(2, cache.Count);
        Assert.Equal(0, cache.Evictions);
        Assert.Equal(3, cache.Misses);

        // Touch k1 via TryGet so k1 is MRU and k2 becomes LRU.
        Assert.True(cache.TryGet(k1, out ExpressionProgram? p1TryGet));
        Assert.Same(p1, p1TryGet);
        Assert.Equal(2, cache.Hits);

        // Insert k3: must evict LRU (k2), keeping k1 and k3.
        ExpressionProgram? p3 = cache.GetOrAdd(k3, () => CompileOrThrow(k3.Source, schema, QueryContext));
        Assert.NotNull(p3);
        Assert.Equal(2, cache.Count);
        Assert.Equal(1, cache.Evictions);
        Assert.Equal(4, cache.Misses);

        Assert.False(cache.TryGet(k2, out _));
        Assert.Equal(5, cache.Misses);

        Assert.True(cache.TryGet(k1, out ExpressionProgram? p1StillThere));
        Assert.Same(p1, p1StillThere);
        Assert.True(cache.TryGet(k3, out ExpressionProgram? p3StillThere));
        Assert.Same(p3, p3StillThere);
        Assert.Equal(4, cache.Hits);

        // Failed (null) compilations are never cached and never evict existing entries.
        var kBad = new ExpressionProgramCacheKey("[missing] + 1", cache.CurrentSchemaGeneration, "Orders", collationKey, ExpressionUse.Query);
        ExpressionProgram? failed = cache.GetOrAdd(kBad, () => null);
        Assert.Null(failed);
        Assert.Equal(2, cache.Count);
        Assert.Equal(1, cache.Evictions);
        Assert.False(cache.TryGet(kBad, out _));

        // Key dimensions (Use, HasHostContext, CollationKey) separate entries cleanly.
        var cacheAll = new ExpressionProgramCache(capacity: 16);
        string ansi92Key = ExpressionProgramCache.BuildCollationKey(QueryContext.WithAnsi92Like(true));
        Assert.NotEqual(collationKey, ansi92Key);

        var kQuery = new ExpressionProgramCacheKey("[x] > 0", 1, "Orders", collationKey, ExpressionUse.Query, HasHostContext: false);
        var kVal = kQuery with { Use = ExpressionUse.ValidationRule };
        var kHostFlag = kQuery with { HasHostContext = true };
        var kAnsi92 = kQuery with { CollationKey = ansi92Key };

        ExpressionProgram? pq = cacheAll.GetOrAdd(kQuery, () => CompileOrThrow(kQuery.Source, schema, QueryContext));
        ExpressionProgram? pv = cacheAll.GetOrAdd(kVal, () => CompileOrThrow(kVal.Source, schema, ValidationContext));
        ExpressionProgram? ph = cacheAll.GetOrAdd(kHostFlag, () => CompileOrThrow(kHostFlag.Source, schema, QueryContext));
        ExpressionProgram? pa = cacheAll.GetOrAdd(kAnsi92, () => CompileOrThrow(kAnsi92.Source, schema, QueryContext.WithAnsi92Like(true)));
        Assert.Equal(4, cacheAll.Count);
        Assert.NotSame(pq, pv);
        Assert.NotSame(pq, ph);
        Assert.NotSame(pq, pa);
    }

    [Fact]
    public void SchemaGeneration_and_InvalidateScope_evict_matching_entries_and_block_stale_admission()
    {
        var cache = new ExpressionProgramCache(capacity: 16);
        string collationKey = ExpressionProgramCache.BuildCollationKey(ValidationContext);
        var schema = CreateXSchema();

        Assert.Throws<ArgumentException>(() => cache.InvalidateScope(""));
        Assert.Throws<ArgumentException>(() => cache.InvalidateScope("   "));

        var kOrdersRule = new ExpressionProgramCacheKey("[x] > 0", cache.CurrentSchemaGeneration, "Orders", collationKey, ExpressionUse.ValidationRule);
        var kOrdersDefault = new ExpressionProgramCacheKey("42", cache.CurrentSchemaGeneration, "Orders", ExpressionProgramCache.BuildCollationKey(DefaultValueContext), ExpressionUse.DefaultValue);
        var kCustomersRule = new ExpressionProgramCacheKey("[x] >= 10", cache.CurrentSchemaGeneration, "Customers", collationKey, ExpressionUse.ValidationRule);
        var kGlobal = new ExpressionProgramCacheKey("1 + 2", cache.CurrentSchemaGeneration, "", collationKey, ExpressionUse.Query);

        ExpressionProgram? pOrdersRule = cache.GetOrAdd(kOrdersRule, () => CompileOrThrow(kOrdersRule.Source, schema, ValidationContext));
        ExpressionProgram? pOrdersDefault = cache.GetOrAdd(kOrdersDefault, () => CompileOrThrow(kOrdersDefault.Source, schema, DefaultValueContext));
        ExpressionProgram? pCustomersRule = cache.GetOrAdd(kCustomersRule, () => CompileOrThrow(kCustomersRule.Source, schema, ValidationContext));
        ExpressionProgram? pGlobal = cache.GetOrAdd(kGlobal, () => CompileOrThrow(kGlobal.Source, schema, QueryContext));
        Assert.NotNull(pOrdersRule);
        Assert.NotNull(pOrdersDefault);
        Assert.NotNull(pCustomersRule);
        Assert.NotNull(pGlobal);
        Assert.Equal(4, cache.Count);

        // Case-insensitive scope invalidation removes only "Orders" entries; Customers & global survive.
        int removed = cache.InvalidateScope("orders");
        Assert.Equal(2, removed);
        Assert.Equal(2, cache.Count);
        Assert.Equal(2, cache.Invalidations);
        Assert.Equal(1, cache.CurrentSchemaGeneration);

        Assert.False(cache.TryGet(kOrdersRule, out _));
        Assert.False(cache.TryGet(kOrdersDefault, out _));
        Assert.True(cache.TryGet(kCustomersRule, out ExpressionProgram? hitCustomers));
        Assert.Same(pCustomersRule, hitCustomers);
        Assert.True(cache.TryGet(kGlobal, out ExpressionProgram? hitGlobal));
        Assert.Same(pGlobal, hitGlobal);

        // Concurrent InvalidateScope while compile() is in flight must prevent stale admission.
        ExpressionProgram? staleScopeProgram = cache.GetOrAdd(kOrdersRule, () =>
        {
            cache.InvalidateScope("Orders");
            return pOrdersRule!;
        });
        Assert.Same(pOrdersRule, staleScopeProgram);
        Assert.False(cache.TryGet(kOrdersRule, out _));
        Assert.Equal(2, cache.Count);

        // InvalidateSchema clears all entries and advances CurrentSchemaGeneration atomically.
        long nextGen = cache.InvalidateSchema();
        Assert.Equal(2, nextGen);
        Assert.Equal(2, cache.CurrentSchemaGeneration);
        Assert.Equal(0, cache.Count);
        Assert.Equal(4, cache.Invalidations);
        Assert.False(cache.TryGet(kCustomersRule, out _));
        Assert.False(cache.TryGet(kGlobal, out _));

        // Compiling under an obsolete SchemaGeneration (1 < 2) returns the program without admitting it.
        ExpressionProgram? obsoleteCompiled = cache.GetOrAdd(kCustomersRule, () => CompileOrThrow(kCustomersRule.Source, schema, ValidationContext));
        Assert.NotNull(obsoleteCompiled);
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(kCustomersRule, out _));

        // Concurrent InvalidateSchema while compile() runs must also block stale admission.
        var kGen2 = kCustomersRule with { SchemaGeneration = cache.CurrentSchemaGeneration };
        ExpressionProgram? staleGenProgram = cache.GetOrAdd(kGen2, () =>
        {
            cache.InvalidateSchema();
            return CompileOrThrow(kGen2.Source, schema, ValidationContext);
        });
        Assert.NotNull(staleGenProgram);
        Assert.Equal(3, cache.CurrentSchemaGeneration);
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(kGen2, out _));

        // Current generation (3) caches cleanly and survives Clear only until Clear() is called.
        var kGen3 = kCustomersRule with { SchemaGeneration = cache.CurrentSchemaGeneration };
        ExpressionProgram? pGen3 = cache.GetOrAdd(kGen3, () => CompileOrThrow(kGen3.Source, schema, ValidationContext));
        Assert.NotNull(pGen3);
        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet(kGen3, out ExpressionProgram? pGen3Hit));
        Assert.Same(pGen3, pGen3Hit);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(3, cache.CurrentSchemaGeneration);
        Assert.False(cache.TryGet(kGen3, out _));
    }

    [Fact]
    public async Task Concurrent_GetOrAdd_and_CreateEvaluator_evaluations_are_thread_safe_and_bounded()
    {
        var cache = new ExpressionProgramCache(capacity: 8);
        string collationKey = ExpressionProgramCache.BuildCollationKey(QueryContext);
        var schema = CreateXAndPSchema();

        const int workerCount = 6;
        const int keyCount = 12; // Exceeds capacity (8) to stress concurrent LRU evictions + hits.
        var keys = new ExpressionProgramCacheKey[keyCount];
        for (int k = 0; k < keyCount; k++)
        {
            keys[k] = new ExpressionProgramCacheKey(
                $"([x] * {k + 2} + {k}) & '-' & [p]",
                cache.CurrentSchemaGeneration,
                $"Scope{k % 3}",
                collationKey,
                ExpressionUse.Query);
        }

        // First stress a single hot key concurrently across all workers so they race on initial GetOrAdd,
        // then evaluate through independent CreateEvaluator() instances.
        ExpressionProgramCacheKey hotKey = keys[0];
        using var startGate = new ManualResetEventSlim(false);
        var observedHotPrograms = new ExpressionProgram[workerCount];
        Task[] raceTasks = new Task[workerCount];

        for (int w = 0; w < workerCount; w++)
        {
            int workerId = w;
            raceTasks[w] = Task.Run(() =>
            {
                startGate.Wait();
                ExpressionProgram? prog = cache.GetOrAdd(hotKey, () => CompileOrThrow(hotKey.Source, schema, QueryContext));
                Assert.NotNull(prog);
                observedHotPrograms[workerId] = prog!;

                using ExpressionEvaluator eval = prog!.CreateEvaluator();
                using OwnedVariant tag = OwnedVariant.FromText($"w{workerId}");
                var row = new TupleRowStub(
                    tupleCols: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 0 })],
                    @params: [EvalCell.Of(ReadVariant(tag))]);

                for (int i = 0; i < 150; i++)
                {
                    int x = (workerId * 500) + i;
                    row.SetTupleColumn(0, EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)x }));
                    Assert.True(eval.EvaluateCell(row, out EvalCell cell, out ExpressionFailure? fail), fail?.ToString());
                    Assert.Null(fail);
                    Assert.Equal((ushort)VarType.Bstr, cell.Value.Vt);
                    string expected = string.Create(CultureInfo.InvariantCulture, $"{(x * 2)}-w{workerId}");
                    Assert.Equal(expected, Bstrs.Chars(cell.Value.Pointer).ToString());
                }
            });
        }

        startGate.Set();
        await Task.WhenAll(raceTasks);

        Assert.True(cache.TryGet(hotKey, out ExpressionProgram? canonicalHot));
        Assert.NotNull(canonicalHot);
        // Every post-warmup lookup must converge on the canonical cached program.
        Assert.Same(canonicalHot, cache.GetOrAdd(hotKey, () => CompileOrThrow(hotKey.Source, schema, QueryContext)));

        // Next stress mixed keys > capacity concurrently across threads with per-thread evaluators.
        Task[] mixedTasks = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            int workerId = w;
            mixedTasks[w] = Task.Run(() =>
            {
                using OwnedVariant tag = OwnedVariant.FromText($"m{workerId}");
                var row = new TupleRowStub(
                    tupleCols: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 0 })],
                    @params: [EvalCell.Of(ReadVariant(tag))]);

                for (int step = 0; step < 80; step++)
                {
                    int k = (step + workerId) % keyCount;
                    ExpressionProgramCacheKey key = keys[k];
                    ExpressionProgram? prog = cache.GetOrAdd(key, () => CompileOrThrow(key.Source, schema, QueryContext));
                    Assert.NotNull(prog);

                    using ExpressionEvaluator eval = prog!.CreateEvaluator();
                    int x = (workerId * 100) + step;
                    row.SetTupleColumn(0, EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)x }));
                    Assert.True(eval.EvaluateCell(row, out EvalCell cell, out ExpressionFailure? fail), fail?.ToString());
                    Assert.Null(fail);
                    string expected = string.Create(CultureInfo.InvariantCulture, $"{(x * (k + 2)) + k}-m{workerId}");
                    Assert.Equal(expected, Bstrs.Chars(cell.Value.Pointer).ToString());
                }
            });
        }

        await Task.WhenAll(mixedTasks);

        Assert.InRange(cache.Count, 1, cache.Capacity);
        Assert.True(cache.Hits > 0);
        Assert.True(cache.Evictions > 0);
    }

    [Fact]
    public void HostFunction_bound_programs_are_never_retained_in_cache_preventing_lease_leaks()
    {
        using var registry = new HostFunctionRegistry();
        var invoker = new CountingHostInvoker("WaveR5.CacheHost", static req =>
        {
            int arg = (int)req.Arguments[0].ReadBorrowedVariant().Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(arg + 100));
        });

        const string cap = "dna.host.waver5.add100";
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostAdd100",
            ProviderIdentity = "WaveR5.CacheHost",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.I4)],
            PolicyCapabilityIdentity = cap,
            InvokerOwner = invoker,
        });
        Assert.Equal(1, invoker.ActiveRetains);

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([cap]));
        var hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher);
        var schema = CreateXSchema();
        var cache = new ExpressionProgramCache(capacity: 16);
        string collationKey = ExpressionProgramCache.BuildCollationKey(QueryContext);

        var hostKey = new ExpressionProgramCacheKey(
            "HostAdd100([x])",
            cache.CurrentSchemaGeneration,
            "HostScope",
            collationKey,
            ExpressionUse.Query,
            HasHostContext: true);

        int hostCompileCalls = 0;
        ExpressionProgram? hostProg1 = cache.GetOrAdd(hostKey, () =>
        {
            hostCompileCalls++;
            ExpressionProgram? compiled = ExpressionProgram.Compile(hostKey.Source, schema, QueryContext, hostCtx, out ExpressionFailure? fail);
            Assert.Null(fail);
            return compiled;
        });
        Assert.NotNull(hostProg1);
        Assert.Single(hostProg1!.BoundHostFunctions);
        Assert.Equal(1, hostCompileCalls);

        // Critical invariant: host-function-bound program MUST NOT be stored in the cache.
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.Hits);
        Assert.False(cache.TryGet(hostKey, out _));

        // Second GetOrAdd must recompile rather than returning a cached host-bound program.
        ExpressionProgram? hostProg2 = cache.GetOrAdd(hostKey, () =>
        {
            hostCompileCalls++;
            ExpressionProgram? compiled = ExpressionProgram.Compile(hostKey.Source, schema, QueryContext, hostCtx, out ExpressionFailure? fail);
            Assert.Null(fail);
            return compiled;
        });
        Assert.NotNull(hostProg2);
        Assert.NotSame(hostProg1, hostProg2);
        Assert.Equal(2, hostCompileCalls);
        Assert.Equal(0, cache.Count);

        // Verify the returned program evaluates properly through its evaluator.
        using (ExpressionEvaluator eval = hostProg1.CreateEvaluator())
        {
            var row = new TupleRowStub(tupleCols: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 7 })]);
            Assert.True(eval.Evaluate(row), eval.LastFailure?.ToString());
            Assert.Equal(107, (int)eval.Value.Int64);
        }
        Assert.Equal(1, invoker.InvokeCount);

        // Unregistering the host function and releasing caller-owned programs drops retains to 0:
        // proves the cache retained ZERO host-function leases.
        Assert.True(registry.Unregister("HostAdd100"));
        Assert.Equal(1, invoker.ActiveRetains);
        Assert.Null(hostProg1.ReleaseHostFunctions());
        Assert.Equal(1, invoker.ActiveRetains); // hostProg2 still holds its lease
        Assert.Null(hostProg2!.ReleaseHostFunctions());
        Assert.Equal(0, invoker.ActiveRetains);

        // Contrast: a pure built-in expression compiled with hostCtx (BoundHostFunctions.Count == 0) IS safely cached.
        var pureWithHostCtxKey = new ExpressionProgramCacheKey(
            "[x] + 100",
            cache.CurrentSchemaGeneration,
            "HostScope",
            collationKey,
            ExpressionUse.Query,
            HasHostContext: true);
        ExpressionProgram? pure1 = cache.GetOrAdd(pureWithHostCtxKey, () =>
        {
            ExpressionProgram? compiled = ExpressionProgram.Compile(pureWithHostCtxKey.Source, schema, QueryContext, hostCtx, out ExpressionFailure? fail);
            Assert.Null(fail);
            return compiled;
        });
        Assert.NotNull(pure1);
        Assert.Empty(pure1!.BoundHostFunctions);
        Assert.Equal(1, cache.Count);

        ExpressionProgram? pure2 = cache.GetOrAdd(pureWithHostCtxKey, () => throw new InvalidOperationException("Should hit cache."));
        Assert.Same(pure1, pure2);
    }

    private static ExpressionProgram CompileOrThrow(string source, ExpressionSchema schema, ExpressionContext context)
    {
        ExpressionProgram? program = ExpressionProgram.Compile(source, schema, context, out ExpressionFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(program);
        return program!;
    }

    private static ArenaTestSchema CreateXSchema() =>
        new(new Dictionary<string, SlotBinding>(StringComparer.OrdinalIgnoreCase)
        {
            ["x"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0),
        });

    private static ArenaTestSchema CreateXAndPSchema() =>
        new(new Dictionary<string, SlotBinding>(StringComparer.OrdinalIgnoreCase)
        {
            ["x"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0),
            ["p"] = new(100, VarType.Bstr, StaticType.Value, OperandOrigin.Parameter, IsDeclaredParameter: true, Arena: SlotArenaKind.Param, ArenaIndex: 0),
        });

    private static unsafe NativeVariant ReadVariant(OwnedVariant owned) => *owned.Pointer;

    private sealed class ArenaTestSchema(Dictionary<string, SlotBinding> slots) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && node.Text is { } name && slots.TryGetValue(name, out SlotBinding binding)
                ? binding
                : null;

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3070, ExpressionMessages.UnknownName(name)) with { Subject = name };
            return null;
        }
    }

    private sealed class TupleRowStub(EvalCell[] tupleCols, EvalCell[]? @params = null) : ITupleExpressionRow
    {
        private readonly EvalCell[] _tupleCols = tupleCols;
        private readonly EvalCell[] _params = @params ?? [];

        public void SetTupleColumn(int index, EvalCell cell) => _tupleCols[index] = cell;

        public IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => default;

        public EvalCell TupleColumn(int index) => _tupleCols[index];

        public EvalCell Param(int index) => _params[index];
    }

    private sealed class CountingHostInvoker(string provider, Func<HostInvokeRequest, HostInvokeOutcome> handler) : IHostInvokerOwner
    {
        private int _active;
        private int _invokes;

        public int ActiveRetains => Volatile.Read(ref _active);

        public int InvokeCount => Volatile.Read(ref _invokes);

        public string ProviderIdentity => provider;

        public long ProviderIncarnation => 1;

        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;

        public IHostInvokerOwner Retain()
        {
            Interlocked.Increment(ref _active);
            return new RetainedChild(this);
        }

        public HostInvokeOutcome Invoke(HostInvokeRequest request)
        {
            Interlocked.Increment(ref _invokes);
            return handler(request);
        }

        public void Dispose() { }

        private sealed class RetainedChild(CountingHostInvoker parent) : IHostInvokerOwner
        {
            private int _disposed;

            public string ProviderIdentity => parent.ProviderIdentity;

            public long ProviderIncarnation => parent.ProviderIncarnation;

            public HostApartmentContext ApartmentContext => parent.ApartmentContext;

            public IHostInvokerOwner Retain() => parent.Retain();

            public HostInvokeOutcome Invoke(HostInvokeRequest request) => parent.Invoke(request);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref parent._active);
                }
            }
        }
    }
}
