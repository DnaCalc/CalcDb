using System.Runtime.InteropServices;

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
/// Unified resident + spillable (<see cref="SpillableAggregateStore"/>) hash aggregation operator implementing
/// <see cref="IPhysicalOperator"/> (Book v1.3 II-11 §§3.1, 13, 19, 33, <c>SQL-AGG</c>, <c>PAR-FOLD</c>,
/// <c>T-SQL-59</c>, <c>F-115</c>, Master Plan §§5.3–5.4, Wave R6).
/// <para>
/// Eliminates the legacy <c>O(G^2)</c> sorted-list insertion fallback completely: uses borrowed-text
/// <see cref="GroupCompositeKeyStore"/> (<c>O(1)</c> hash lookup) when uniform <see cref="DatabaseCollation"/>
/// composite keys apply, and <see cref="GroupRelationalHashStore"/> (<see cref="RelationalHash.TryHashTuple"/>
/// <c>O(1)</c> hash lookup + residual <see cref="SqlKeyComparer"/> + single <c>O(G log G)</c> merge sort) for all
/// other key domains, spilling transparently to <see cref="SpillableAggregateStore"/> when forced
/// (<c>!OnDemandSpillOnly</c>) or on <see cref="SqlExecutionBudget.TryReserve"/> overflow.
/// </para>
/// </summary>
public sealed class HashAggregateOp : IPhysicalOperator
{
    private const long ResidentGroupOverheadBytes = 96;

    private readonly IPhysicalOperator _child;
    private readonly BoundSelect _bound;
    private readonly TableDefinition? _table;
    private readonly RowReader? _externalReader;
    private readonly IReadOnlyDictionary<int, int>? _coveringPhysicalToSlot;
    private readonly bool _childCarriesComplexSlots;
    private readonly bool _childMaterializesValues;

    private RowReader? _ownedReader;
    private RowReader? _activeReader;
    private CoveringTupleRecordCursor? _coveringCursor;
    private OperatorExpressionRow? _evalRow;

    private List<NativeVariant[]>? _outputRows;
    private int _outputPos;
    private bool _opened;
    private bool _disposed;

    public HashAggregateOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        BoundSelect bound,
        TableDefinition? table = null,
        RowReader? sharedReader = null,
        bool childCarriesComplexSlots = false,
        bool childMaterializesValues = false,
        IReadOnlyDictionary<int, int>? coveringPhysicalToSlot = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(bound);
        Metadata = metadata;
        _child = child;
        _bound = bound;
        _table = table;
        _externalReader = sharedReader;
        _coveringPhysicalToSlot = coveringPhysicalToSlot;
        _childCarriesComplexSlots = childCarriesComplexSlots;
        _childMaterializesValues = childMaterializesValues;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool DidSpill { get; private set; }

    public int SpilledRunCount { get; private set; }

    public int EvictionCount { get; private set; }

    public long InputRowCount { get; private set; }

