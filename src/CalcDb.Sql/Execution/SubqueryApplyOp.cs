using System.Buffers;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Per-execution subquery result/probe cache owning decorrelated EXISTS keys, uncorrelated scalar/exists/set
/// subqueries, and reusable correlated EXISTS <see cref="RowReader"/>/<see cref="IndexNavigator"/> probes
/// (T-SQL-26..30, Wave R8).
/// </summary>
internal sealed class SubqueryExecutionCache : IDisposable
{
    public SqlExecutionOptions? ExecutionOptions;
    public CancellationToken CancellationToken;
    public SqlFailure? StructuredFailure;
    public Dictionary<BoundSubquery, NativeVariant[]>? DecorrelatedExists;
    public Dictionary<BoundSubquery, NativeVariant>? UncorrelatedScalars;
    public Dictionary<BoundSubquery, bool>? UncorrelatedExists;
    public Dictionary<BoundSubquery, CachedSetSubquery>? UncorrelatedSets;
    public HashSet<BoundSubquery>? OversizedSets;
    public Dictionary<BoundSubquery, CachedExistsProbe>? CorrelatedExistsProbes;

    public static SubqueryExecutionCache Create(SqlExecutionOptions? parentOptions, CancellationToken ct) =>
        new()
        {
            ExecutionOptions = parentOptions is null
                ? null
                : new SqlExecutionOptions
                {
                    Budget = parentOptions.Budget,
                    TempStore = parentOptions.TempStore,
                    OnDemandSpillOnly = parentOptions.OnDemandSpillOnly,
                    HashSeed = parentOptions.HashSeed,
                    ChunkThresholdBytes = parentOptions.ChunkThresholdBytes,
                    MaxRecordFrameBytes = parentOptions.MaxRecordFrameBytes,
                    MaxDirectoryEntries = parentOptions.MaxDirectoryEntries,
                    MaxRunBufferBytes = parentOptions.MaxRunBufferBytes,
                    MaxMergeFanIn = parentOptions.MaxMergeFanIn,
                    MaxHashRepartitionDepth = parentOptions.MaxHashRepartitionDepth,
                    PlanTracker = null,
                    PlanCache = parentOptions.PlanCache,
                },
            CancellationToken = ct,
        };

    public void Dispose()
    {
        if (DecorrelatedExists is not null)
        {
            foreach (NativeVariant[] keys in DecorrelatedExists.Values)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    SelectValues.Clear(ref keys[i]);
                }
            }
            DecorrelatedExists.Clear();
        }
        if (UncorrelatedScalars is not null)
        {
            foreach (NativeVariant val in UncorrelatedScalars.Values)
            {
                NativeVariant copy = val;
                SelectValues.Clear(ref copy);
            }
            UncorrelatedScalars.Clear();
        }
        UncorrelatedExists?.Clear();
        if (UncorrelatedSets is not null)
        {
            foreach (CachedSetSubquery set in UncorrelatedSets.Values)
            {
                set.Dispose();
            }
            UncorrelatedSets.Clear();
        }
        if (CorrelatedExistsProbes is not null)
        {
            foreach (CachedExistsProbe probe in CorrelatedExistsProbes.Values)
            {
                probe.Dispose();
            }
            CorrelatedExistsProbes.Clear();
        }
    }
}

/// <summary>
/// Cached result of an uncorrelated <c>IN</c>/<c>NOT IN</c>/<c>ANY</c>/<c>ALL</c> subquery with an optional
/// <c>HashSet&lt;int&gt;</c> O(1) lookup fast path for integral contracts (Wave 22C, Wave R8).
/// </summary>
internal sealed class CachedSetSubquery : IDisposable
{
    public static readonly CachedSetSubquery Empty = new(isEmpty: true, hasNull: false, values: [], int32Ordered: null, int32Set: null, deferredFailure: null);

    private NativeVariant[]? _values;
    private readonly int[]? _int32Ordered;

    public CachedSetSubquery(
        bool isEmpty,
        bool hasNull,
        NativeVariant[]? values,
        int[]? int32Ordered,
        HashSet<int>? int32Set,
        ExpressionFailure? deferredFailure)
    {
        IsEmpty = isEmpty;
        HasNull = hasNull;
        _values = values;
        _int32Ordered = int32Ordered;
        Int32Set = int32Set;
        DeferredFailure = deferredFailure;
    }

    public bool IsEmpty { get; }

    public bool HasNull { get; }

    /// <summary>
    /// Variant elements in scan order; materialized lazily from <see cref="_int32Ordered"/> only when a non-I4
    /// left operand falls back from <see cref="Int32Set"/> (Wave 22C).
    /// </summary>
    public NativeVariant[] Values
    {
        get
        {
            if (_values is { } existing)
            {
                return existing;
            }
            if (_int32Ordered is not { Length: > 0 } ints)
            {
                return _values = [];
            }
            var materialized = new NativeVariant[ints.Length];
            for (int i = 0; i < ints.Length; i++)
            {
                materialized[i] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = ints[i] };
            }
            _values = materialized;
            return materialized;
        }
    }

    public HashSet<int>? Int32Set { get; }

    public ExpressionFailure? DeferredFailure { get; }

    public void Dispose()
    {
        if (_values is { } values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                SelectValues.Clear(ref values[i]);
            }
        }
    }
}

/// <summary>Reusable inner reader and optional B-tree index navigator for correlated <c>EXISTS</c> probing.</summary>
internal sealed class CachedExistsProbe(
    RowReader reader,
    IndexNavigator? indexNav,
    bool indexAscending,
    int outerIndex,
    bool slotDeclaredIntegral) : IDisposable
{
    public RowReader Reader { get; } = reader;

    public IndexNavigator? IndexNav { get; } = indexNav;

    public FieldKeyCodec LongCodec { get; } = new(NativeTypes.Long, Sort: null);

    public bool IndexAscending { get; } = indexAscending;

    public int OuterIndex { get; } = outerIndex;

    public bool SlotDeclaredIntegral { get; } = slotDeclaredIntegral;

    public void Dispose() => Reader.Dispose();
}

/// <summary>
/// Live Family 4 <see cref="IPhysicalOperator"/> executing correlated and uncorrelated subqueries
/// (<c>EXISTS</c>, <c>DecorrelatedExistsTop</c>, scalar <c>3354</c>, <c>IN</c>/<c>NOT IN</c>/<c>ANY</c>/<c>ALL</c>)
/// over a child row stream with owned <see cref="SubqueryExecutionCache"/> lifetime (Book v1.3 II-11 §§4, 32–33;
/// <c>T-SQL-26..30</c>; Wave R8).
/// </summary>
public sealed class SubqueryApplyOp : IPhysicalOperator
{
    private readonly IPhysicalOperator _child;
    private readonly BoundSubquery _subquery;
    private readonly TableDefinition? _outerTable;
    private readonly RowReader? _sharedOuterReader;
    private readonly bool _filterByExistsResult;

    private RowReader? _ownedOuterReader;
    private SubqueryExecutionCache? _cache;
    private bool _disposed;

