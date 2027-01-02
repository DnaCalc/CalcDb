using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Execution;

/// <summary>
/// <c>O(1)</c>-memory-per-group streaming aggregation operator implementing <see cref="IPhysicalOperator"/> when the
/// child's <see cref="PhysicalPlanNode.DeliveredOrder"/> already groups equal <c>GROUP BY</c> keys together
/// (or for ungrouped global aggregation with <c>Keys.Count == 0</c>; Master Plan §§5.3–5.4, Wave R6).
/// <para>
/// Retains only a single active group's keys and accumulators at any point in time, evaluates <c>HAVING</c> lazily on
/// group boundaries, and preserves exact ACE aggregate <c>Step</c>/<c>Finish</c> semantics (including empty global
/// single-row vs empty grouped zero-row behavior).
/// </para>
/// </summary>
public sealed class StreamAggregateOp : IPhysicalOperator
{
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
    private SqlKeyComparer? _comparer;
    private HashSet<ColumnDescriptor>? _mixedBigIntSumColumns;

    private NativeVariant[]? _currentKeys;
    private NativeVariant[]? _probeKeys;
    private AggregateState[]? _currentStates;
    private bool _hasActiveGroup;
    private bool _childExhausted;
    private bool _emittedEmptyGlobal;
    private bool _allowGroupByAllLengths;
    private SqlFailure? _unprobedMixedBigInt;
    private ExpressionEvaluator[]? _keyEvaluators;
    private SelectProjectionCoercer.ConditionalEvaluators?[]? _keyCondEvaluators;
    private ExpressionEvaluator?[]? _aggArgEvaluators;
    private SelectProjectionCoercer.ConditionalEvaluators?[]? _aggCondEvaluators;
    private bool _condEvaluatorsInitialized;
    private ExpressionEvaluator? _havingEvaluator;
    private bool _opened;
    private bool _disposed;