    public long OutputGroupCount { get; private set; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ResetExecutionState();
        failure = null;

        if (!_child.Open(context, out failure))
        {
            return false;
        }

        if (_coveringPhysicalToSlot is not null && _table is not null)
        {
            _coveringCursor = new CoveringTupleRecordCursor(_table, _coveringPhysicalToSlot);
        }
        else if (_table is not null)
        {
            if (_externalReader is not null)
            {
                _activeReader = _externalReader;
            }
            else
            {
                RowReader? opened = context.Database.OpenRows(_table, out string? storageFail);
                if (opened is null)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storageFail ?? "the table cannot be read");
                    return false;
                }
                opened.QueryTextRoundTrip = context.QueryTextRoundTrip;
                _ownedReader = opened;
                _activeReader = opened;
            }
        }

        _evalRow = new OperatorExpressionRow(context);
        _evalRow.BindReader((IRecordCursor?)_coveringCursor ?? _activeReader);

        int keys = _bound.Keys.Count;
        bool forceSpill = keys > 0
            && context.ExecutionOptions is { OnDemandSpillOnly: false } opts
            && (opts.Budget is not null || opts.TempStore is not null);

        bool ok = forceSpill
            ? ExecuteStandaloneSpilled(context, preloadedSlots: null, preloadedStates: null, preloadedGroupCount: 0, pendingKey: null, hasPendingRow: false, pendingRow: default, preloadedUnprobedMixedBigInt: null, out failure)
            : ExecuteStandaloneResident(context, out failure);

        if (!ok)
        {
            ResetExecutionState();
            return false;
        }

        _opened = true;
        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        failure = null;
        if (!_opened)
        {
            row = default;
            failure = SqlFailure.Open(SqlPhase.Fetch, "InvalidState", "HashAggregateOp has not been opened.");
            return PullStatus.Failure;
        }

        if (_outputRows is null || _outputPos >= _outputRows.Count)
        {
            row = default;
            return PullStatus.End;
        }

        NativeVariant[] vals = _outputRows[_outputPos];
        _outputRows[_outputPos] = null!;
        int ordinal = _outputPos++;
        row = PhysicalRow.FromValues(vals, orderToken: ordinal);
        return PullStatus.Row;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ResetExecutionState();
        _child.Dispose();
    }

    // =========================================================================
    // Standalone Resident & Spilled Execution
    // =========================================================================

    private bool ExecuteStandaloneResident(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        int keys = _bound.Keys.Count;
        List<AggregateSpec> aggregates = _bound.Aggregates;
        int slotWidth = keys + aggregates.Count;
        var slots = new List<NativeVariant>();
        var states = new List<AggregateState>();
        using var statesScope = new AggregateListScope(states);
        var groupIds = new List<int>();
        var leases = new List<BudgetLease>();
        bool trackBudget = keys > 0 && context.ExecutionOptions?.Budget is not null;

        void ReleaseLeases()
        {
            for (int i = 0; i < leases.Count; i++)
            {
                BudgetLease l = leases[i];
                context.Budget.Release(ref l);
            }
            leases.Clear();
        }

        int NewGroup()
        {
            int idx = slotWidth == 0 ? 0 : slots.Count / slotWidth;
            for (int i = 0; i < slotWidth; i++)
            {
                slots.Add(default);
            }
            for (int a = 0; a < aggregates.Count; a++)
            {
                states.Add(default);
            }
            return idx;
        }

        if (keys == 0)
        {
            NewGroup();
            groupIds.Add(0);
        }

        HashSet<ColumnDescriptor>? mixedBigIntSumColumns = AggregateEvaluator.FindMixedBigIntSumColumns(aggregates);
        DatabaseCollation? groupCollation = _bound.Context.DatabaseOrder as DatabaseCollation;
        bool useGroupComposite = keys > 0 && groupCollation is not null;
        var groupCommons = new VarType[keys];
        var groupGuid = new bool[keys];
        var groupBareType = new byte?[keys];
        var groupExtent = new TextKeyExtent[keys];
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildGroupKeySpecs(_bound);
        for (int k = 0; k < keys; k++)
        {
            groupGuid[k] = keySpecs[k].IsGuid;
            groupBareType[k] = keySpecs[k].BareNativeType;
            groupExtent[k] = keySpecs[k].UseIndexedPrefix ? TextKeyExtent.IndexedPrefix : TextKeyExtent.WholeSeekArgument;
        }

        var relationalComparer = new SqlKeyComparer(_bound.Context.DatabaseOrder, keySpecs, useCompositeIndexKeys: false);
        ulong hashSeed = context.ExecutionOptions?.HashSeed ?? 0x9E3779B97F4A7C15UL;
        var compositeKeys = new GroupCompositeKeyStore();
        var relationalHash = new GroupRelationalHashStore();
        bool relationalHashInitialized = false;
        var probe = new NativeVariant[Math.Max(keys, 1)];
        SqlFailure? unprobedMixedBigInt = null;
        Func<ExpressionFailure, SqlFailure> mapFail = f => SqlFailure.Of(f, SqlPhase.Open, _bound.Source, 0, _bound.Source.Length);

        bool allowGroupByAllLengths = Family2ExecutionHelpers.IsGeneralCollation(_bound.Context.DatabaseOrder)
            && context.CursorKind == ResultKind.Snapshot
            && !context.IsSubquery
            && _bound.Tree is null
            && _bound.Sources.Count == 1
            && _bound.Sources[0].Subquery is null
            && _bound.ComplexExpansionList.Count == 0;

        try
        {
            while (true)
            {
                if (context.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return false;
                }

                PullStatus st = _child.PullNext(context, out PhysicalRow row, out failure);
                if (st == PullStatus.Failure)
                {
                    return false;
                }
                if (st == PullStatus.End)
                {
                    break;
                }

                InputRowCount++;
                BindStandaloneRow(row);

                if (!EvaluateGroupKeys(_bound, _evalRow!, keys, probe, allowGroupByAllLengths, allowDerivedBaseMemo: false, isDerivedOrSubquery: context.IsSubquery, mapFail, out failure))
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    return false;
                }

                int group;
                if (keys == 0)
                {
                    group = 0;
                }
                else
                {
                    int probeKeyLen = 0;
                    if (useGroupComposite
                        && !AggregateEvaluator.TryEncodeGroupCompositeKey(probe, keys, groupCollation, groupCommons, groupGuid, groupBareType, groupExtent, ref compositeKeys, out probeKeyLen))
                    {
                        useGroupComposite = false;
                        if (groupIds.Count > 0)
                        {
                            relationalHash.BuildFromExistingGroups(groupIds.Count, slots, slotWidth, keys, relationalComparer, hashSeed);
                            relationalHashInitialized = true;
                        }
                    }

                    ReadOnlySpan<byte> probeKeySpan = useGroupComposite ? compositeKeys.ProbeSpan(probeKeyLen) : default;
                    ulong relHashVal = 0;
                    bool hasRelHash = false;
                    if (useGroupComposite)
                    {
                        group = compositeKeys.FindGroup(probeKeySpan);
                    }
                    else
                    {
                        if (!relationalHashInitialized && groupIds.Count > 0)
                        {
                            relationalHash.BuildFromExistingGroups(groupIds.Count, slots, slotWidth, keys, relationalComparer, hashSeed);
                            relationalHashInitialized = true;
                        }
                        group = relationalHash.FindGroup(probe.AsSpan(0, keys), slots, slotWidth, keys, relationalComparer, hashSeed, out relHashVal, out hasRelHash, out failure);
                        if (failure is not null)
                        {
                            ReleasePhysicalRowValues(ref row);
                            Family2ExecutionHelpers.ClearProbe(probe, keys);
                            return false;
                        }
                    }

                    if (group < 0)
                    {
                        long groupBytes = ResidentGroupOverheadBytes
                            + TempRecordCodec.EstimateOwnedBytes(probe.AsSpan(0, keys))
                            + (aggregates.Count * 64L);
                        BudgetLease lease = default;
                        if (trackBudget && !context.Budget.TryReserve(BudgetAccount.OperatorState, groupBytes, out lease))
                        {
                            if (context.TempStore is null)
                            {
                                ReleasePhysicalRowValues(ref row);
                                Family2ExecutionHelpers.ClearProbe(probe, keys);
                                failure = SqlFailure.ResourceExceeded(
                                    SqlPhase.Open,
                                    "Resource.AggregateBudgetExceeded",
                                    $"HashAggregateOp exceeded resident budget ({context.Budget.OrdinaryLimitBytes} bytes) without an ISqlTempStore");
                                return false;
                            }

                            // Spill all resident groups + current pending row + remaining child rows into SpillableAggregateStore!
                            ReleaseLeases();
                            bool spilledOk = ExecuteStandaloneSpilled(
                                context,
                                preloadedSlots: slots,
                                preloadedStates: states,
                                preloadedGroupCount: groupIds.Count,
                                pendingKey: probe,
                                hasPendingRow: true,
                                pendingRow: row,
                                preloadedUnprobedMixedBigInt: unprobedMixedBigInt,
                                out failure);
                            ReleasePhysicalRowValues(ref row);
                            Family2ExecutionHelpers.ClearProbe(probe, keys);
                            return spilledOk;
                        }

                        group = NewGroup();
                        for (int k = 0; k < keys; k++)
                        {
                            slots[(group * slotWidth) + k] = probe[k];
                            probe[k] = default;
                        }
                        if (useGroupComposite)
                        {
                            compositeKeys.AddKey(probeKeySpan);
                        }
                        else
                        {
                            relationalHash.AddGroup(group, relHashVal, hasRelHash);
                            relationalHashInitialized = true;
                        }
                        groupIds.Add(group);
                        if (trackBudget)
                        {
                            leases.Add(lease);
                        }
                    }
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                }

                for (int a = 0; a < aggregates.Count; a++)
                {
                    if (!AggregateEvaluator.Step(_bound, _evalRow!, aggregates[a], ref CollectionsMarshal.AsSpan(states)[(group * aggregates.Count) + a], mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure))
                    {
                        ReleasePhysicalRowValues(ref row);
                        return false;
                    }
                }

                ReleasePhysicalRowValues(ref row);
            }

            if (keys > 0 && groupIds.Count > 1)
            {
                if (useGroupComposite)
                {
                    compositeKeys.SortGroupIds(groupIds);
                }
                else if (!GroupRelationalHashStore.TrySortGroupIdsRelational(groupIds, slots, slotWidth, keys, relationalComparer, out failure))
                {
                    return false;
                }
            }

            if (unprobedMixedBigInt is not null)
            {
                failure = unprobedMixedBigInt;
                return false;
            }

            int groupCount = slotWidth == 0 ? groupIds.Count : slots.Count / slotWidth;
            for (int g = 0; g < groupCount; g++)
            {
                for (int a = 0; a < aggregates.Count; a++)
                {
                    slots[(g * slotWidth) + keys + a] = AggregateEvaluator.Finish(_bound, aggregates[a], ref CollectionsMarshal.AsSpan(states)[(g * aggregates.Count) + a], out failure);
                    if (failure is not null)
                    {
                        return false;
                    }
                }
            }

            var output = new List<NativeVariant[]>(groupIds.Count);
            for (int i = 0; i < groupIds.Count; i++)
            {
                int g = groupIds[i];
                var groupRow = new NativeVariant[slotWidth];
                for (int c = 0; c < slotWidth; c++)
                {
                    groupRow[c] = slots[(g * slotWidth) + c];
                    slots[(g * slotWidth) + c] = default;
                }
                if (_bound.Having is { } having)
                {
                    _evalRow!.BindReader(null);
                    _evalRow.BindTuple(groupRow, null);
                    RowTest t = having.Test(_evalRow);
                    if (t == RowTest.Failed)
                    {
                        Family2ExecutionHelpers.ClearProbe(groupRow, slotWidth);
                        ClearOutputRows(output);
                        failure = mapFail(having.LastFailure!);
                        return false;
                    }
                    if (t == RowTest.NoMatch)
                    {
                        Family2ExecutionHelpers.ClearProbe(groupRow, slotWidth);
                        continue;
                    }
                }
                output.Add(groupRow);
            }

            _outputRows = output;
            OutputGroupCount = output.Count;
            if (context.TryCounters(Metadata.OperatorId) is { } cnt)
            {
                cnt.RecordPeakOwnerBytes(context.Budget.PeakOrdinaryUsedBytes);
            }
            return true;
        }
        finally
        {
            ReleaseLeases();
            Family2ExecutionHelpers.ClearProbe(probe, keys);
            compositeKeys.Dispose();
            Family2ExecutionHelpers.ClearSlots(slots);
        }
    }

    private bool ExecuteStandaloneSpilled(
        PhysicalExecutionContext context,
        List<NativeVariant>? preloadedSlots,
        List<AggregateState>? preloadedStates,
        int preloadedGroupCount,
        NativeVariant[]? pendingKey,
        bool hasPendingRow,
        PhysicalRow pendingRow,
        SqlFailure? preloadedUnprobedMixedBigInt,
        out SqlFailure? failure)
    {
        failure = null;
        int keys = _bound.Keys.Count;
        List<AggregateSpec> aggregates = _bound.Aggregates;
        int slotWidth = keys + aggregates.Count;
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildGroupKeySpecs(_bound);
        TextCollation? collation = _bound.Context.DatabaseOrder;
        var comparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: collation is DatabaseCollation);
        bool compositeActive = comparer.UseCompositeIndexKeys;
        VarType[] seenTypes = new VarType[keys];

        SpillableAggregateStore store = new(
            comparer,
            keys,
            aggregates.Count,
            context.Budget,
            context.TempStore,
            context.ExecutionOptions,
            descriptorVersion: 1,
            keyDescriptorId: 1,
            cancellation: context.CancellationToken);

        HashSet<ColumnDescriptor>? mixedBigIntSumColumns = AggregateEvaluator.FindMixedBigIntSumColumns(aggregates);
        Func<ExpressionFailure, SqlFailure> mapFail = f => SqlFailure.Of(f, SqlPhase.Open, _bound.Source, 0, _bound.Source.Length);
        bool allowGroupByAllLengths = Family2ExecutionHelpers.IsGeneralCollation(collation)
            && context.CursorKind == ResultKind.Snapshot
            && !context.IsSubquery
            && _bound.Tree is null
            && _bound.Sources.Count == 1
            && _bound.Sources[0].Subquery is null
            && _bound.ComplexExpansionList.Count == 0;

        var probe = new NativeVariant[keys];
        SqlFailure? unprobedMixedBigInt = preloadedUnprobedMixedBigInt;
        int preFallbackRuns = 0;
        int preFallbackEvictions = 0;
        int preFallbackReloads = 0;

        bool CheckCompositeFallback(ReadOnlySpan<NativeVariant> keyRow, out SqlFailure? fbFail)
        {
            fbFail = null;
            if (!compositeActive || CompositeSqlKeys.TryCheckUniformRowCompatibility(keyRow, keySpecs, collation as DatabaseCollation, seenTypes))
            {
                return true;
            }
            compositeActive = false;
            if (store.SpilledRunCount == 0)
            {
                comparer.UseCompositeIndexKeys = false;
                return store.TryResortResidentAfterComparerFallback(out fbFail);
            }
            preFallbackRuns += store.SpilledRunCount;
            preFallbackEvictions += store.EvictionCount;
            preFallbackReloads += store.ReloadCount;
            long oldFrameHeadroom = store.MaxObservedFrameBytes;
            var relComparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: false);
            var relStore = new SpillableAggregateStore(
                relComparer,
                keys,
                aggregates.Count,
                context.Budget,
                context.TempStore,
                context.ExecutionOptions,
                descriptorVersion: 1,
                keyDescriptorId: 1,
                cancellation: context.CancellationToken);
            if (!store.TryDrainInKeyOrder(
                    g =>
                    {
                        if (!relStore.TryImportGroupState(g, out SqlFailure? impFail))
                        {
                            return impFail;
                        }
                        if (relStore.ResidentGroupCount > 0 && context.Budget.OrdinaryRemainingBytes < oldFrameHeadroom)
                        {
                            if (!relStore.EvictAllResident(out SqlFailure? evFail))
                            {
                                return evFail;
                            }
                        }
                        return null;
                    },
                    out fbFail))
            {
                relStore.Dispose();
                return false;
            }
            store.Dispose();
            store = relStore;
            comparer = relComparer;
            return true;
        }

        try
        {
            // Import any preloaded resident groups from an on-demand budget overflow transition!
            if (preloadedSlots is not null && preloadedStates is not null && preloadedGroupCount > 0)
            {
                Span<AggregateState> preStateSpan = CollectionsMarshal.AsSpan(preloadedStates);
                for (int g = 0; g < preloadedGroupCount; g++)
                {
                    var ownedKeys = new NativeVariant[keys];
                    for (int k = 0; k < keys; k++)
                    {
                        ownedKeys[k] = SelectValues.Copy(preloadedSlots[(g * slotWidth) + k]);
                    }
                    if (!CheckCompositeFallback(ownedKeys, out failure))
                    {
                        Family2ExecutionHelpers.ClearProbe(ownedKeys, keys);
                        return false;
                    }
                    var accs = new SqlAggregateAccumulator[aggregates.Count];
                    for (int a = 0; a < aggregates.Count; a++)
                    {
                        accs[a] = AggregateEvaluator.ToAccumulator(preStateSpan[(g * aggregates.Count) + a]);
                        accs[a].Value = SelectValues.Copy(accs[a].Value);
                    }
                    using var grpState = new AggregateGroupState(ownedKeys, accs, stateVersion: (ulong)(g + 1), descriptorVersion: 1, completedCellCount: aggregates.Count, orderToken: g);
                    if (!store.TryImportGroupState(grpState, out failure))
                    {
                        return false;
                    }
                }
            }

            // Step the pending row that triggered overflow, if any.
            if (hasPendingRow && pendingKey is not null)
            {
                BindStandaloneRow(pendingRow);
                if (!CheckCompositeFallback(pendingKey.AsSpan(0, keys), out failure))
                {
                    return false;
                }
                if (!store.TryGetOrCreateGroup(pendingKey.AsSpan(0, keys), out AggregateGroupState? pendGrp, out _, out failure))
                {
                    return false;
                }
                for (int a = 0; a < aggregates.Count; a++)
                {
                    AggregateState st = AggregateEvaluator.ToAggregateState(pendGrp!.Accumulators[a]);
                    pendGrp.Accumulators[a].Value = default;
                    if (!AggregateEvaluator.Step(_bound, _evalRow!, aggregates[a], ref st, mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure))
                    {
                        SelectValues.Clear(ref st.Value);
                        return false;
                    }
                    if (!store.TryCommitCellStep(pendGrp, a, AggregateEvaluator.ToAccumulator(st), out failure))
                    {
                        SelectValues.Clear(ref st.Value);
                        return false;
                    }
                }
            }

            while (true)
            {
                if (context.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return false;
                }

                PullStatus pull = _child.PullNext(context, out PhysicalRow row, out failure);
                if (pull == PullStatus.Failure)
                {
                    return false;
                }
                if (pull == PullStatus.End)
                {
                    break;
                }

                InputRowCount++;
                BindStandaloneRow(row);
                if (!EvaluateGroupKeys(_bound, _evalRow!, keys, probe, allowGroupByAllLengths, allowDerivedBaseMemo: false, isDerivedOrSubquery: context.IsSubquery, mapFail, out failure))
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    return false;
                }

                if (!CheckCompositeFallback(probe, out failure))
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    return false;
                }

                if (!store.TryGetOrCreateGroup(probe, out AggregateGroupState? group, out _, out failure))
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    return false;
                }
                Family2ExecutionHelpers.ClearProbe(probe, keys);

                for (int a = 0; a < aggregates.Count; a++)
                {
                    AggregateState st = AggregateEvaluator.ToAggregateState(group!.Accumulators[a]);
                    group.Accumulators[a].Value = default;
                    if (!AggregateEvaluator.Step(_bound, _evalRow!, aggregates[a], ref st, mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure))
                    {
                        SelectValues.Clear(ref st.Value);
                        ReleasePhysicalRowValues(ref row);
                        return false;
                    }
                    if (!store.TryCommitCellStep(group, a, AggregateEvaluator.ToAccumulator(st), out failure))
                    {
                        SelectValues.Clear(ref st.Value);
                        ReleasePhysicalRowValues(ref row);
                        return false;
                    }
                }
                ReleasePhysicalRowValues(ref row);
            }

            if (unprobedMixedBigInt is not null)
            {
                failure = unprobedMixedBigInt;
                return false;
            }

            var output = new List<NativeVariant[]>();
            if (!store.TryDrainInKeyOrder(
                    group =>
                    {
                        var rowVals = new NativeVariant[slotWidth];
                        for (int k = 0; k < keys; k++)
                        {
                            rowVals[k] = SelectValues.Copy(group.Keys[k]);
                        }
                        for (int a = 0; a < aggregates.Count; a++)
                        {
                            AggregateState st = AggregateEvaluator.ToAggregateState(group.Accumulators[a]);
                            group.Accumulators[a].Value = default;
                            rowVals[keys + a] = AggregateEvaluator.Finish(_bound, aggregates[a], ref st, out SqlFailure? finFail);
                            if (finFail is not null)
                            {
                                SelectValues.Clear(ref st.Value);
                                Family2ExecutionHelpers.ClearProbe(rowVals, slotWidth);
                                return finFail;
                            }
                        }
                        if (_bound.Having is { } having)
                        {
                            _evalRow!.BindReader(null);
                            _evalRow.BindTuple(rowVals, null);
                            RowTest t = having.Test(_evalRow);
                            if (t == RowTest.Failed)
                            {
                                Family2ExecutionHelpers.ClearProbe(rowVals, slotWidth);
                                return mapFail(having.LastFailure!);
                            }
                            if (t == RowTest.NoMatch)
                            {
                                Family2ExecutionHelpers.ClearProbe(rowVals, slotWidth);
                                return null;
                            }
                        }
                        output.Add(rowVals);
                        return null;
                    },
                    out failure))
            {
                ClearOutputRows(output);
                return false;
            }

            int totalRuns = preFallbackRuns + store.SpilledRunCount;
            int totalEvictions = preFallbackEvictions + store.EvictionCount;
            int totalReloads = preFallbackReloads + store.ReloadCount;
            SpilledRunCount = totalRuns;
            EvictionCount = totalEvictions;
            DidSpill = totalRuns > 0 || totalEvictions > 0;
            _outputRows = output;
            OutputGroupCount = output.Count;

            if (context.Tracker is { } tracker)
            {
                if (context.TryCounters(Metadata.OperatorId) is { } cnt)
                {
                    cnt.RecordPeakOwnerBytes(context.Budget.PeakOrdinaryUsedBytes);
                }
                if (DidSpill)
                {
                    tracker.RecordContinuation(
                        PlanContinuationEventKind.RunSpilled,
                        Metadata.OperatorId,
                        oldSegmentId: "aggregate-resident",
                        newSegmentId: $"aggregate-spilled-runs:{totalRuns}",
                        cause: $"aggregate store evicted {totalEvictions} batch(es) to temporary runs",
                        acceptedSemanticFrontier: InputRowCount,
                        retainedInputReceipt: $"runs={totalRuns},evictions={totalEvictions},reloads={totalReloads}");
                }
            }
            return true;
        }
        finally
        {
            Family2ExecutionHelpers.ClearProbe(probe, keys);
            store.Dispose();
        }
    }

    private void BindStandaloneRow(in PhysicalRow row)
    {
        if (_coveringCursor is not null)
        {
            _coveringCursor.BindValues(row.MaterializedValues);
            _evalRow!.BindReader(_coveringCursor);
        }
        else if (_activeReader is not null && row.PrimaryRowId != default)
        {
            _activeReader.Position(row.PrimaryRowId);
            _evalRow!.BindReader(_activeReader);
        }
        if (_childCarriesComplexSlots)
        {
            _evalRow!.BindComplex(row.MaterializedValues, row.MaterializedFlags);
        }
        else if (row.MaterializedValues is not null)
        {
            _evalRow!.BindTuple(row.MaterializedValues, row.MaterializedFlags);
        }
    }

    private static void ReleasePhysicalRowValues(ref PhysicalRow row)
    {
        if (row.MaterializedValues is { } vals)
        {
            for (int i = 0; i < vals.Length; i++)
            {
                SelectValues.Clear(ref vals[i]);
            }
            row.MaterializedValues = null;
        }
    }

    private static void ClearOutputRows(List<NativeVariant[]>? rows)
    {
        if (rows is null)
        {
            return;
        }
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i] is { } arr)
            {
                Family2ExecutionHelpers.ClearProbe(arr, arr.Length);
            }
        }
        rows.Clear();
    }

    private void ResetExecutionState()
    {
        ClearOutputRows(_outputRows);
        _outputRows = null;
        _outputPos = 0;

        _ownedReader?.Dispose();
        _ownedReader = null;
        _activeReader = null;
        _coveringCursor = null;
        _evalRow = null;

        DidSpill = false;
        SpilledRunCount = 0;
        EvictionCount = 0;
        InputRowCount = 0;
        OutputGroupCount = 0;
        _opened = false;
    }

    // =========================================================================
    // Cursor-Host Live Cutover (Replaces SelectCursor.Groups / SpilledGroups / StreamingCrossGroups)
    // =========================================================================

    /// <summary>
    /// Live cursor cutover entry point replacing <c>SelectCursor.Preparer.Groups</c> and <c>SpilledGroups</c>
    /// (Master Plan §5.4, Wave R6). Uses <see cref="GroupCompositeKeyStore"/> + <see cref="GroupRelationalHashStore"/>
    /// (eliminating the legacy <c>O(G^2)</c> sorted-list insertion fallback) and <see cref="SpillableAggregateStore"/>.
    /// </summary>
    internal static List<ResultRow>? ExecuteForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> roots,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        int keys = plan.Keys.Count;
        List<AggregateSpec> aggregates = plan.Aggregates;
        int slotWidth = keys + aggregates.Count;
        host.SlotWidth = slotWidth;

        HashSet<ColumnDescriptor>? mixedBigIntSumColumns = AggregateEvaluator.FindMixedBigIntSumColumns(aggregates);
        if (keys > 0 && host.ShouldSpillForEstimatedBytes((long)roots.Count * Math.Max(1, slotWidth) * 64L))
        {
            return ExecuteSpilledForCursor(host, roots, keys, aggregates, mixedBigIntSumColumns, out failure);
        }

        List<NativeVariant> slots = host.Slots;
        var states = new List<AggregateState>();
        using var statesScope = new AggregateListScope(states);
        var sorted = new List<int>();

        int NewGroup()
        {
            int index = slots.Count / Math.Max(1, slotWidth);
            for (int i = 0; i < slotWidth; i++)
            {
                slots.Add(default);
            }
            for (int a = 0; a < aggregates.Count; a++)
            {
                states.Add(default);
            }
            return slotWidth == 0 ? 0 : index;
        }

        if (keys == 0)
        {
            NewGroup();
            sorted.Add(0);
        }

        bool hasDerivedSource = plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null;
        TextCollation? collation = plan.Context.DatabaseOrder;
        DatabaseCollation? groupCollation = collation as DatabaseCollation;
        bool useGroupComposite = keys > 0 && groupCollation is not null;
        var groupCommons = new VarType[keys];
        var groupGuid = new bool[keys];
        var groupBareType = new byte?[keys];
        var groupExtent = new TextKeyExtent[keys];
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildGroupKeySpecs(plan);
        for (int k = 0; k < keys; k++)
        {
            groupGuid[k] = keySpecs[k].IsGuid;
            groupBareType[k] = keySpecs[k].BareNativeType;
            groupExtent[k] = keySpecs[k].UseIndexedPrefix ? TextKeyExtent.IndexedPrefix : TextKeyExtent.WholeSeekArgument;
        }

        bool isGeneral = Family2ExecutionHelpers.IsGeneralCollation(collation);
        bool allowGroupByAllLengths = isGeneral
            && host.Kind == ResultKind.Snapshot
            && !host.Derived
            && !hasDerivedSource
            && plan.Tree is null
            && plan.Sources.Count == 1
            && plan.ComplexExpansionList.Count == 0;
        // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 call 201 dm10):
        // SELECT M, Count(*) AS C FROM (SELECT M FROM DM) AS Sub GROUP BY M truncates Memo keys to 255 chars on
        // General-collation Snapshot just like single-table GROUP BY Memo.
        bool allowDerivedBaseMemoGroupBy = isGeneral
            && host.Kind == ResultKind.Snapshot
            && !host.Derived
            && !host.IsDerivedTable
            && !host.IsSubquery
            && plan.Tree is null
            && plan.Sources.Count == 1
            && plan.Sources[0].Subquery is { } derivedMemoSrc
            && plan.Sources[0].SavedQueryName is null
            && plan.ComplexExpansionList.Count == 0
            && derivedMemoSrc.Sources.Count == 1
            && derivedMemoSrc.Sources[0].Subquery is null
            && derivedMemoSrc.Predicate == SelectPredicate.All
            && derivedMemoSrc.Top is null
            && !derivedMemoSrc.Grouped
            && !derivedMemoSrc.IsUnion
            && !derivedMemoSrc.IsCrosstab;

        var relationalComparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: false);
        ulong hashSeed = host.ExecutionOptions?.HashSeed ?? 0x9E3779B97F4A7C15UL;
        var groupCompositeKeys = new GroupCompositeKeyStore();
        var groupRelationalHash = new GroupRelationalHashStore();
        bool relationalHashInitialized = false;
        NativeVariant[] probe = new NativeVariant[Math.Max(keys, 1)];
        SqlFailure? unprobedMixedBigInt = null;
        Func<ExpressionFailure, SqlFailure> mapFail = host.At;
        bool isDerivedOrSubquery = host.IsDerivedTable || host.IsSubquery;

        try
        {
            foreach (ResultRow root in roots)
            {
                host.Stand(root);
                if (!EvaluateGroupKeys(plan, host, keys, probe, allowGroupByAllLengths, allowDerivedBaseMemoGroupBy, isDerivedOrSubquery, mapFail, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    return null;
                }

                int group;
                if (keys == 0)
                {
                    group = 0;
                }
                else
                {
                    int probeKeyLen = 0;
                    if (useGroupComposite
                        && !AggregateEvaluator.TryEncodeGroupCompositeKey(probe, keys, groupCollation, groupCommons, groupGuid, groupBareType, groupExtent, ref groupCompositeKeys, out probeKeyLen))
                    {
                        useGroupComposite = false;
                        if (sorted.Count > 0)
                        {
                            groupRelationalHash.BuildFromExistingGroups(sorted.Count, slots, slotWidth, keys, relationalComparer, hashSeed);
                            relationalHashInitialized = true;
                        }
                    }

                    ReadOnlySpan<byte> probeKeySpan = useGroupComposite ? groupCompositeKeys.ProbeSpan(probeKeyLen) : default;
                    ulong relHashVal = 0;
                    bool hasRelHash = false;
                    if (useGroupComposite)
                    {
                        group = groupCompositeKeys.FindGroup(probeKeySpan);
                    }
                    else
                    {
                        if (!relationalHashInitialized && sorted.Count > 0)
                        {
                            groupRelationalHash.BuildFromExistingGroups(sorted.Count, slots, slotWidth, keys, relationalComparer, hashSeed);
                            relationalHashInitialized = true;
                        }
                        group = groupRelationalHash.FindGroup(probe.AsSpan(0, keys), slots, slotWidth, keys, relationalComparer, hashSeed, out relHashVal, out hasRelHash, out failure);
                        if (failure is not null)
                        {
                            Family2ExecutionHelpers.ClearProbe(probe, keys);
                            return null;
                        }
                    }

                    if (group < 0)
                    {
                        group = NewGroup();
                        for (int k = 0; k < keys; k++)
                        {
                            slots[(group * slotWidth) + k] = probe[k];
                            probe[k] = default;
                        }
                        if (useGroupComposite)
                        {
                            groupCompositeKeys.AddKey(probeKeySpan);
                        }
                        else
                        {
                            groupRelationalHash.AddGroup(group, relHashVal, hasRelHash);
                            relationalHashInitialized = true;
                        }
                        sorted.Add(group);
                    }
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                }

                for (int a = 0; a < aggregates.Count; a++)
                {
                    if (!AggregateEvaluator.Step(plan, host, aggregates[a], ref CollectionsMarshal.AsSpan(states)[(group * aggregates.Count) + a], mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure))
                    {
                        return null;
                    }
                }
            }

            if (keys > 0 && sorted.Count > 1)
            {
                if (useGroupComposite)
                {
                    groupCompositeKeys.SortGroupIds(sorted);
                }
                else if (!GroupRelationalHashStore.TrySortGroupIdsRelational(sorted, slots, slotWidth, keys, relationalComparer, out failure))
                {
                    return null;
                }
            }
        }
        finally
        {
            Family2ExecutionHelpers.ClearProbe(probe, keys);
            groupCompositeKeys.Dispose();
        }

        if (unprobedMixedBigInt is not null)
        {
            failure = unprobedMixedBigInt;
            return null;
        }

        int groupCount = slotWidth == 0 ? sorted.Count : slots.Count / slotWidth;
        for (int g = 0; g < groupCount; g++)
        {
            for (int a = 0; a < aggregates.Count; a++)
            {
                slots[(g * slotWidth) + keys + a] = AggregateEvaluator.Finish(plan, aggregates[a], ref CollectionsMarshal.AsSpan(states)[(g * aggregates.Count) + a], out failure);
                if (failure is not null)
                {
                    return null;
                }
            }
        }

        var rows = new List<ResultRow>();
        foreach (int g in sorted)
        {
            if (plan.Having is { } having)
            {
                host.CurrentGroup = g;
                RowTest t = having.Test(host);
                if (t == RowTest.Failed)
                {
                    failure = host.At(having.LastFailure!);
                    return null;
                }
                if (t == RowTest.NoMatch)
                {
                    continue;
                }
            }
            rows.Add(new ResultRow(default, g, rows.Count));
        }
        return rows;
    }

    private static List<ResultRow>? ExecuteSpilledForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> roots,
        int keys,
        List<AggregateSpec> aggregates,
        HashSet<ColumnDescriptor>? mixedBigIntSumColumns,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        int slotWidth = keys + aggregates.Count;
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildGroupKeySpecs(plan);
        TextCollation? collation = plan.Context.DatabaseOrder;
        var comparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: collation is DatabaseCollation);
        bool compositeActive = comparer.UseCompositeIndexKeys;
        VarType[] seenTypes = new VarType[keys];

        SpillableAggregateStore store = new(
            comparer,
            keys,
            aggregates.Count,
            host.GetSpillBudget(),
            host.ExecutionOptions!.TempStore,
            host.ExecutionOptions,
            descriptorVersion: 1,
            keyDescriptorId: 1,
            cancellation: host.CancellationToken);

        bool isGeneral = Family2ExecutionHelpers.IsGeneralCollation(collation);
        bool allowGroupByAllLengths = isGeneral
            && host.Kind == ResultKind.Snapshot
            && !host.Derived
            && !(plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null)
            && plan.Tree is null
            && plan.Sources.Count == 1
            && plan.ComplexExpansionList.Count == 0;
        bool allowDerivedBaseMemoGroupBy = isGeneral
            && host.Kind == ResultKind.Snapshot
            && !host.Derived
            && !host.IsDerivedTable
            && !host.IsSubquery
            && plan.Tree is null
            && plan.Sources.Count == 1
            && plan.Sources[0].Subquery is { } spillDerivedMemoSrc
            && plan.Sources[0].SavedQueryName is null
            && plan.ComplexExpansionList.Count == 0
            && spillDerivedMemoSrc.Sources.Count == 1
            && spillDerivedMemoSrc.Sources[0].Subquery is null
            && spillDerivedMemoSrc.Predicate == SelectPredicate.All
            && spillDerivedMemoSrc.Top is null
            && !spillDerivedMemoSrc.Grouped
            && !spillDerivedMemoSrc.IsUnion
            && !spillDerivedMemoSrc.IsCrosstab;

        NativeVariant[] probe = new NativeVariant[keys];
        SqlFailure? unprobedMixedBigInt = null;
        int preFallbackSpilledRuns = 0;
        int preFallbackEvictions = 0;
        int preFallbackReloads = 0;
        long preFallbackSpillWriteBytes = 0;
        Func<ExpressionFailure, SqlFailure> mapFail = host.At;
        bool isDerivedOrSubquery = host.IsDerivedTable || host.IsSubquery;
        List<NativeVariant> slots = host.Slots;

        try
        {
            foreach (ResultRow root in roots)
            {
                host.Stand(root);
                if (!EvaluateGroupKeys(plan, host, keys, probe, allowGroupByAllLengths, allowDerivedBaseMemoGroupBy, isDerivedOrSubquery, mapFail, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    return null;
                }

                if (compositeActive && !CompositeSqlKeys.TryCheckUniformRowCompatibility(probe, keySpecs, collation as DatabaseCollation, seenTypes))
                {
                    compositeActive = false;
                    if (store.SpilledRunCount == 0)
                    {
                        comparer.UseCompositeIndexKeys = false;
                        if (!store.TryResortResidentAfterComparerFallback(out failure))
                        {
                            Family2ExecutionHelpers.ClearProbe(probe, keys);
                            return null;
                        }
                    }
                    else
                    {
                        preFallbackSpilledRuns += store.SpilledRunCount;
                        preFallbackEvictions += store.EvictionCount;
                        preFallbackReloads += store.ReloadCount;
                        long oldFrameHeadroom = store.MaxObservedFrameBytes;
                        SqlExecutionBudget spillBudget = host.GetSpillBudget();
                        var relationalComparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: false);
                        SpillableAggregateStore relationalStore = new(
                            relationalComparer,
                            keys,
                            aggregates.Count,
                            spillBudget,
                            host.ExecutionOptions!.TempStore,
                            host.ExecutionOptions,
                            descriptorVersion: 1,
                            keyDescriptorId: 1,
                            cancellation: host.CancellationToken);
                        if (!store.TryDrainInKeyOrder(
                                g =>
                                {
                                    if (!relationalStore.TryImportGroupState(g, out SqlFailure? impFail))
                                    {
                                        return impFail;
                                    }
                                    if (relationalStore.ResidentGroupCount > 0 && spillBudget.OrdinaryRemainingBytes < oldFrameHeadroom)
                                    {
                                        if (!relationalStore.EvictAllResident(out SqlFailure? evFail))
                                        {
                                            return evFail;
                                        }
                                    }
                                    return null;
                                },
                                out failure))
                        {
                            relationalStore.Dispose();
                            Family2ExecutionHelpers.ClearProbe(probe, keys);
                            return null;
                        }
                        preFallbackSpillWriteBytes += store.TotalSpillWriteBytes;
                        store.Dispose();
                        store = relationalStore;
                        comparer = relationalComparer;
                    }
                }

                if (!store.TryGetOrCreateGroup(probe, out AggregateGroupState? group, out _, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    return null;
                }
                Family2ExecutionHelpers.ClearProbe(probe, keys);

                for (int a = 0; a < aggregates.Count; a++)
                {
                    AggregateState st = AggregateEvaluator.ToAggregateState(group!.Accumulators[a]);
                    group.Accumulators[a].Value = default;
                    if (!AggregateEvaluator.Step(plan, host, aggregates[a], ref st, mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure))
                    {
                        SelectValues.Clear(ref st.Value);
                        return null;
                    }
                    if (!store.TryCommitCellStep(group, a, AggregateEvaluator.ToAccumulator(st), out failure))
                    {
                        SelectValues.Clear(ref st.Value);
                        return null;
                    }
                }
            }

            if (unprobedMixedBigInt is not null)
            {
                failure = unprobedMixedBigInt;
                return null;
            }

            var rows = new List<ResultRow>();
            if (!store.TryDrainInKeyOrder(
                    group =>
                    {
                        int g = slots.Count / Math.Max(1, slotWidth);
                        for (int i = 0; i < slotWidth; i++)
                        {
                            slots.Add(default);
                        }
                        for (int k = 0; k < keys; k++)
                        {
                            slots[(g * slotWidth) + k] = SelectValues.Copy(group.Keys[k]);
                        }
                        for (int a = 0; a < aggregates.Count; a++)
                        {
                            AggregateState st = AggregateEvaluator.ToAggregateState(group.Accumulators[a]);
                            group.Accumulators[a].Value = default;
                            slots[(g * slotWidth) + keys + a] = AggregateEvaluator.Finish(plan, aggregates[a], ref st, out SqlFailure? finFail);
                            if (finFail is not null)
                            {
                                SelectValues.Clear(ref st.Value);
                                return finFail;
                            }
                        }
                        if (plan.Having is { } having)
                        {
                            host.CurrentGroup = g;
                            RowTest t = having.Test(host);
                            if (t == RowTest.Failed)
                            {
                                return host.At(having.LastFailure!);
                            }
                            if (t == RowTest.NoMatch)
                            {
                                return null;
                            }
                        }
                        rows.Add(new ResultRow(default, g, rows.Count));
                        return null;
                    },
                    out failure))
            {
                return null;
            }

            int totalRuns = preFallbackSpilledRuns + store.SpilledRunCount;
            int totalEvictions = preFallbackEvictions + store.EvictionCount;
            int totalReloads = preFallbackReloads + store.ReloadCount;
            long spillWriteBytes = preFallbackSpillWriteBytes + store.TotalSpillWriteBytes;
            if (host.LivePlanTracker is { } aggTracker)
            {
                int aggOp = host.ExecutionOptions?.PlanTracker is not null
                    ? host.ExecutionOptions.HashOperatorId
                    : host.ResolveOperatorId(PlanOperatorKind.HashAggregate);
                aggTracker.MarkOperatorExecuted(aggOp);
                if (aggTracker.TryGetCounters(aggOp, out PlanOperatorExecutionCounters? aggCounters))
                {
                    aggCounters!.RecordPeakOwnerBytes(host.GetSpillBudget().PeakOrdinaryUsedBytes);
                    if (spillWriteBytes > 0)
                    {
                        aggCounters.AddTempWriteBytes(spillWriteBytes);
                    }
                    if (totalRuns > 0 || totalEvictions > 0)
                    {
                        aggCounters.AddRunPartitionCount(Math.Max(1, Math.Max(totalRuns, totalEvictions)));
                    }
                }
                if (totalRuns > 0 || totalEvictions > 0)
                {
                    aggTracker.RecordContinuation(
                        PlanContinuationEventKind.RunSpilled,
                        aggOp,
                        oldSegmentId: "aggregate-resident",
                        newSegmentId: $"aggregate-spilled-runs:{totalRuns}",
                        cause: $"aggregate store evicted {totalEvictions} batch(es) to temporary runs",
                        acceptedSemanticFrontier: roots.Count,
                        retainedInputReceipt: $"runs={totalRuns},evictions={totalEvictions},reloads={totalReloads},writeBytes={spillWriteBytes}");
                }
            }
            return rows;
        }
        finally
        {
            store.Dispose();
        }
    }

    /// <summary>
    /// Evaluates ungrouped aggregates (<c>GROUP BY</c>-less) over a pure cross-product <see cref="CrossNode"/> without
    /// materializing <c>PairBudget</c>-limited <see cref="RowId"/> tuple lists (b4f49df021.a1 call 124; replaces
    /// <c>SelectCursor.Preparer.StreamingCrossGroups</c>).
    /// </summary>
    internal static List<ResultRow>? ExecuteStreamingCrossGroupsForCursor(
        IFamily2ExecutionHost host,
        SourceNode tree,
        out SqlFailure? failure)
    {
        var slotsList = new List<int>(host.Readers.Length);
        CollectCrossSlots(tree, slotsList);
        var tableRows = new List<RowId>[slotsList.Count];
        for (int i = 0; i < slotsList.Count; i++)
        {
            if (host.ScanAll(slotsList[i], out failure) is not { } scanned)
            {
                return null;
            }
            if (scanned.Count == 0)
            {
                return ExecuteForCursor(host, [], out failure);
            }
            tableRows[i] = scanned;
        }

        BoundSelect plan = host.Plan;
        List<AggregateSpec> aggregates = plan.Aggregates;
        host.SlotWidth = aggregates.Count;
        for (int a = 0; a < aggregates.Count; a++)
        {
            host.Slots.Add(default);
        }

        var states = new AggregateState[aggregates.Count];
        HashSet<ColumnDescriptor>? mixedBigIntSumColumns = AggregateEvaluator.FindMixedBigIntSumColumns(aggregates);
        SqlFailure? unprobedMixedBigInt = null;
        Func<ExpressionFailure, SqlFailure> mapFail = host.At;

        for (int i = 0; i < slotsList.Count; i++)
        {
            int slot = slotsList[i];
            host.NullExtended[slot] = false;
            host.Readers[slot]!.Position(tableRows[i][0]);
        }

        int[] idx = new int[slotsList.Count];
        int steps = 0;
        try
        {
            while (true)
            {
                if ((++steps & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "OperationCanceled", "query execution was canceled");
                    return null;
                }
                if (host.WhereCurrent(out failure) is not bool keep)
                {
                    return null;
                }
                if (keep)
                {
                    for (int a = 0; a < aggregates.Count; a++)
                    {
                        if (!AggregateEvaluator.Step(plan, host, aggregates[a], ref states[a], mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure))
                        {
                            return null;
                        }
                    }
                }
                int p = slotsList.Count - 1;
                while (p >= 0)
                {
                    if (++idx[p] < tableRows[p].Count)
                    {
                        host.Readers[slotsList[p]]!.Position(tableRows[p][idx[p]]);
                        break;
                    }
                    idx[p] = 0;
                    host.Readers[slotsList[p]]!.Position(tableRows[p][0]);
                    p--;
                }
                if (p < 0)
                {
                    break;
                }
            }
            if (unprobedMixedBigInt is not null)
            {
                failure = unprobedMixedBigInt;
                return null;
            }
            for (int a = 0; a < aggregates.Count; a++)
            {
                host.Slots[a] = AggregateEvaluator.Finish(plan, aggregates[a], ref states[a], out failure);
                if (failure is not null)
                {
                    return null;
                }
            }
            var rows = new List<ResultRow>(1);
            if (plan.Having is { } having)
            {
                host.CurrentGroup = 0;
                RowTest t = having.Test(host);
                if (t == RowTest.Failed)
                {
                    failure = host.At(having.LastFailure!);
                    return null;
                }
                if (t == RowTest.NoMatch)
                {
                    return rows;
                }
            }
            rows.Add(new ResultRow(default, 0, 0));
            return rows;
        }
        finally
        {
            for (int a = 0; a < states.Length; a++)
            {
                SelectValues.Clear(ref states[a].Value);
            }
        }
    }

    internal static bool EvaluateGroupKeys(
        BoundSelect plan,
        IExpressionRow row,
        int keys,
        NativeVariant[] probe,
        bool allowGroupByAllLengths,
        bool allowDerivedBaseMemo,
        bool isDerivedOrSubquery,
        Func<ExpressionFailure, SqlFailure> mapFail,
        out SqlFailure? failure)
    {
        failure = null;
        for (int k = 0; k < keys; k++)
        {
            BoundExpression key = plan.Keys[k];
            if (!key.Evaluate(row))
            {
                Family2ExecutionHelpers.ClearProbe(probe, k);
                failure = mapFail(key.LastFailure!);
                return false;
            }
            if (key.ValueIsExtendedDateTime && key.UsesDomainFunctions)
            {
                Family2ExecutionHelpers.ClearProbe(probe, k);
                failure = SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.ExtendedDateTimeProjection",
                    "GROUP BY over a DATETIME2 domain-function expression is not recorded");
                return false;
            }
            if (plan.KeyCoerceToText[k] && key.Value.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (key.ValueIsExtendedDateTime || key.Value.Vt != (ushort)VarType.Bstr))
            {
                if (!SelectProjectionCoercer.TryProjectValue(key.Value, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, key.ValueIsExtendedDateTime))
                {
                    Family2ExecutionHelpers.ClearProbe(probe, k);
                    failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY text coercion failed");
                    return false;
                }
                probe[k] = asText;
                continue;
            }
            if (plan.KeyMemoPrefix[k] && key.Value.Vt == (ushort)VarType.Bstr && Bstrs.Chars(key.Value.Pointer).Length > 255)
            {
                bool isCalculatedMemo = key.BareField?.Column is { } memoCol && memoCol.CalculatedResultType == NativeTypes.Memo;
                if (plan.KeyReferenced[k])
                {
                    if (isCalculatedMemo || (!allowGroupByAllLengths && !allowDerivedBaseMemo) || isDerivedOrSubquery)
                    {
                        Family2ExecutionHelpers.ClearProbe(probe, k);
                        failure = SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.GroupByLongValue",
                            isCalculatedMemo
                                ? "projected GROUP BY calculated Memo longer than 255 units (qualified.md R-SORT-3 Length510)"
                                : "projected GROUP BY plain Memo longer than 255 units outside single-table General-collation Snapshot is not recorded (r-q93 records Snapshot GeneralLegacy single-table only)");
                        return false;
                    }
                    // evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 calls 71, 166 ACCDB & MDB):
                    // GROUP BY over a plain Memo column on single-table General-collation Snapshot groups on the 255-character prefix and returns 255-character truncated BSTRs.
                    probe[k] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Family2ExecutionHelpers.AllocBstrPrefix(key.Value.Pointer, 255) };
                    continue;
                }
            }
            probe[k] = SelectValues.Copy(key.Value);
        }
        return true;
    }

    private static void CollectCrossSlots(SourceNode node, List<int> slots)
    {
        if (node is TableNode t)
        {
            slots.Add(t.Slots[0]);
        }
        else if (node is CrossNode cross)
        {
            foreach (SourceNode item in cross.Items)
            {
                CollectCrossSlots(item, slots);
            }
        }
    }
}