    public SubqueryApplyOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        BoundSelect bound,
        int subqueryIndex = 0,
        TableDefinition? outerTable = null,
        RowReader? sharedOuterReader = null,
        bool filterByExistsResult = true)
        : this(
            metadata,
            child,
            (bound ?? throw new ArgumentNullException(nameof(bound))).Subqueries[subqueryIndex],
            outerTable,
            sharedOuterReader,
            filterByExistsResult)
    {
    }

    internal SubqueryApplyOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        BoundSubquery subquery,
        TableDefinition? outerTable = null,
        RowReader? sharedOuterReader = null,
        bool filterByExistsResult = true)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(subquery);
        Metadata = metadata;
        _child = child;
        _subquery = subquery;
        _outerTable = outerTable;
        _sharedOuterReader = sharedOuterReader;
        _filterByExistsResult = filterByExistsResult;
    }

    public PhysicalPlanNode Metadata { get; }

    public long EvaluationsExecuted { get; private set; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        failure = null;
        ResetState();

        if (!_child.Open(context, out failure))
        {
            return false;
        }

        if (_sharedOuterReader is null && _outerTable is not null)
        {
            RowReader? opened = context.Database.OpenRows(_outerTable, out string? storage);
            if (opened is null)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage ?? "the table cannot be read");
                return false;
            }
            opened.QueryTextRoundTrip = context.QueryTextRoundTrip;
            _ownedOuterReader = opened;
        }

        _cache = SubqueryExecutionCache.Create(context.ExecutionOptions, context.CancellationToken);
        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        RowReader? reader = _sharedOuterReader ?? _ownedOuterReader;
        var rowAdapter = new SingleOuterApplyRow(reader, context, _cache);
        PlanOperatorExecutionCounters? counters = context.TryCounters(Metadata.OperatorId);

        while (true)
        {
            PullStatus status = _child.PullNext(context, out PhysicalRow childRow, out failure);
            if (status != PullStatus.Row)
            {
                row = default;
                return status;
            }

            counters?.AddInputOccurrences(1);
            if (reader is not null && childRow.PrimaryRowId != default)
            {
                reader.Position(childRow.PrimaryRowId);
            }

            EvaluationsExecuted++;
            if (!EvaluateSubquery(
                _subquery,
                rowAdapter,
                context.Parameters,
                context.Database,
                leftOperand: default,
                out NativeVariant subResult,
                out ExpressionFailure? exprFail,
                _cache))
            {
                if (childRow.MaterializedValues is not null)
                {
                    CoveringIndexKeyDecoder.ClearDecoded(childRow.MaterializedValues);
                }
                failure = _cache?.StructuredFailure is { } structured
                    ? structured
                    : SqlFailure.Of(exprFail!, SqlPhase.Open, context.BoundSelect.Source, 0, context.BoundSelect.Source.Length);
                row = default;
                return PullStatus.Failure;
            }

            if (_filterByExistsResult && _subquery.Kind == SubqueryKind.Exists)
            {
                bool matched = subResult.Vt != (ushort)VarType.Null && (short)subResult.Int64 != 0;
                SelectValues.Clear(ref subResult);
                if (!matched)
                {
                    if (childRow.MaterializedValues is not null)
                    {
                        CoveringIndexKeyDecoder.ClearDecoded(childRow.MaterializedValues);
                    }
                    continue;
                }
                counters?.AddOutputOccurrences(1);
                row = childRow;
                return PullStatus.Row;
            }

            if (!_filterByExistsResult && _subquery.Kind == SubqueryKind.Scalar)
            {
                // Attach evaluated scalar subquery value alongside any existing child values or as a 1-column payload.
                if (childRow.MaterializedValues is { } existing)
                {
                    var expanded = new NativeVariant[existing.Length + 1];
                    Array.Copy(existing, expanded, existing.Length);
                    expanded[existing.Length] = subResult;
                    row = PhysicalRow.FromValues(expanded, childRow.OrderToken, childRow.PrimaryRowId);
                }
                else
                {
                    row = PhysicalRow.FromValues([subResult], childRow.OrderToken, childRow.PrimaryRowId);
                }
                counters?.AddOutputOccurrences(1);
                return PullStatus.Row;
            }

            SelectValues.Clear(ref subResult);
            counters?.AddOutputOccurrences(1);
            row = childRow;
            return PullStatus.Row;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ResetState();
        _child.Dispose();
    }

    private void ResetState()
    {
        _cache?.Dispose();
        _cache = null;
        _ownedOuterReader?.Dispose();
        _ownedOuterReader = null;
        EvaluationsExecuted = 0;
    }

    private sealed class SingleOuterApplyRow(RowReader? reader, PhysicalExecutionContext ctx, SubqueryExecutionCache? cache) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot) =>
            slot >= BoundSelect.ParameterSlot0 ? ctx.Parameters[slot - BoundSelect.ParameterSlot0]
            : slot >= BoundSelect.OuterSlot0 ? ctx.OuterValues[slot - BoundSelect.OuterSlot0]
            : ScalarLiterals.Null;

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure) =>
            SubqueryApplyOp.EvaluateSubquery(ctx.BoundSelect.Subqueries[subqueryId], this, ctx.Parameters, ctx.Database, leftOperand, out result, out failure, cache);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(ctx.Database, function, args, site, out result, out failure, ctx.BoundSelect.HostContext, ctx.BoundSelect.Ansi92Like);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(ctx.Database, function, args, site, out result, out isExtendedDateTime, out failure, ctx.BoundSelect.HostContext, ctx.BoundSelect.Ansi92Like);
    }

    // -------------------------------------------------------------------------
    // Core Subquery Evaluation Engine (Retired from SelectCursor.cs)
    // -------------------------------------------------------------------------

    internal static bool EvaluateSubquery(
        BoundSubquery sub,
        IExpressionRow outerRow,
        NativeVariant[] parameters,
        ISqlDatabase database,
        in NativeVariant leftOperand,
        out NativeVariant result,
        out ExpressionFailure? failure,
        SubqueryExecutionCache? cache = null)
    {
        result = default;
        failure = null;
        NativeVariant[]? outerValues = sub.OuterBindings.Count == 0 ? null : new NativeVariant[sub.OuterBindings.Count];
        try
        {
            if (outerValues is not null)
            {
                for (int i = 0; i < sub.OuterBindings.Count; i++)
                {
                    using ExpressionEvaluator eval = sub.OuterBindings[i].Expression.CreateEvaluator();
                    if (!eval.Evaluate(outerRow))
                    {
                        failure = eval.LastFailure!;
                        return false;
                    }
                    outerValues[i] = SelectValues.Copy(eval.Value);
                }
            }
            return sub.Kind switch
            {
                SubqueryKind.Exists => EvaluateExists(sub, parameters, outerValues, database, out result, out failure, cache),
                SubqueryKind.Scalar => EvaluateScalar(sub, parameters, outerValues, database, out result, out failure, cache),
                SubqueryKind.In or SubqueryKind.NotIn or SubqueryKind.Any or SubqueryKind.All =>
                    EvaluateSetOrQuantified(sub, parameters, outerValues, database, leftOperand, out result, out failure, cache),
                _ => FailUnmodelled(sub, out result, out failure),
            };
        }
        finally
        {
            if (outerValues is not null)
            {
                for (int i = 0; i < outerValues.Length; i++)
                {
                    SelectValues.Clear(ref outerValues[i]);
                }
            }
        }

        static bool FailUnmodelled(BoundSubquery s, out NativeVariant r, out ExpressionFailure? f)
        {
            r = default;
            f = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Subquery", $"subquery kind {s.Kind}");
            return false;
        }
    }

    private static bool IsUncorrelatedSubqueryCacheable(BoundSubquery sub) =>
        sub.OuterBindings.Count == 0 && IsPlanDeterministic(sub.Plan);

    private static bool IsExpressionDeterministic(ExpressionProgram? expr) =>
        expr is null || (!expr.HasVolatileOrHostCall && !expr.UsesDomainFunctions);

    private static bool IsSourceNodeDeterministic(SourceNode? node)
    {
        switch (node)
        {
            case null or TableNode:
                return true;
            case CrossNode c:
                for (int i = 0; i < c.Items.Count; i++)
                {
                    if (!IsSourceNodeDeterministic(c.Items[i]))
                    {
                        return false;
                    }
                }
                return true;
            case JoinNode j:
                return IsExpressionDeterministic(j.On)
                    && IsExpressionDeterministic(j.CrossSideOn)
                    && IsExpressionDeterministic(j.PreservedOnFilter)
                    && IsSourceNodeDeterministic(j.Left)
                    && IsSourceNodeDeterministic(j.Right);
            default:
                return false;
        }
    }

    private static bool IsPlanDeterministic(BoundSelect plan)
    {
        if (plan.HostContext is not null || plan.IsCrosstab)
        {
            return false;
        }
        if (plan.Arms is { } arms)
        {
            for (int i = 0; i < arms.Count; i++)
            {
                if (!IsPlanDeterministic(arms[i]))
                {
                    return false;
                }
            }
            return true;
        }
        if (!IsExpressionDeterministic(plan.Where)
            || !IsExpressionDeterministic(plan.Having)
            || !IsSourceNodeDeterministic(plan.Tree))
        {
            return false;
        }
        for (int i = 0; i < plan.ColumnList.Count; i++)
        {
            ResultColumn rc = plan.ColumnList[i];
            if (!IsExpressionDeterministic(rc.Program))
            {
                return false;
            }
            if (rc.ConditionalPlan is { } cp
                && (!IsExpressionDeterministic(cp.Condition)
                    || !IsExpressionDeterministic(cp.IsNullTarget)
                    || !IsExpressionDeterministic(cp.TrueBranch)
                    || !IsExpressionDeterministic(cp.FalseBranch)))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Keys.Count; i++)
        {
            if (!IsExpressionDeterministic(plan.Keys[i]))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Order.Count; i++)
        {
            if (!IsExpressionDeterministic(plan.Order[i].Program))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Aggregates.Count; i++)
        {
            if (!IsExpressionDeterministic(plan.Aggregates[i].Argument))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Sources.Count; i++)
        {
            if (plan.Sources[i].Subquery is { } derived && !IsPlanDeterministic(derived))
            {
                return false;
            }
        }
        for (int i = 0; i < plan.Subqueries.Count; i++)
        {
            BoundSubquery inner = plan.Subqueries[i];
            if (!IsPlanDeterministic(inner.Plan))
            {
                return false;
            }
            for (int b = 0; b < inner.OuterBindings.Count; b++)
            {
                if (!IsExpressionDeterministic(inner.OuterBindings[b].Expression))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool IsPlainInt32SetContract(BoundSubquery sub) =>
        sub.Kind is SubqueryKind.In or SubqueryKind.NotIn
        && sub.Comparison == ScalarOperation.Equal
        && sub.LeftContract.Declared is VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1
        && sub.RightContract.Declared is VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1;

    private static bool EvaluateExists(
        BoundSubquery sub,
        NativeVariant[] parameters,
        NativeVariant[]? outerValues,
        ISqlDatabase database,
        out NativeVariant result,
        out ExpressionFailure? failure,
        SubqueryExecutionCache? cache = null)
    {
        result = default;
        failure = null;
        if (sub.DecorrelatedTop is { } decorr)
        {
            Dictionary<BoundSubquery, NativeVariant[]>? decCache = cache is not null
                ? (cache.DecorrelatedExists ??= new Dictionary<BoundSubquery, NativeVariant[]>(ReferenceEqualityComparer.Instance))
                : null;
            return EvaluateDecorrelatedExistsTop(sub, decorr, parameters, outerValues!, database, decCache, cache, out result, out failure);
        }
        bool cacheUncorrelated = cache is not null && IsUncorrelatedSubqueryCacheable(sub);
        if (cacheUncorrelated
            && cache!.UncorrelatedExists is { } existsCache
            && existsCache.TryGetValue(sub, out bool cachedExists))
        {
            result = ScalarLiterals.Boolean(cachedExists);
            return true;
        }
        BoundSelect plan = sub.Plan;
        // r-sql-1/sub-exists-demand, r-q-expr-sql/sub-corr-shapes: plain single-table EXISTS never evaluates SELECT
        // projections (e.g. SELECT CLng(t), SELECT 1 / x.Denominator) and stops at the first matching row.
        if (!plan.IsUnion && !plan.Grouped && plan.Predicate == SelectPredicate.All && plan.Top is null
            && plan.Tree is null && plan.Sources.Count == 1 && plan.Sources[0].Subquery is null
            && plan.ComplexExpansionList.Count == 0)
        {
            CachedExistsProbe? cachedProbe = null;
            RowReader? ownedReader = null;
            try
            {
                RowReader reader;
                bool canReuseProbe = cache is not null && !cacheUncorrelated && IsPlanDeterministic(plan);
                if (canReuseProbe)
                {
                    cache!.CorrelatedExistsProbes ??= new Dictionary<BoundSubquery, CachedExistsProbe>(ReferenceEqualityComparer.Instance);
                    if (!cache.CorrelatedExistsProbes.TryGetValue(sub, out cachedProbe))
                    {
                        RowReader? opened = database.OpenRows(plan.Sources[0].Table, out string? storage);
                        if (opened is null)
                        {
                            failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storage ?? "the table cannot be read");
                            return false;
                        }
                        try
                        {
                            // r-q2-wire/feff-compare-copy #22: WHERE reads raw stored Text without QueryTextRoundTrip.
                            opened.QueryTextRoundTrip = false;
                            IndexNavigator? nav = null;
                            bool asc = true;
                            int outerIdx = -1;
                            bool slotDeclaredIntegral = false;
                            if (plan.Where is not null
                                && sub.OuterBindings.Count > 0
                                && plan.Where.TryGetSimpleFieldOuterEquality(
                                    BoundSelect.OuterSlot0,
                                    BoundSelect.OuterSlot0 + sub.OuterBindings.Count,
                                    out ColumnBinding eqField,
                                    out int oIdx,
                                    out bool slotInt)
                                && eqField.Source == 0
                                && eqField.Column is { TypeCode: NativeTypes.Long, CalculatedResultType: null })
                            {
                                TableDefinition tbl = plan.Sources[0].Table;
                                IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                                PhysicalIndex? bestPi = null;
                                foreach (PhysicalIndex pi in tbl.PhysicalIndexes)
                                {
                                    if (pi.Columns.Count > 0
                                        && pi.Columns[0].PhysicalNumber == eqField.Column.PhysicalNumber
                                        && !pi.IgnoreNulls(idxRules))
                                    {
                                        if (bestPi is null || pi.Columns.Count < bestPi.Columns.Count)
                                        {
                                            bestPi = pi;
                                        }
                                    }
                                }
                                if (bestPi is not null)
                                {
                                    IndexNavigator? openedNav = database.OpenIndex(tbl, bestPi, out string? idxFailure);
                                    if (idxFailure is null && openedNav is not null)
                                    {
                                        nav = openedNav;
                                        asc = bestPi.Columns[0].Ascending;
                                        outerIdx = oIdx;
                                        slotDeclaredIntegral = slotInt;
                                    }
                                }
                            }
                            cachedProbe = new CachedExistsProbe(opened, nav, asc, outerIdx, slotDeclaredIntegral);
                            cache.CorrelatedExistsProbes[sub] = cachedProbe;
                        }
                        catch
                        {
                            opened.Dispose();
                            throw;
                        }
                    }
                    reader = cachedProbe.Reader;
                }
                else
                {
                    ownedReader = database.OpenRows(plan.Sources[0].Table, out string? storage);
                    if (ownedReader is null)
                    {
                        failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", storage ?? "the table cannot be read");
                        return false;
                    }
                    // r-q2-wire/feff-compare-copy #22: WHERE reads raw stored Text without QueryTextRoundTrip.
                    ownedReader.QueryTextRoundTrip = false;
                    reader = ownedReader;
                }

                var row = new ExistsRow(reader, parameters, outerValues ?? [], plan, database, cache);
                if (cachedProbe?.IndexNav is { } indexNav && outerValues is not null)
                {
                    NativeVariant outerVal = outerValues[cachedProbe.OuterIndex];
                    if (outerVal.Vt == (ushort)VarType.Null && cachedProbe.SlotDeclaredIntegral)
                    {
                        result = ScalarLiterals.Boolean(false);
                        return true;
                    }
                    if (outerVal.Vt == (ushort)VarType.I4
                        || (cachedProbe.SlotDeclaredIntegral && outerVal.Vt is (ushort)VarType.I2 or (ushort)VarType.UI1))
                    {
                        int keyVal = outerVal.Vt == (ushort)VarType.I4
                            ? (int)outerVal.Int64
                            : outerVal.Vt == (ushort)VarType.I2
                                ? (short)outerVal.Int64
                                : (byte)outerVal.Int64;
                        Span<byte> keyBuf = stackalloc byte[16];
                        if (IndexKeys.TryWriteField(keyBuf, cachedProbe.LongCodec, cachedProbe.IndexAscending, new KeyValue(KeyValueKind.Integer, Integer: keyVal), out int keyLen))
                        {
                            ReadOnlySpan<byte> prefix = keyBuf[..keyLen];
                            KeyBound stopBound = KeyBound.After(prefix);
                            using ExpressionEvaluator whereEval = plan.Where!.CreateEvaluator();
                            for (IndexPosition? p = indexNav.LowerBound(KeyBound.Low(prefix)); p is { } at; p = indexNav.Next(at))
                            {
                                if (indexNav.IsAtOrAfter(at, stopBound) || indexNav.LastFailure is not null)
                                {
                                    break;
                                }
                                reader.Position(at.Row);
                                RowTest test = whereEval.Test(row);
                                if (test == RowTest.Failed)
                                {
                                    failure = whereEval.LastFailure!;
                                    return false;
                                }
                                if (test == RowTest.Match)
                                {
                                    result = ScalarLiterals.Boolean(true);
                                    return true;
                                }
                            }
                            if (indexNav.LastFailure is { } nf)
                            {
                                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", nf.Predicate);
                                return false;
                            }
                            result = ScalarLiterals.Boolean(false);
                            return true;
                        }
                    }
                }

                using ExpressionEvaluator? scanWhereEval = plan.Where?.CreateEvaluator();
                for (RowId? rid = reader.Scan.Next(null); rid is { } r; rid = reader.Scan.Next(r))
                {
                    reader.Position(r);
                    if (scanWhereEval is null)
                    {
                        if (cacheUncorrelated)
                        {
                            (cache!.UncorrelatedExists ??= new Dictionary<BoundSubquery, bool>(ReferenceEqualityComparer.Instance))[sub] = true;
                        }
                        result = ScalarLiterals.Boolean(true);
                        return true;
                    }
                    RowTest test = scanWhereEval.Test(row);
                    if (test == RowTest.Failed)
                    {
                        failure = scanWhereEval.LastFailure!;
                        return false;
                    }
                    if (test == RowTest.Match)
                    {
                        if (cacheUncorrelated)
                        {
                            (cache!.UncorrelatedExists ??= new Dictionary<BoundSubquery, bool>(ReferenceEqualityComparer.Instance))[sub] = true;
                        }
                        result = ScalarLiterals.Boolean(true);
                        return true;
                    }
                }
                if (reader.Scan.LastFailure is { } st)
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Storage", st.Predicate);
                    return false;
                }
                if (cacheUncorrelated)
                {
                    (cache!.UncorrelatedExists ??= new Dictionary<BoundSubquery, bool>(ReferenceEqualityComparer.Instance))[sub] = false;
                }
                result = ScalarLiterals.Boolean(false);
                return true;
            }
            finally
            {
                ownedReader?.Dispose();
            }
        }

        SelectCursor? child = SelectCursor.OpenSubquery(plan, database, parameters, outerValues, out SqlFailure? sf, executionOptions: cache?.ExecutionOptions, cancellationToken: cache?.CancellationToken ?? default);
        if (child is null)
        {
            failure = ToExpressionFailure(sf!, sub.Site, cache);
            return false;
        }
        using (child)
        {
            bool exists = !child.Eof;
            if (cacheUncorrelated)
            {
                (cache!.UncorrelatedExists ??= new Dictionary<BoundSubquery, bool>(ReferenceEqualityComparer.Instance))[sub] = exists;
            }
            result = ScalarLiterals.Boolean(exists);
            return true;
        }
    }

    private static bool EvaluateDecorrelatedExistsTop(
        BoundSubquery sub,
        DecorrelatedExistsTop decorr,
        NativeVariant[] parameters,
        NativeVariant[] outerValues,
        ISqlDatabase database,
        Dictionary<BoundSubquery, NativeVariant[]>? cache,
        SubqueryExecutionCache? execCache,
        out NativeVariant result,
        out ExpressionFailure? failure)
    {
        result = default;
        failure = null;
        NativeVariant[]? ownedKeys = null;
        try
        {
            NativeVariant[] keys;
            if (cache is not null && cache.TryGetValue(sub, out NativeVariant[]? cachedKeys))
            {
                keys = cachedKeys;
            }
            else
            {
                SelectCursor? child = SelectCursor.OpenSubquery(decorr.TopPlan, database, parameters, outerValues: null, out SqlFailure? sf, queryTextRoundTrip: false, executionOptions: execCache?.ExecutionOptions, cancellationToken: execCache?.CancellationToken ?? default);
                if (child is null)
                {
                    failure = ToExpressionFailure(sf!, sub.Site, execCache);
                    return false;
                }
                var list = new List<NativeVariant>();
                try
                {
                    using (child)
                    {
                        if (child.TopExpandedTies)
                        {
                            failure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.CorrelatedExistsTop",
                                "correlated EXISTS with TOP and ORDER BY ties at cutoff (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)") with
                            {
                                Site = sub.Site,
                            };
                            return false;
                        }
                        while (!child.Eof)
                        {
                            if (!child.Read(0, out NativeVariant elem, out SqlFailure? rf, anyOrder: true, out _))
                            {
                                failure = ToExpressionFailure(rf!, sub.Site);
                                return false;
                            }
                            list.Add(SelectValues.Copy(elem));
                            child.MoveNext();
                            if (child.FetchFailure is { } ff)
                            {
                                failure = ToExpressionFailure(ff, sub.Site);
                                return false;
                            }
                        }
                    }
                    keys = [.. list];
                    list.Clear();
                }
                finally
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        NativeVariant v = list[i];
                        SelectValues.Clear(ref v);
                    }
                }
                if (cache is not null)
                {
                    cache[sub] = keys;
                }
                else
                {
                    ownedKeys = keys;
                }
            }

            NativeVariant outerVal = outerValues[decorr.OuterBindingIndex];
            if (outerVal.Vt == (ushort)VarType.Null || keys.Length == 0)
            {
                result = ScalarLiterals.Boolean(false);
                return true;
            }

            ScalarDescriptor desc = decorr.OuterOnLeft
                ? ScalarDescriptor.Binary(ScalarOperation.Equal, sub.Site, decorr.OuterContract, decorr.InnerContract)
                : ScalarDescriptor.Binary(ScalarOperation.Equal, sub.Site, decorr.InnerContract, decorr.OuterContract);
            for (int i = 0; i < keys.Length; i++)
            {
                if (keys[i].Vt == (ushort)VarType.Null)
                {
                    continue;
                }
                ScalarOutcome cmp = decorr.OuterOnLeft
                    ? ScalarKernel.Apply(desc, outerVal, keys[i], decorr.TopPlan.Context)
                    : ScalarKernel.Apply(desc, keys[i], outerVal, decorr.TopPlan.Context);
                if (!cmp.Succeeded)
                {
                    ScalarFailure f = cmp.Failure;
                    failure = f.Kind == ScalarFailureKind.NotModelled
                        ? ExpressionFailure.Open(ExpressionPhase.Evaluate, $"NotModelled.{f.Case}", f.Describe()) with { Site = sub.Site }
                        : ExpressionFailure.Ace(ExpressionPhase.Evaluate, f.Number, AceError.Describe(f.Number)) with { Site = sub.Site };
                    return false;
                }
                if (cmp.Value.Vt != (ushort)VarType.Null && (short)cmp.Value.Int64 != 0)
                {
                    result = ScalarLiterals.Boolean(true);
                    return true;
                }
            }
            result = ScalarLiterals.Boolean(false);
            return true;
        }
        finally
        {
            if (ownedKeys is not null)
            {
                for (int i = 0; i < ownedKeys.Length; i++)
                {
                    SelectValues.Clear(ref ownedKeys[i]);
                }
            }
        }
    }

    private static bool EvaluateScalar(
        BoundSubquery sub,
        NativeVariant[] parameters,
        NativeVariant[]? outerValues,
        ISqlDatabase database,
        out NativeVariant result,
        out ExpressionFailure? failure,
        SubqueryExecutionCache? cache = null)
    {
        result = default;
        failure = null;
        bool cacheable = cache is not null && IsUncorrelatedSubqueryCacheable(sub);
        if (cacheable
            && cache!.UncorrelatedScalars is { } scalarCache
            && scalarCache.TryGetValue(sub, out NativeVariant cachedValue))
        {
            result = SelectValues.Copy(cachedValue);
            return true;
        }
        SelectCursor? child = SelectCursor.OpenSubquery(sub.Plan, database, parameters, outerValues, out SqlFailure? sf, executionOptions: cache?.ExecutionOptions, cancellationToken: cache?.CancellationToken ?? default);
        if (child is null)
        {
            failure = ToExpressionFailure(sf!, sub.Site, cache);
            return false;
        }
        using (child)
        {
            if (child.Eof)
            {
                // r-q53-conv-abspos-subq-loc/subq-scalar-corr-dao-*, r-sql-1/sub-scalar: 0-row scalar subquery -> Null.
                if (cacheable)
                {
                    (cache!.UncorrelatedScalars ??= new Dictionary<BoundSubquery, NativeVariant>(ReferenceEqualityComparer.Instance))[sub] = ScalarLiterals.Null;
                }
                result = ScalarLiterals.Null;
                return true;
            }
            if (!child.Read(0, out NativeVariant v, out SqlFailure? rf, anyOrder: true, out _))
            {
                failure = ToExpressionFailure(rf!, sub.Site);
                return false;
            }
            NativeVariant copy = SelectValues.Copy(v);
            child.MoveNext();
            if (child.FetchFailure is { } ff)
            {
                SelectValues.Clear(ref copy);
                failure = ToExpressionFailure(ff, sub.Site);
                return false;
            }
            if (!child.Eof)
            {
                SelectValues.Clear(ref copy);
                // r-q53-conv-abspos-subq-loc/subq-scalar-corr-dao-*, subq-grp-decagg-ado-*, r-sql-1/sub-scalar:
                // >1 row returned by a scalar subquery fails 3354.
                failure = ExpressionFailure.Ace(ExpressionPhase.Evaluate, 3354, SqlMessages.SubqueryMultipleRows) with { Site = sub.Site };
                return false;
            }
            if (cacheable)
            {
                NativeVariant cacheCopy = SelectValues.Copy(copy);
                try
                {
                    (cache!.UncorrelatedScalars ??= new Dictionary<BoundSubquery, NativeVariant>(ReferenceEqualityComparer.Instance))[sub] = cacheCopy;
                }
                catch
                {
                    SelectValues.Clear(ref cacheCopy);
                    SelectValues.Clear(ref copy);
                    throw;
                }
            }
            result = copy;
            return true;
        }
    }

    private static bool EvaluateSetOrQuantified(
        BoundSubquery sub,
        NativeVariant[] parameters,
        NativeVariant[]? outerValues,
        ISqlDatabase database,
        in NativeVariant leftOperand,
        out NativeVariant result,
        out ExpressionFailure? failure,
        SubqueryExecutionCache? cache = null)
    {
        result = default;
        failure = null;
        if (cache is not null && IsUncorrelatedSubqueryCacheable(sub) && (cache.OversizedSets is null || !cache.OversizedSets.Contains(sub)))
        {
            const int MaxCachedSetRows = 65_536;
            cache.UncorrelatedSets ??= new Dictionary<BoundSubquery, CachedSetSubquery>(ReferenceEqualityComparer.Instance);
            bool cacheAvailable = cache.UncorrelatedSets.TryGetValue(sub, out CachedSetSubquery? cached);
            if (!cacheAvailable)
            {
                SelectCursor? child = SelectCursor.OpenSubquery(sub.Plan, database, parameters, outerValues: null, out SqlFailure? sf, executionOptions: cache.ExecutionOptions, cancellationToken: cache.CancellationToken);
                if (child is null)
                {
                    failure = ToExpressionFailure(sf!, sub.Site, cache);
                    return false;
                }
                bool exceededLimit = false;
                using (child)
                {
                    if (child.Eof)
                    {
                        cached = CachedSetSubquery.Empty;
                    }
                    else
                    {
                        List<NativeVariant>? values = null;
                        bool hasNull = false;
                        bool allInt32 = IsPlainInt32SetContract(sub);
                        HashSet<int>? int32Set = allInt32 ? new HashSet<int>() : null;
                        List<int>? int32Ordered = allInt32 ? new List<int>() : null;
                        if (!allInt32)
                        {
                            values = new List<NativeVariant>();
                        }
                        ExpressionFailure? deferredFailure = null;
                        int rowCount = 0;
                        try
                        {
                            while (!child.Eof)
                            {
                                if (++rowCount > MaxCachedSetRows)
                                {
                                    exceededLimit = true;
                                    break;
                                }
                                if (!child.Read(0, out NativeVariant elem, out SqlFailure? rf, anyOrder: true, out _))
                                {
                                    deferredFailure = ToExpressionFailure(rf!, sub.Site);
                                    break;
                                }
                                if (elem.Vt == (ushort)VarType.Null)
                                {
                                    hasNull = true;
                                }
                                else if (allInt32 && elem.Vt == (ushort)VarType.I4)
                                {
                                    int iv = (int)elem.Int64;
                                    int32Set!.Add(iv);
                                    int32Ordered!.Add(iv);
                                }
                                else
                                {
                                    if (allInt32)
                                    {
                                        allInt32 = false;
                                        int32Set = null;
                                        values = new List<NativeVariant>(int32Ordered!.Count + 4);
                                        for (int p = 0; p < int32Ordered.Count; p++)
                                        {
                                            values.Add(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = int32Ordered[p] });
                                        }
                                        int32Ordered = null;
                                    }
                                    NativeVariant copied = SelectValues.Copy(elem);
                                    try
                                    {
                                        values!.Add(copied);
                                    }
                                    catch
                                    {
                                        SelectValues.Clear(ref copied);
                                        throw;
                                    }
                                }
                                child.MoveNext();
                                if (child.FetchFailure is { } ff)
                                {
                                    deferredFailure = ToExpressionFailure(ff, sub.Site);
                                    break;
                                }
                            }
                            if (!exceededLimit)
                            {
                                if (deferredFailure is not null)
                                {
                                    int32Set = null;
                                }
                                cached = allInt32
                                    ? new CachedSetSubquery(isEmpty: false, hasNull, values: null, int32Ordered: [.. int32Ordered!], int32Set, deferredFailure)
                                    : new CachedSetSubquery(isEmpty: false, hasNull, values: [.. values!], int32Ordered: null, int32Set: null, deferredFailure);
                                values?.Clear();
                            }
                        }
                        finally
                        {
                            if (values is not null)
                            {
                                for (int i = 0; i < values.Count; i++)
                                {
                                    NativeVariant v = values[i];
                                    SelectValues.Clear(ref v);
                                }
                            }
                        }
                    }
                }
                if (exceededLimit)
                {
                    (cache.OversizedSets ??= new HashSet<BoundSubquery>(ReferenceEqualityComparer.Instance)).Add(sub);
                }
                else if (cached is not null)
                {
                    try
                    {
                        cache.UncorrelatedSets[sub] = cached;
                        cacheAvailable = true;
                    }
                    catch
                    {
                        cached.Dispose();
                        throw;
                    }
                }
            }
            if (cacheAvailable && cached is not null)
            {
                return EvaluateCachedSetOrQuantified(sub, cached, leftOperand, out result, out failure);
            }
        }

        SelectCursor? uncachedChild = SelectCursor.OpenSubquery(sub.Plan, database, parameters, outerValues, out SqlFailure? usf, executionOptions: cache?.ExecutionOptions, cancellationToken: cache?.CancellationToken ?? default);
        if (uncachedChild is null)
        {
            failure = ToExpressionFailure(usf!, sub.Site, cache);
            return false;
        }
        using (uncachedChild)
        {
            // r-sql-1/sub-in-quantified: empty subquery yields False for IN/ANY and True for NOT IN/ALL even when left is Null.
            if (uncachedChild.Eof)
            {
                result = ScalarLiterals.Boolean(sub.Kind is SubqueryKind.NotIn or SubqueryKind.All);
                return true;
            }
            if (leftOperand.Vt == (ushort)VarType.Null)
            {
                result = ScalarLiterals.Null;
                return true;
            }
            if (leftOperand.Vt == (ushort)(VarType.Array | VarType.UI1))
            {
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1 call 1416 ACCDB):
                // WHERE DT2 IN (SELECT DT2 FROM TSub2) compares 42-byte ExtendedDateTime payloads chronologically.
                if (sub.Kind == SubqueryKind.In
                    && sub.Plan.Columns[0].FieldType == 26
                    && RelationalOrder.TryReadExtendedDateTimePayload(leftOperand, out ExtendedDateTimeValue leftDt2))
                {
                    bool sawDt2Null = false;
                    while (!uncachedChild.Eof)
                    {
                        if (!uncachedChild.Read(0, out NativeVariant elem, out SqlFailure? rf, anyOrder: true, out _))
                        {
                            failure = ToExpressionFailure(rf!, sub.Site);
                            return false;
                        }
                        if (elem.Vt == (ushort)VarType.Null)
                        {
                            sawDt2Null = true;
                        }
                        else if (RelationalOrder.TryReadExtendedDateTimePayload(elem, out ExtendedDateTimeValue elemDt2))
                        {
                            if (leftDt2.CompareTo(elemDt2) == 0)
                            {
                                result = ScalarLiterals.Boolean(true);
                                return true;
                            }
                        }
                        else
                        {
                            failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"non-DATETIME2 value in {sub.Kind} subquery") with { Site = sub.Site };
                            return false;
                        }
                        uncachedChild.MoveNext();
                        if (uncachedChild.FetchFailure is { } ff)
                        {
                            failure = ToExpressionFailure(ff, sub.Site);
                            return false;
                        }
                    }
                    result = sawDt2Null ? ScalarLiterals.Null : ScalarLiterals.Boolean(false);
                    return true;
                }
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"byte-array or DATETIME2 left operand in {sub.Kind} subquery") with { Site = sub.Site };
                return false;
            }
            ScalarDescriptor desc = ScalarDescriptor.Binary(sub.Comparison, sub.Site, sub.LeftContract, sub.RightContract);
            bool sawNull = false;
            while (!uncachedChild.Eof)
            {
                if (!uncachedChild.Read(0, out NativeVariant elem, out SqlFailure? rf, anyOrder: true, out _))
                {
                    failure = ToExpressionFailure(rf!, sub.Site);
                    return false;
                }
                if (elem.Vt == (ushort)VarType.Null)
                {
                    sawNull = true;
                }
                else if (elem.Vt == (ushort)(VarType.Array | VarType.UI1))
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"byte-array or DATETIME2 value in {sub.Kind} subquery") with { Site = sub.Site };
                    return false;
                }
                else
                {
                    ScalarOutcome cmp = ScalarKernel.Apply(desc, leftOperand, elem, sub.Plan.Context);
                    if (!cmp.Succeeded)
                    {
                        ScalarFailure f = cmp.Failure;
                        failure = f.Kind == ScalarFailureKind.NotModelled
                            ? ExpressionFailure.Open(ExpressionPhase.Evaluate, $"NotModelled.{f.Case}", f.Describe()) with { Site = sub.Site }
                            : ExpressionFailure.Ace(ExpressionPhase.Evaluate, f.Number, AceError.Describe(f.Number)) with { Site = sub.Site };
                        return false;
                    }
                    if (cmp.Value.Vt == (ushort)VarType.Null)
                    {
                        sawNull = true;
                    }
                    else
                    {
                        bool matched = (short)cmp.Value.Int64 != 0;
                        switch (sub.Kind)
                        {
                            case SubqueryKind.In or SubqueryKind.Any when matched:
                                result = ScalarLiterals.Boolean(true);
                                return true;
                            case SubqueryKind.NotIn when matched:
                                result = ScalarLiterals.Boolean(false);
                                return true;
                            case SubqueryKind.All when !matched:
                                result = ScalarLiterals.Boolean(false);
                                return true;
                        }
                    }
                }
                uncachedChild.MoveNext();
                if (uncachedChild.FetchFailure is { } ff)
                {
                    failure = ToExpressionFailure(ff, sub.Site);
                    return false;
                }
            }
            result = sawNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(sub.Kind is SubqueryKind.NotIn or SubqueryKind.All);
            return true;
        }
    }

    private static bool EvaluateCachedSetOrQuantified(
        BoundSubquery sub,
        CachedSetSubquery cached,
        in NativeVariant leftOperand,
        out NativeVariant result,
        out ExpressionFailure? failure)
    {
        result = default;
        failure = null;
        if (cached.IsEmpty)
        {
            result = ScalarLiterals.Boolean(sub.Kind is SubqueryKind.NotIn or SubqueryKind.All);
            return true;
        }
        if (leftOperand.Vt == (ushort)VarType.Null)
        {
            result = ScalarLiterals.Null;
            return true;
        }
        if (leftOperand.Vt == (ushort)(VarType.Array | VarType.UI1))
        {
            if (sub.Kind == SubqueryKind.In
                && sub.Plan.Columns[0].FieldType == 26
                && RelationalOrder.TryReadExtendedDateTimePayload(leftOperand, out ExtendedDateTimeValue leftDt2))
            {
                for (int i = 0; i < cached.Values.Length; i++)
                {
                    if (RelationalOrder.TryReadExtendedDateTimePayload(cached.Values[i], out ExtendedDateTimeValue elemDt2))
                    {
                        if (leftDt2.CompareTo(elemDt2) == 0)
                        {
                            result = ScalarLiterals.Boolean(true);
                            return true;
                        }
                    }
                    else
                    {
                        failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"non-DATETIME2 value in {sub.Kind} subquery") with { Site = sub.Site };
                        return false;
                    }
                }
                if (cached.DeferredFailure is { } dt2Fail)
                {
                    failure = dt2Fail;
                    return false;
                }
                result = cached.HasNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(false);
                return true;
            }
            failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"byte-array or DATETIME2 left operand in {sub.Kind} subquery") with { Site = sub.Site };
            return false;
        }
        if (cached.Int32Set is { } intSet && leftOperand.Vt == (ushort)VarType.I4)
        {
            bool found = intSet.Contains((int)leftOperand.Int64);
            result = sub.Kind == SubqueryKind.In
                ? (found ? ScalarLiterals.Boolean(true) : (cached.HasNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(false)))
                : (found ? ScalarLiterals.Boolean(false) : (cached.HasNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(true)));
            return true;
        }
        ScalarDescriptor desc = ScalarDescriptor.Binary(sub.Comparison, sub.Site, sub.LeftContract, sub.RightContract);
        bool sawNull = cached.HasNull;
        for (int i = 0; i < cached.Values.Length; i++)
        {
            NativeVariant elem = cached.Values[i];
            if (elem.Vt == (ushort)(VarType.Array | VarType.UI1))
            {
                failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"byte-array or DATETIME2 value in {sub.Kind} subquery") with { Site = sub.Site };
                return false;
            }
            ScalarOutcome cmp = ScalarKernel.Apply(desc, leftOperand, elem, sub.Plan.Context);
            if (!cmp.Succeeded)
            {
                ScalarFailure f = cmp.Failure;
                failure = f.Kind == ScalarFailureKind.NotModelled
                    ? ExpressionFailure.Open(ExpressionPhase.Evaluate, $"NotModelled.{f.Case}", f.Describe()) with { Site = sub.Site }
                    : ExpressionFailure.Ace(ExpressionPhase.Evaluate, f.Number, AceError.Describe(f.Number)) with { Site = sub.Site };
                return false;
            }
            if (cmp.Value.Vt == (ushort)VarType.Null)
            {
                sawNull = true;
            }
            else
            {
                bool matched = (short)cmp.Value.Int64 != 0;
                switch (sub.Kind)
                {
                    case SubqueryKind.In or SubqueryKind.Any when matched:
                        result = ScalarLiterals.Boolean(true);
                        return true;
                    case SubqueryKind.NotIn when matched:
                        result = ScalarLiterals.Boolean(false);
                        return true;
                    case SubqueryKind.All when !matched:
                        result = ScalarLiterals.Boolean(false);
                        return true;
                }
            }
        }
        if (cached.DeferredFailure is { } df)
        {
            failure = df;
            return false;
        }
        result = sawNull ? ScalarLiterals.Null : ScalarLiterals.Boolean(sub.Kind is SubqueryKind.NotIn or SubqueryKind.All);
        return true;
    }

    private static ExpressionFailure ToExpressionFailure(SqlFailure sf, int site, SubqueryExecutionCache? cache = null)
    {
        if (cache is not null && sf.Kind is SqlFailureKind.Canceled or SqlFailureKind.TempWorkFailure or SqlFailureKind.ResourceLimit)
        {
            cache.StructuredFailure ??= sf;
        }
        return sf.IsNotModelled
            ? ExpressionFailure.Open(ExpressionPhase.Evaluate, sf.NotModelled!, sf.Message) with { Site = site, FromDomainFunction = sf.FromDomainFunction }
            : ExpressionFailure.Ace(ExpressionPhase.Evaluate, sf.Number, sf.Message) with { Site = site, FromDomainFunction = sf.FromDomainFunction };
    }

    internal sealed class ExistsRow(RowReader reader, NativeVariant[] parameters, NativeVariant[] outerValues, BoundSelect plan, ISqlDatabase database, SubqueryExecutionCache? subqueryCache = null) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot) =>
            slot >= BoundSelect.ParameterSlot0 ? parameters[slot - BoundSelect.ParameterSlot0]
            : slot >= BoundSelect.OuterSlot0 ? outerValues[slot - BoundSelect.OuterSlot0]
            : ScalarLiterals.Null;

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure) =>
            SubqueryApplyOp.EvaluateSubquery(plan.Subqueries[subqueryId], this, parameters, database, leftOperand, out result, out failure, subqueryCache);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out failure, plan.HostContext, plan.Ansi92Like);

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
            DomainEvaluator.Evaluate(database, function, args, site, out result, out isExtendedDateTime, out failure, plan.HostContext, plan.Ansi92Like);
    }

    private const int RecordedScalarSubqueryMatchMaxEncodedBytes = 512; // <= 254 x 'ß'/'æ' + 'x' (collide-expansion-sharp-s[-mdb], collide-expansion-ae-ligature, collide-expansion-decomposed-e q106)
    private const int RecordedScalarSubqueryEmptyMinEncodedBytes = 766; // >= 254 x U+FB03 + 'x' (collide-expansion-ffi-ligature q106-107)

    /// <summary>
    /// R-SORT-3 (<c>evidence/r-q2-fmt-sort/collide-expansion-ffi-ligature</c> calls 106-107 vs 126-127;
    /// <c>evidence/r-q2-fmt-sort/collide-expansion-ae-ligature</c>,
    /// <c>evidence/r-q2-fmt-sort/collide-expansion-decomposed-e</c>,
    /// <c>evidence/r-q2-fmt-sort/collide-expansion-sharp-s</c>,
    /// <c>evidence/r-q2-fmt-sort/collide-expansion-sharp-s-mdb</c> calls 106-107):
    /// on a non-empty plain single-table Snapshot <c>WHERE K = (SELECT ...)</c> where <c>K</c> holds a single-column
    /// ascending Text index under a General-family <see cref="DatabaseCollation"/> and the uncorrelated scalar subquery
    /// yields a non-Null <c>VT_BSTR</c>, ACE 16's SQL index lookup returns 0 rows (<c>EOF = -1</c>) at
    /// <see cref="RecordedScalarSubqueryEmptyMinEncodedBytes"/> (766 B; <c>254 x U+FB03 + 'x'</c> in
    /// <c>collide-expansion-ffi-ligature</c> q106), matches normally up to
    /// <see cref="RecordedScalarSubqueryMatchMaxEncodedBytes"/> (512 B across the 4 sibling records), and
    /// keeps the unprobed 513..765 B band refused as <c>NotModelled.IndexedScalarSubqueryCollisionUpperLength</c>.
    /// </summary>
    internal static bool TryHandleIndexedScalarSubqueryTextOverflow(
        IFamily4ExecutionHost host,
        RowReader reader,
        out List<ResultRow>? emptyRows,
        out SqlFailure? failure)
    {
        emptyRows = null;
        failure = null;
        BoundSelect plan = host.Plan;
        if (host.Kind != ResultKind.Snapshot
            || host.Derived
            || host.IsDerivedTable
            || host.IsSubquery
            || plan.Grouped
            || plan.IsCrosstab
            || plan.Predicate != SelectPredicate.All
            || plan.Top is not null
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.Sources[0].Table is not { } table
            || plan.Tree is not null
            || plan.ComplexExpansionList.Count > 0
            || plan.Subqueries.Count != 1
            || plan.Context.DatabaseOrder is not DatabaseCollation { Sort: { } sort })
        {
            return false;
        }
        if (reader.Scan.Next(null) is null)
        {
            return false;
        }
        BoundSubquery sub = plan.Subqueries[0];
        if (sub.Kind != SubqueryKind.Scalar || sub.OuterBindings.Count != 0)
        {
            return false;
        }
        if (plan.Syntax.Where?.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { } eqLeft, Right: { } eqRight })
        {
            return false;
        }
        SyntaxNode? colNode;
        if (eqLeft.Kind == SyntaxKind.Name && eqRight.Kind == SyntaxKind.Subquery)
        {
            colNode = eqLeft;
        }
        else if (eqRight.Kind == SyntaxKind.Name && eqLeft.Kind == SyntaxKind.Subquery)
        {
            colNode = eqRight;
        }
        else
        {
            return false;
        }
        string rawColName = colNode.Text ?? "";
        int dot = rawColName.LastIndexOf('.');
        string colName = dot >= 0 ? rawColName[(dot + 1)..] : rawColName;
        if (dot >= 0)
        {
            string qualifier = rawColName[..dot];
            if (!string.Equals(qualifier, plan.Sources[0].TableName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(qualifier, plan.Sources[0].ScopeName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        ColumnDescriptor? col = plan.Sources[0].Column(colName);
        if (col is not { TypeCode: NativeTypes.Text, CalculatedResultType: null })
        {
            return false;
        }
        bool hasSingleAscIndex = false;
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            if (pi.Columns.Count == 1 && pi.Columns[0].Ascending && pi.Columns[0].PhysicalNumber == col.PhysicalNumber)
            {
                hasSingleAscIndex = true;
                break;
            }
        }
        if (!hasSingleAscIndex)
        {
            return false;
        }

        if (!EvaluateSubquery(sub, host, host.Parameters, host.Database, leftOperand: default, out NativeVariant subVal, out ExpressionFailure? subFail))
        {
            failure = host.At(subFail!);
            return true;
        }
        try
        {
            if (subVal.Vt != (ushort)VarType.Bstr)
            {
                return false;
            }
            ReadOnlySpan<char> chars = Bstrs.Chars(subVal.Pointer);
            var codec = new FieldKeyCodec(NativeTypes.Text, sort);
            int maxBytes = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(chars.Length));
            byte[] buf = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                if (!IndexKeys.TryWriteField(buf.AsSpan(0, maxBytes), codec, ascending: true, KeyValue.OfText(chars.ToArray()), out int encodedLen, TextKeyExtent.IndexedPrefix))
                {
                    return false;
                }
                if (encodedLen >= RecordedScalarSubqueryEmptyMinEncodedBytes)
                {
                    emptyRows = [];
                    return true;
                }
                if (encodedLen > RecordedScalarSubqueryMatchMaxEncodedBytes)
                {
                    failure = SqlFailure.Open(
                        SqlPhase.Open,
                        "NotModelled.IndexedScalarSubqueryCollisionUpperLength",
                        "indexed Text scalar-subquery equality over colliding 513..765-byte encoded keys has no decided rule");
                    return true;
                }
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        finally
        {
            SelectValues.Clear(ref subVal);
        }
    }
}