    public StreamAggregateOp(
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

    public long InputRowCount { get; private set; }

    public long EmittedGroupCount { get; private set; }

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
        int aggCount = _bound.Aggregates.Count;
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildGroupKeySpecs(_bound);
        _comparer = new SqlKeyComparer(_bound.Context.DatabaseOrder, keySpecs, useCompositeIndexKeys: false);
        _mixedBigIntSumColumns = AggregateEvaluator.FindMixedBigIntSumColumns(_bound.Aggregates);
        _currentKeys = keys > 0 ? new NativeVariant[keys] : [];
        _probeKeys = keys > 0 ? new NativeVariant[keys] : [];
        _currentStates = aggCount > 0 ? new AggregateState[aggCount] : [];
        _allowGroupByAllLengths = Family2ExecutionHelpers.IsGeneralCollation(_bound.Context.DatabaseOrder)
            && context.CursorKind == ResultKind.Snapshot
            && !context.IsSubquery
            && _bound.Tree is null
            && _bound.Sources.Count == 1
            && _bound.Sources[0].Subquery is null
            && _bound.ComplexExpansionList.Count == 0;
        _hasActiveGroup = false;
        _childExhausted = false;
        _emittedEmptyGlobal = false;
        _unprobedMixedBigInt = null;
        _opened = true;
        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        failure = null;
        row = default;
        if (!_opened)
        {
            failure = SqlFailure.Open(SqlPhase.Fetch, "InvalidState", "StreamAggregateOp has not been opened.");
            return PullStatus.Failure;
        }

        int keys = _bound.Keys.Count;
        List<AggregateSpec> aggregates = _bound.Aggregates;
        Func<ExpressionFailure, SqlFailure> mapFail = f => SqlFailure.Of(f, SqlPhase.Open, _bound.Source, 0, _bound.Source.Length);

        while (true)
        {
            if (context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Fetch);
                return PullStatus.Failure;
            }

            if (_childExhausted)
            {
                if (_hasActiveGroup)
                {
                    _hasActiveGroup = false;
                    if (_unprobedMixedBigInt is not null)
                    {
                        failure = _unprobedMixedBigInt;
                        ClearCurrentGroup();
                        return PullStatus.Failure;
                    }
                    if (!TryFinishActiveGroup(mapFail, out NativeVariant[]? finishedRow, out bool matchedHaving, out failure))
                    {
                        return PullStatus.Failure;
                    }
                    if (matchedHaving)
                    {
                        row = PhysicalRow.FromValues(finishedRow!, orderToken: EmittedGroupCount++);
                        return PullStatus.Row;
                    }
                    return PullStatus.End;
                }

                // Ungrouped global aggregate over 0 input rows emits 1 row (unless HAVING rejects it).
                if (keys == 0 && !_emittedEmptyGlobal)
                {
                    _emittedEmptyGlobal = true;
                    if (!TryFinishActiveGroup(mapFail, out NativeVariant[]? emptyRow, out bool matchedHaving, out failure))
                    {
                        return PullStatus.Failure;
                    }
                    if (matchedHaving)
                    {
                        row = PhysicalRow.FromValues(emptyRow!, orderToken: EmittedGroupCount++);
                        return PullStatus.Row;
                    }
                }
                return PullStatus.End;
            }

            PullStatus st = _child.PullNext(context, out PhysicalRow inputRow, out failure);
            if (st == PullStatus.Failure)
            {
                ClearCurrentGroup();
                return PullStatus.Failure;
            }
            if (st == PullStatus.End)
            {
                _childExhausted = true;
                continue;
            }

            InputRowCount++;
            BindRow(inputRow);

            if (keys > 0)
            {
                if (!_condEvaluatorsInitialized)
                {
                    _keyCondEvaluators = HashAggregateOp.CreateKeyConditionalEvaluators(_bound);
                    _aggCondEvaluators = HashAggregateOp.CreateAggConditionalEvaluators(_bound);
                    _condEvaluatorsInitialized = true;
                }
                if (!HashAggregateOp.EvaluateGroupKeys(
                        _bound,
                        _evalRow!,
                        keys,
                        _keyEvaluators ??= HashAggregateOp.CreateKeyEvaluators(_bound),
                        _keyCondEvaluators,
                        _probeKeys!,
                        _allowGroupByAllLengths,
                        allowDerivedBaseMemo: false,
                        isDerivedOrSubquery: context.IsSubquery,
                        mapFail,
                        out failure))
                {
                    ReleasePhysicalRowValues(ref inputRow);
                    Family2ExecutionHelpers.ClearProbe(_probeKeys!, keys);
                    ClearCurrentGroup();
                    return PullStatus.Failure;
                }

                if (!_hasActiveGroup)
                {
                    (_currentKeys, _probeKeys) = (_probeKeys, _currentKeys);
                    _hasActiveGroup = true;
                }
                else
                {
                    if (!_comparer!.TryAreSqlKeysEqual(_currentKeys!, _probeKeys!, out bool sameGroup, out failure))
                    {
                        ReleasePhysicalRowValues(ref inputRow);
                        Family2ExecutionHelpers.ClearProbe(_probeKeys!, keys);
                        ClearCurrentGroup();
                        return PullStatus.Failure;
                    }

                    if (!sameGroup)
                    {
                        // Group boundary crossed! Finish the previous group, start the new group with the current row,
                        // and emit the finished group immediately if HAVING passes!
                        if (!TryFinishActiveGroup(mapFail, out NativeVariant[]? completedRow, out bool matchedHaving, out failure))
                        {
                            ReleasePhysicalRowValues(ref inputRow);
                            Family2ExecutionHelpers.ClearProbe(_probeKeys!, keys);
                            return PullStatus.Failure;
                        }

                        // Install new group's keys and step its first row into fresh accumulators.
                        (_currentKeys, _probeKeys) = (_probeKeys, _currentKeys);
                        _hasActiveGroup = true;
                        BindRow(inputRow);
                        _aggArgEvaluators ??= HashAggregateOp.CreateAggArgEvaluators(_bound);
                        if (!_condEvaluatorsInitialized)
                        {
                            _keyCondEvaluators = HashAggregateOp.CreateKeyConditionalEvaluators(_bound);
                            _aggCondEvaluators = HashAggregateOp.CreateAggConditionalEvaluators(_bound);
                            _condEvaluatorsInitialized = true;
                        }
                        for (int a = 0; a < aggregates.Count; a++)
                        {
                            if (!AggregateEvaluator.Step(_bound, _evalRow!, aggregates[a], _aggArgEvaluators[a], ref _currentStates![a], _mixedBigIntSumColumns, ref _unprobedMixedBigInt, mapFail, out failure, _aggCondEvaluators?[a]))
                            {
                                if (completedRow is not null)
                                {
                                    Family2ExecutionHelpers.ClearProbe(completedRow, completedRow.Length);
                                }
                                ReleasePhysicalRowValues(ref inputRow);
                                ClearCurrentGroup();
                                return PullStatus.Failure;
                            }
                        }
                        ReleasePhysicalRowValues(ref inputRow);

                        if (matchedHaving)
                        {
                            row = PhysicalRow.FromValues(completedRow!, orderToken: EmittedGroupCount++);
                            return PullStatus.Row;
                        }
                        continue;
                    }

                    // Same group: release temporary probe key copies.
                    Family2ExecutionHelpers.ClearProbe(_probeKeys!, keys);
                }
            }
            else
            {
                _hasActiveGroup = true;
            }

            // Step current input row into active group's accumulators.
            _aggArgEvaluators ??= HashAggregateOp.CreateAggArgEvaluators(_bound);
            if (!_condEvaluatorsInitialized)
            {
                _keyCondEvaluators = HashAggregateOp.CreateKeyConditionalEvaluators(_bound);
                _aggCondEvaluators = HashAggregateOp.CreateAggConditionalEvaluators(_bound);
                _condEvaluatorsInitialized = true;
            }
            for (int a = 0; a < aggregates.Count; a++)
            {
                if (!AggregateEvaluator.Step(_bound, _evalRow!, aggregates[a], _aggArgEvaluators[a], ref _currentStates![a], _mixedBigIntSumColumns, ref _unprobedMixedBigInt, mapFail, out failure, _aggCondEvaluators?[a]))
                {
                    ReleasePhysicalRowValues(ref inputRow);
                    ClearCurrentGroup();
                    return PullStatus.Failure;
                }
            }
            ReleasePhysicalRowValues(ref inputRow);
        }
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

    private bool TryFinishActiveGroup(
        Func<ExpressionFailure, SqlFailure> mapFail,
        out NativeVariant[]? finishedRow,
        out bool matchedHaving,
        out SqlFailure? failure)
    {
        failure = null;
        finishedRow = null;
        matchedHaving = false;

        int keys = _bound.Keys.Count;
        List<AggregateSpec> aggregates = _bound.Aggregates;
        int slotWidth = keys + aggregates.Count;
        var vals = new NativeVariant[slotWidth];

        for (int k = 0; k < keys; k++)
        {
            vals[k] = _currentKeys![k];
            _currentKeys[k] = default;
        }
        for (int a = 0; a < aggregates.Count; a++)
        {
            vals[keys + a] = AggregateEvaluator.Finish(_bound, aggregates[a], ref _currentStates![a], out failure);
            _currentStates[a] = default;
            if (failure is not null)
            {
                Family2ExecutionHelpers.ClearProbe(vals, slotWidth);
                ClearCurrentGroup();
                return false;
            }
        }

        if (_bound.Having is { } having)
        {
            _evalRow!.BindReader(null);
            _evalRow.BindTuple(vals, null);
            ExpressionEvaluator havingEval = _havingEvaluator ??= having.CreateEvaluator();
            RowTest t = havingEval.Test(_evalRow);
            if (t == RowTest.Failed)
            {
                Family2ExecutionHelpers.ClearProbe(vals, slotWidth);
                failure = mapFail(havingEval.LastFailure!);
                return false;
            }
            if (t == RowTest.NoMatch)
            {
                Family2ExecutionHelpers.ClearProbe(vals, slotWidth);
                matchedHaving = false;
                return true;
            }
        }

        finishedRow = vals;
        matchedHaving = true;
        return true;
    }

    private void BindRow(in PhysicalRow row)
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

    private void ClearCurrentGroup()
    {
        if (_currentKeys is not null)
        {
            Family2ExecutionHelpers.ClearProbe(_currentKeys, _currentKeys.Length);
        }
        if (_currentStates is not null)
        {
            for (int a = 0; a < _currentStates.Length; a++)
            {
                SelectValues.Clear(ref _currentStates[a].Value);
                _currentStates[a] = default;
            }
        }
        _hasActiveGroup = false;
    }

    private void ResetExecutionState()
    {
        SelectProjectionCoercer.DisposeEvaluators(_keyEvaluators);
        _keyEvaluators = null;
        HashAggregateOp.DisposeConditionalEvaluators(_keyCondEvaluators);
        _keyCondEvaluators = null;
        SelectProjectionCoercer.DisposeEvaluators(_aggArgEvaluators);
        _aggArgEvaluators = null;
        HashAggregateOp.DisposeConditionalEvaluators(_aggCondEvaluators);
        _aggCondEvaluators = null;
        _condEvaluatorsInitialized = false;
        _havingEvaluator?.Dispose();
        _havingEvaluator = null;
        ClearCurrentGroup();
        if (_probeKeys is not null)
        {
            Family2ExecutionHelpers.ClearProbe(_probeKeys, _probeKeys.Length);
            _probeKeys = null;
        }
        _currentKeys = null;
        _currentStates = null;
        _comparer = null;
        _mixedBigIntSumColumns = null;
        _childExhausted = false;
        _emittedEmptyGlobal = false;
        _unprobedMixedBigInt = null;

        _ownedReader?.Dispose();
        _ownedReader = null;
        _activeReader = null;
        _coveringCursor = null;
        _evalRow = null;

        InputRowCount = 0;
        EmittedGroupCount = 0;
        _opened = false;
    }
}
