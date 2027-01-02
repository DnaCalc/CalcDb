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
/// Internal execution orchestrator for <see cref="SelectCursor.Open"/> (II-11 §§11–14, 32–33; Wave R8).
/// Implements <see cref="IFamily4ExecutionHost"/> (extending <see cref="IFamily3ExecutionHost"/> and
/// <see cref="IFamily2ExecutionHost"/>), delegates Family 1–4 execution to live <see cref="IPhysicalOperator"/>s,
/// and populates the live <see cref="PlanExecutionTracker"/> directly against the live <see cref="PhysicalPlan"/>
/// as operators execute (zero retroactive shadow compilation in <see cref="SelectCursor.CaptureInstalledPlanDiagnostic"/>).
/// </summary>
internal sealed unsafe class SelectCursorPreparer(
    BoundSelect plan,
    RowReader?[] readers,
    ResultKind kind,
    NativeVariant[] parameters,
    ISqlDatabase database,
    bool[]? observableColumns,
    NativeVariant[] outerValues,
    bool isSubquery,
    bool derived,
    SqlExecutionOptions? executionOptions = null,
    bool elideOrderBy = false,
    bool isDerivedTable = false,
    bool forceEmptyRows = false,
    int? derivedRowLimit = null,
    bool forInsertSelect = false,
    bool skipDeletedRows = false,
    bool trackUnordered = false,
    PhysicalPlan? installedPhysicalPlan = null,
    PlanExecutionTracker? livePlanTracker = null,
    bool useLiveCoveringScan = false,
    bool queryTextRoundTrip = true,
    CancellationToken cancellationToken = default) : IFamily4ExecutionHost
{
    // C-4: When OnDemandSpillOnly is true, small resident queries stay on the ACE-exact resident paths
    // (preserving ExactAceQuicksortIfResident / RecordedAceQuicksortRepresentative) and only enter spill
    // operators when estimated operator state actually exceeds Budget.OrdinaryLimitBytes.
    private bool UseSpill => executionOptions is not null
        && !executionOptions.OnDemandSpillOnly
        && (executionOptions.Budget is not null || executionOptions.TempStore is not null);

    private bool ShouldSpillForEstimatedBytes(long estimatedBytes) =>
        UseSpill
        || (executionOptions is { OnDemandSpillOnly: true, Budget: { } budget } && estimatedBytes > budget.OrdinaryLimitBytes);

    private SqlExecutionBudget GetSpillBudget() => executionOptions?.Budget ?? new SqlExecutionBudget(long.MaxValue / 4);

    private bool _topExpandedTies;
    private Dictionary<int, SqlFailure>? _unionRowMoveFailures;
    private Dictionary<int, UnionRowFailureDetail>? _unionRowFailureDetails;
    private Dictionary<(int Row, int Col), SqlFailure>? _unionCellReadFailures;
    private readonly List<NativeVariant> _slots = [];
    private readonly List<NativeVariant> _derivedSlots = [];
    private readonly List<NativeVariant[]>?[]? _joinedDerived = plan.Sources.Count > 1 && plan.Sources.Any(static s => s.Subquery is not null) ? new List<NativeVariant[]>[plan.Sources.Count] : null;
    private readonly List<RowId?>?[]? _joinedDerivedBaseRowIds = plan.Sources.Count > 1 && plan.Sources.Any(static s => s.Subquery is not null) ? new List<RowId?>[plan.Sources.Count] : null;
    private readonly bool[]? _joinedDerivedOrdered = plan.Sources.Count > 1 && plan.Sources.Any(static s => s.Subquery is not null) ? new bool[plan.Sources.Count] : null;
    private readonly long[]? _joinedDerivedRow = plan.Sources.Count > 1 && plan.Sources.Any(static s => s.Subquery is not null) ? CreateNegOneArray(plan.Sources.Count) : null;
    private readonly List<NativeVariant> _complexSlots = [];
    private readonly List<RowId?> _tuples = [];
    private readonly bool[] _nullExtended = new bool[readers.Length];
    private readonly List<(int Start, int Count, string Reason)> _runs = [];
    private NativeVariant[] _constants = [];
    private bool[] _constantIsGuid = [];
    private NativeVariant[]? _subqueryCells;
    private bool[]? _cachedValid;
    private Dictionary<int, NativeVariant[]>? _sortedCachedColumns;
    private Dictionary<int, bool[]>? _sortedCachedValid;
    private IReadOnlyList<ResultColumn> _columns = plan.ColumnList;
    private NativeVariant[]? _pivotCells;
    private int _rowHeadingCount;
    private int _pivotWidth;
    private int?[] _types = [];
    private string?[] _open = [];
    private SqlFailure?[] _reads = [];
    private int _slotWidth;
    private int _derivedWidth;
    private bool _derivedTableUnordered;
    private int _complexWidth = plan.ComplexExpansionList.Count;
    private NativeVariant[]? _probeComplex;
    private int _group = -1;
    private int _derivedRow = -1;
    private bool _joinOrderIdentified;
    private bool _isRecordedSelfTextLtJoin;
    private int _twoTableOuterSlot = -1;
    private bool _recordedOrderedTwoTableInnerLongJoin;
    private bool _recordedOrderedTwoTableInnerJoin;
    private int _distinctRowSource = -1;
    private bool _hasWhereMatch;

    // Live execution state for K-PLAN telemetry (populated directly during Open as operators run)
    private PhysicalPlan? _installedPhysicalPlan = installedPhysicalPlan;
    private PlanExecutionTracker? _planTracker = livePlanTracker;
    private bool _executedIndexSeek;
    private string? _executedIndexSeekTable;
    private bool _executedCoveringIndexScan;
    private bool _executedIndexOnlyExtrema;
    private bool _executedFamily1Pipeline;
    private bool _executedGraceHashJoin;
    private bool _executedIndexedNestedLoopJoin;
    private bool _executedMergeJoin;
    private bool _executedNestedLoopJoin;
    private long _executedInljSeekCount;
    private bool _rootReportedByLiveOperator;
    private bool _joinTelemetryRecordedOnTracker;
    private SubqueryExecutionCache? _subqueryCache;

    private static readonly byte[] NonNullAscendingPrefix = [0x7F];

    // IFamily2ExecutionHost bridge to live Family 2 execution operators (Master Plan §5.4, Wave R6)
    BoundSelect IFamily2ExecutionHost.Plan => plan;
    ISqlDatabase IFamily2ExecutionHost.Database => database;
    ResultKind IFamily2ExecutionHost.Kind => kind;
    NativeVariant[] IFamily2ExecutionHost.Parameters => parameters;
    SqlExecutionOptions? IFamily2ExecutionHost.ExecutionOptions => executionOptions;
    CancellationToken IFamily2ExecutionHost.CancellationToken => cancellationToken;
    bool IFamily2ExecutionHost.Derived => derived;
    bool IFamily2ExecutionHost.IsDerivedTable => isDerivedTable;
    bool IFamily2ExecutionHost.IsSubquery => isSubquery;
    bool IFamily2ExecutionHost.DerivedTableUnordered => _derivedTableUnordered;
    bool IFamily2ExecutionHost.RecordedOrderedTwoTableInnerLongJoin => _recordedOrderedTwoTableInnerLongJoin;
    bool IFamily2ExecutionHost.RecordedOrderedTwoTableInnerJoin => _recordedOrderedTwoTableInnerJoin;
    NativeVariant[] IFamily2ExecutionHost.Constants => _constants;
    int?[] IFamily2ExecutionHost.Types => _types;
    SqlFailure?[] IFamily2ExecutionHost.Reads => _reads;
    List<NativeVariant> IFamily2ExecutionHost.Slots => _slots;
    int IFamily2ExecutionHost.SlotWidth { get => _slotWidth; set => _slotWidth = value; }
    int IFamily2ExecutionHost.CurrentGroup { get => _group; set => _group = value; }
    List<RowId?> IFamily2ExecutionHost.Tuples => _tuples;
    RowReader?[] IFamily2ExecutionHost.Readers => readers;
    bool[] IFamily2ExecutionHost.NullExtended => _nullExtended;
    bool IFamily2ExecutionHost.JoinOrderIdentified { get => _joinOrderIdentified; set => _joinOrderIdentified = value; }
    bool IFamily2ExecutionHost.TopExpandedTies { get => _topExpandedTies; set => _topExpandedTies = value; }
    bool IFamily2ExecutionHost.UseSpill => UseSpill;
    bool IFamily2ExecutionHost.ShouldSpillForEstimatedBytes(long estimatedBytes) => ShouldSpillForEstimatedBytes(estimatedBytes);
    SqlExecutionBudget IFamily2ExecutionHost.GetSpillBudget() => GetSpillBudget();
    void IFamily2ExecutionHost.Stand(ResultRow row) => Stand(row);
    SqlFailure IFamily2ExecutionHost.At(ExpressionFailure f) => At(f);
    bool IFamily2ExecutionHost.EvaluateProjected(int column, SqlPhase phase, out NativeVariant owned, out SqlFailure? failure) => EvaluateProjected(column, phase, out owned, out failure);
    bool IFamily2ExecutionHost.TryProjectSortedColumnValue(ResultColumn col, int column, in NativeVariant raw, bool valueIsExtendedDateTime, bool valueIsGuid, out NativeVariant owned) => TryProjectSortedColumnValue(col, column, raw, valueIsExtendedDateTime, valueIsGuid, out owned);
    void IFamily2ExecutionHost.SaveSortedColumnCache(int[] order, Dictionary<int, NativeVariant[]>? rawCache, Dictionary<int, NativeVariant[]>? projectedCache, Dictionary<int, bool[]>? projectedValid) => SaveSortedColumnCache(order, rawCache, projectedCache, projectedValid);
    void IFamily2ExecutionHost.ClearSortedColumnCache() => ClearSortedColumnCache();
    void IFamily2ExecutionHost.AddUndecidedRun(int start, int count, string reason) => _runs.Add((start, count, reason));
    void IFamily2ExecutionHost.ClearUndecidedRuns() => _runs.Clear();
    void IFamily2ExecutionHost.ClampUndecidedRuns(int limit)
    {
        for (int i = _runs.Count - 1; i >= 0; i--)
        {
            (int start, int runCount, string reason) = _runs[i];
            if (start >= limit)
            {
                _runs.RemoveAt(i);
            }
            else if (start + runCount > limit)
            {
                int clamped = limit - start;
                if (clamped <= 1)
                {
                    _runs.RemoveAt(i);
                }
                else
                {
                    _runs[i] = (start, clamped, reason);
                }
            }
        }
    }
    void IFamily2ExecutionHost.RemoveUndecidedRunsFrom(int start) => _runs.RemoveAll(r => r.Start >= start);
    void IFamily2ExecutionHost.RecordSpill(PlanOperatorKind opKind, long runPartitionCount, long peakOwnerBytes) =>
        RecordSpillDetails(opKind, tempWriteBytes: 0, tempReadBytes: 0, runPartitionCount, peakOwnerBytes);
    PlanExecutionTracker? IFamily2ExecutionHost.LivePlanTracker => _planTracker;
    int IFamily2ExecutionHost.ResolveOperatorId(PlanOperatorKind opKind) => ResolveOperatorId(opKind);
    List<RowId>? IFamily2ExecutionHost.ScanAll(int sourceSlot, out SqlFailure? failure) => ScanAll(sourceSlot, out failure);
    bool? IFamily2ExecutionHost.WhereCurrent(out SqlFailure? failure) => WhereCurrent(out failure);

    // IFamily3ExecutionHost bridge to live Family 3 join & derived-table execution operators (Wave R7)
    bool IFamily3ExecutionHost.ForInsertSelect => forInsertSelect;
    bool IFamily3ExecutionHost.SkipDeletedRows => skipDeletedRows;
    bool IFamily3ExecutionHost.TrackUnordered => trackUnordered;
    bool IFamily3ExecutionHost.QueryTextRoundTrip => queryTextRoundTrip;
    bool IFamily3ExecutionHost.ElideOrderBy => elideOrderBy;
    PhysicalPlan? IFamily3ExecutionHost.InstalledPhysicalPlan
    {
        get => _installedPhysicalPlan;
        set
        {
            _installedPhysicalPlan = value;
            if (_planTracker is null && value is not null)
            {
                _planTracker = value.Template.BeginExecution();
                _planTracker.MarkExecutionStarted(value.Root.OperatorId);
            }
        }
    }
    List<NativeVariant> IFamily3ExecutionHost.DerivedSlots => _derivedSlots;
    int IFamily3ExecutionHost.DerivedWidth { get => _derivedWidth; set => _derivedWidth = value; }
    bool IFamily3ExecutionHost.DerivedTableUnordered { get => _derivedTableUnordered; set => _derivedTableUnordered = value; }
    List<NativeVariant[]>?[]? IFamily3ExecutionHost.JoinedDerived => _joinedDerived;
    List<RowId?>?[]? IFamily3ExecutionHost.JoinedDerivedBaseRowIds => _joinedDerivedBaseRowIds;
    bool[]? IFamily3ExecutionHost.JoinedDerivedOrdered => _joinedDerivedOrdered;
    long[]? IFamily3ExecutionHost.JoinedDerivedRow => _joinedDerivedRow;
    List<NativeVariant> IFamily3ExecutionHost.ComplexSlots => _complexSlots;
    int IFamily3ExecutionHost.ComplexWidth => _complexWidth;
    NativeVariant[]? IFamily3ExecutionHost.ProbeComplex { get => _probeComplex; set => _probeComplex = value; }
    int IFamily3ExecutionHost.TwoTableOuterSlot { get => _twoTableOuterSlot; set => _twoTableOuterSlot = value; }
    bool IFamily3ExecutionHost.RecordedOrderedTwoTableInnerLongJoin { get => _recordedOrderedTwoTableInnerLongJoin; set => _recordedOrderedTwoTableInnerLongJoin = value; }
    bool IFamily3ExecutionHost.RecordedOrderedTwoTableInnerJoin { get => _recordedOrderedTwoTableInnerJoin; set => _recordedOrderedTwoTableInnerJoin = value; }
    bool IFamily3ExecutionHost.IsRecordedSelfTextLtJoin { get => _isRecordedSelfTextLtJoin; set => _isRecordedSelfTextLtJoin = value; }
    bool IFamily3ExecutionHost.HasWhereMatch { get => _hasWhereMatch; set => _hasWhereMatch = value; }
    void IFamily3ExecutionHost.StandOn(RowId?[] tuple) => StandOn(tuple);
    bool? IFamily3ExecutionHost.WhereRow(ResultRow row, out SqlFailure? failure) => Where(row, out failure);
    RowTest IFamily3ExecutionHost.TestSingleSlotWhere(int slot, RowId rowId) => TestSingleSlotWhere(slot, rowId);
    IReadOnlyList<NativeVariant?>? IFamily3ExecutionHost.CopyNullableParameters() => CopyNullableParameters();
    void IFamily3ExecutionHost.RecordJoinTelemetry(in JoinExecutionTelemetry telemetry) => RecordJoinTelemetry(in telemetry);

    // IFamily4ExecutionHost bridge to live Family 4 SetOp / SubqueryApplyOp / CrosstabOp (Wave R8)
    bool[]? IFamily4ExecutionHost.ObservableColumns => observableColumns;
    int? IFamily4ExecutionHost.DerivedRowLimit => derivedRowLimit;
    Dictionary<int, SqlFailure>? IFamily4ExecutionHost.UnionRowMoveFailures { get => _unionRowMoveFailures; set => _unionRowMoveFailures = value; }
    Dictionary<int, UnionRowFailureDetail>? IFamily4ExecutionHost.UnionRowFailureDetails { get => _unionRowFailureDetails; set => _unionRowFailureDetails = value; }
    Dictionary<(int Row, int Col), SqlFailure>? IFamily4ExecutionHost.UnionCellReadFailures { get => _unionCellReadFailures; set => _unionCellReadFailures = value; }
    IReadOnlyList<ResultColumn> IFamily4ExecutionHost.RuntimeColumns { get => _columns; set => _columns = value; }
    NativeVariant[]? IFamily4ExecutionHost.PivotCells { get => _pivotCells; set => _pivotCells = value; }
    int IFamily4ExecutionHost.RowHeadingCount { get => _rowHeadingCount; set => _rowHeadingCount = value; }
    int IFamily4ExecutionHost.PivotWidth { get => _pivotWidth; set => _pivotWidth = value; }
    NativeVariant[] IFamily4ExecutionHost.Constants { get => _constants; set => _constants = value; }
    bool[] IFamily4ExecutionHost.ConstantIsGuid { get => _constantIsGuid; set => _constantIsGuid = value; }
    int?[] IFamily4ExecutionHost.Types { get => _types; set => _types = value; }
    string?[] IFamily4ExecutionHost.TypeOpen { get => _open; set => _open = value; }
    SqlFailure?[] IFamily4ExecutionHost.Reads { get => _reads; set => _reads = value; }
    List<ResultRow>? IFamily4ExecutionHost.Qualifying(out SqlFailure? failure) => Qualifying(out failure);
    SubqueryExecutionCache IFamily4ExecutionHost.GetOrCreateSubqueryCache() =>
        _subqueryCache ??= SubqueryExecutionCache.Create(executionOptions, cancellationToken);
    void IFamily4ExecutionHost.RecordSpillDetails(PlanOperatorKind opKind, long tempWriteBytes, long tempReadBytes, long runPartitionCount, long peakOwnerBytes) =>
        RecordSpillDetails(opKind, tempWriteBytes, tempReadBytes, runPartitionCount, peakOwnerBytes);

    IRecordCursor? IExpressionRow.Source(int source) => _nullExtended[source] ? null : readers[source];

    private static long[] CreateNegOneArray(int length)
    {
        long[] arr = new long[length];
        Array.Fill(arr, -1L);
        return arr;
    }

    NativeVariant IExpressionRow.Slot(int slot)
    {
        if (slot >= BoundSelect.ParameterSlot0)
        {
            return parameters[slot - BoundSelect.ParameterSlot0];
        }
        if (slot >= BoundSelect.ComplexSlot0)
        {
            int complexIdx = slot - BoundSelect.ComplexSlot0;
            return _probeComplex is not null ? _probeComplex[complexIdx] : _complexSlots[(_derivedRow * _complexWidth) + complexIdx];
        }
        if (slot >= BoundSelect.DerivedSlot0)
        {
            if (_joinedDerived is not null)
            {
                (int srcIdx, int colIdx) = BoundSelect.DecodeDerivedSlot(slot);
                long rowIdx = _joinedDerivedRow![srcIdx];
                return rowIdx < 0 ? ScalarLiterals.Null : _joinedDerived[srcIdx]![checked((int)rowIdx)][colIdx];
            }
            return _derivedSlots[(_derivedRow * _derivedWidth) + (slot - BoundSelect.DerivedSlot0)];
        }
        return slot >= BoundSelect.OuterSlot0 ? outerValues[slot - BoundSelect.OuterSlot0] : _slots[(_group * _slotWidth) + slot];
    }

    private SelectProjectionCoercer.ColumnEvaluatorSet? _columnEvaluators;
    private ExpressionEvaluator? _whereEvaluator;
    private ExpressionEvaluator? _havingPreFilterEvaluator;

    private void ClearSubqueryCache()
    {
        _columnEvaluators?.Dispose();
        _columnEvaluators = null;
        _whereEvaluator?.Dispose();
        _whereEvaluator = null;
        _havingPreFilterEvaluator?.Dispose();
        _havingPreFilterEvaluator = null;
        _subqueryCache?.Dispose();
        _subqueryCache = null;
    }

    bool IExpressionRow.EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure)
    {
        BoundSubquery sub = plan.Subqueries[subqueryId];
        _subqueryCache ??= SubqueryExecutionCache.Create(executionOptions, cancellationToken);
        if (_planTracker is { } tracker)
        {
            int subOpId = ResolveOperatorId(PlanOperatorKind.Subquery);
            tracker.MarkOperatorExecuted(subOpId);
        }
        return SubqueryApplyOp.EvaluateSubquery(sub, this, parameters, database, leftOperand, out result, out failure, _subqueryCache);
    }

    bool IExpressionRow.EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
        DomainEvaluator.Evaluate(database, function, args, site, out result, out failure, plan.HostContext, plan.Ansi92Like);

    bool IExpressionRow.EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
        DomainEvaluator.Evaluate(database, function, args, site, out result, out isExtendedDateTime, out failure, plan.HostContext, plan.Ansi92Like);

    public void Release()
    {
        SelectCursor.ClearSlots(_slots);
        SelectCursor.ClearSlots(_derivedSlots);
        SelectCursor.ClearJoinedDerived(_joinedDerived);
        SelectCursor.ClearSlots(_complexSlots);
        for (int i = 0; i < _constants.Length; i++)
        {
            SelectValues.Clear(ref _constants[i]);
        }
        if (_subqueryCells is not null)
        {
            for (int i = 0; i < _subqueryCells.Length; i++)
            {
                SelectValues.Clear(ref _subqueryCells[i]);
            }
        }
        ClearSortedColumnCache();
        ClearSubqueryCache();
        if (_pivotCells is not null)
        {
            for (int i = 0; i < _pivotCells.Length; i++)
            {
                SelectValues.Clear(ref _pivotCells[i]);
            }
        }
        if (_unionRowFailureDetails is not null)
        {
            foreach (UnionRowFailureDetail detail in _unionRowFailureDetails.Values)
            {
                detail.Dispose();
            }
            _unionRowFailureDetails.Clear();
            _unionRowFailureDetails = null;
        }
    }

    private int ResolveOperatorId(PlanOperatorKind targetKind)
    {
        if (_installedPhysicalPlan is null)
        {
            return 1;
        }
        foreach (PhysicalPlanNode node in _installedPhysicalPlan.EnumerateNodes())
        {
            if (PhysicalPlanNode.MapPlanOperatorKind(node.Kind) == targetKind)
            {
                return node.OperatorId;
            }
        }
        return _installedPhysicalPlan.Root.OperatorId;
    }

    private void RecordSpillDetails(PlanOperatorKind opKind, long tempWriteBytes, long tempReadBytes, long runPartitionCount, long peakOwnerBytes)
    {
        if (_planTracker is null)
        {
            return;
        }
        int opId = ResolveOperatorId(opKind);
        if (_planTracker.TryGetCounters(opId, out PlanOperatorExecutionCounters? counters))
        {
            if (tempWriteBytes > 0)
            {
                counters!.AddTempWriteBytes(tempWriteBytes);
            }
            if (tempReadBytes > 0)
            {
                counters!.AddTempReadBytes(tempReadBytes);
            }
            if (runPartitionCount > 0)
            {
                counters!.AddRunPartitionCount(runPartitionCount);
            }
            if (peakOwnerBytes > 0)
            {
                counters!.RecordPeakOwnerBytes(peakOwnerBytes);
            }
        }
    }

    private void RecordJoinTelemetry(in JoinExecutionTelemetry telemetry)
    {
        _executedIndexedNestedLoopJoin |= telemetry.ExecutedIndexedNestedLoopJoin;
        _executedGraceHashJoin |= telemetry.ExecutedGraceHashJoin;
        _executedMergeJoin |= telemetry.ExecutedMergeJoin;
        _executedNestedLoopJoin |= telemetry.ExecutedNestedLoopJoin;
        _executedInljSeekCount += telemetry.InljSeekCount;

        if (_planTracker is null || _installedPhysicalPlan is null)
        {
            return;
        }

        _joinTelemetryRecordedOnTracker = true;

        if (telemetry.PerOperator is { Count: > 0 } perOps)
        {
            foreach (PhysicalPlanNode node in _installedPhysicalPlan.EnumerateNodes())
            {
                if (node.Kind is not (PhysicalOperatorKind.GraceHashJoin
                    or PhysicalOperatorKind.IndexedNestedLoopJoin
                    or PhysicalOperatorKind.MergeJoin
                    or PhysicalOperatorKind.NestedLoopJoin))
                {
                    continue;
                }

                int matchIdx = -1;
                for (int i = 0; i < perOps.Count; i++)
                {
                    if (perOps[i].OperatorId == node.OperatorId)
                    {
                        matchIdx = i;
                        break;
                    }
                }
                if (matchIdx < 0)
                {
                    continue;
                }

                PerOperatorJoinTelemetry opTel = perOps[matchIdx];
                if (opTel.ExecutedKind == node.Kind)
                {
                    _planTracker.MarkOperatorExecuted(node.OperatorId);
                    if (node.Kind == PhysicalOperatorKind.IndexedNestedLoopJoin
                        && opTel.SeekCount > 0
                        && _planTracker.TryGetCounters(node.OperatorId, out PlanOperatorExecutionCounters? inljC))
                    {
                        inljC!.AddComparisonHashProbes(opTel.SeekCount);
                    }
                }
                else
                {
                    (string newSeg, string execName) = opTel.ExecutedKind switch
                    {
                        PhysicalOperatorKind.IndexedNestedLoopJoin => ($"inlj:{node.OperatorId}", "IndexedNestedLoopJoinOp"),
                        PhysicalOperatorKind.GraceHashJoin => ($"grace-hj:{node.OperatorId}", "GraceHashJoinOperator"),
                        PhysicalOperatorKind.MergeJoin => ($"merge-join:{node.OperatorId}", "MergeJoinOp"),
                        _ => ($"join-fallback:{node.SourceName}", "NestedLoopJoinOp"),
                    };
                    _planTracker.RecordContinuation(
                        PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                        node.OperatorId,
                        oldSegmentId: node.SegmentId,
                        newSegmentId: newSeg,
                        cause: $"SelectCursor executed {execName} instead of planned {node.Kind}",
                        acceptedSemanticFrontier: 0,
                        retainedInputReceipt: $"kind={kind},opId={node.OperatorId},inljSeeks={opTel.SeekCount},spilled={opTel.Spilled}");
                }

                if (opTel.Spilled)
                {
                    RecordJoinSpillOnTracker(
                        node.OperatorId,
                        opTel.SpillTempWriteBytes,
                        opTel.SpillTempReadBytes,
                        opTel.SpillRunPartitionCount,
                        opTel.SpillPeakOwnerBytes);
                }
            }
            return;
        }

        int spillOpId = ResolveOperatorId(PlanOperatorKind.Join);
        bool attributedInljSeeks = false;

        foreach (PhysicalPlanNode node in _installedPhysicalPlan.EnumerateNodes())
        {
            switch (node.Kind)
            {
                case PhysicalOperatorKind.GraceHashJoin:
                    if (telemetry.ExecutedGraceHashJoin)
                    {
                        _planTracker.MarkOperatorExecuted(node.OperatorId);
                    }
                    else if (telemetry.ExecutedIndexedNestedLoopJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"inlj:{node.OperatorId}",
                            cause: "SelectCursor executed IndexedNestedLoopJoinOp instead of planned GraceHashJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},inljSeeks={_executedInljSeekCount},spilled={telemetry.Spilled}");
                    }
                    else if (telemetry.ExecutedMergeJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"merge-join:{node.OperatorId}",
                            cause: "SelectCursor executed MergeJoinOp instead of planned GraceHashJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},spilled={telemetry.Spilled}");
                    }
                    else
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"join-fallback:{node.SourceName}",
                            cause: "SelectCursor executed NestedLoopJoinOp instead of planned GraceHashJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},graceHash={_executedGraceHashJoin},spilled={telemetry.Spilled}");
                    }
                    break;

                case PhysicalOperatorKind.IndexedNestedLoopJoin:
                    if (telemetry.ExecutedIndexedNestedLoopJoin)
                    {
                        _planTracker.MarkOperatorExecuted(node.OperatorId);
                        if (!attributedInljSeeks && telemetry.InljSeekCount > 0 && _planTracker.TryGetCounters(node.OperatorId, out PlanOperatorExecutionCounters? inljC))
                        {
                            attributedInljSeeks = true;
                            inljC!.AddComparisonHashProbes(telemetry.InljSeekCount);
                        }
                    }
                    else if (telemetry.ExecutedGraceHashJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"grace-hj:{node.OperatorId}",
                            cause: "SelectCursor executed GraceHashJoinOperator instead of planned IndexedNestedLoopJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},graceHash={_executedGraceHashJoin},spilled={telemetry.Spilled}");
                    }
                    else if (telemetry.ExecutedMergeJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"merge-join:{node.OperatorId}",
                            cause: "SelectCursor executed MergeJoinOp instead of planned IndexedNestedLoopJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},merge={_executedMergeJoin}");
                    }
                    else
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"join-fallback:{node.SourceName}",
                            cause: "SelectCursor executed fallback join instead of planned IndexedNestedLoopJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},inlj={_executedIndexedNestedLoopJoin}");
                    }
                    break;

                case PhysicalOperatorKind.MergeJoin:
                    if (telemetry.ExecutedMergeJoin)
                    {
                        _planTracker.MarkOperatorExecuted(node.OperatorId);
                    }
                    else if (telemetry.ExecutedGraceHashJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"grace-hj:{node.OperatorId}",
                            cause: "SelectCursor executed GraceHashJoinOperator instead of planned MergeJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},graceHash={_executedGraceHashJoin},spilled={telemetry.Spilled}");
                    }
                    else if (telemetry.ExecutedIndexedNestedLoopJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"inlj:{node.OperatorId}",
                            cause: "SelectCursor executed IndexedNestedLoopJoinOp instead of planned MergeJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},inljSeeks={_executedInljSeekCount}");
                    }
                    else
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"join-fallback:{node.SourceName}",
                            cause: "SelectCursor executed fallback join instead of planned MergeJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},merge={_executedMergeJoin}");
                    }
                    break;

                case PhysicalOperatorKind.NestedLoopJoin:
                    if (telemetry.ExecutedNestedLoopJoin)
                    {
                        _planTracker.MarkOperatorExecuted(node.OperatorId);
                    }
                    else if (telemetry.ExecutedIndexedNestedLoopJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"inlj:{node.OperatorId}",
                            cause: "SelectCursor executed IndexedNestedLoopJoinOp instead of planned NestedLoopJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},inljSeeks={_executedInljSeekCount}");
                    }
                    else if (telemetry.ExecutedGraceHashJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"grace-hj:{node.OperatorId}",
                            cause: "SelectCursor executed GraceHashJoinOperator instead of planned NestedLoopJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},graceHash={_executedGraceHashJoin},spilled={telemetry.Spilled}");
                    }
                    else if (telemetry.ExecutedMergeJoin)
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"merge-join:{node.OperatorId}",
                            cause: "SelectCursor executed MergeJoinOp instead of planned NestedLoopJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},merge={_executedMergeJoin}");
                    }
                    else
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"join-fallback:{node.SourceName}",
                            cause: "SelectCursor executed fallback join instead of planned NestedLoopJoin",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},nlj={_executedNestedLoopJoin}");
                    }
                    break;
            }
        }

        if (telemetry.Spilled)
        {
            RecordJoinSpillOnTracker(
                spillOpId,
                telemetry.SpillTempWriteBytes,
                telemetry.SpillTempReadBytes,
                telemetry.SpillRunPartitionCount,
                telemetry.SpillPeakOwnerBytes);
        }
    }

    private void RecordJoinSpillOnTracker(
        int spillOpId,
        long tempWriteBytes,
        long tempReadBytes,
        long runPartitionCount,
        long peakOwnerBytes)
    {
        if (_planTracker is null)
        {
            return;
        }
        if (_planTracker.TryGetCounters(spillOpId, out PlanOperatorExecutionCounters? spillCounters))
        {
            if (tempWriteBytes > 0)
            {
                spillCounters!.AddTempWriteBytes(tempWriteBytes);
            }
            if (tempReadBytes > 0)
            {
                spillCounters!.AddTempReadBytes(tempReadBytes);
            }
            if (runPartitionCount > 0)
            {
                spillCounters!.AddRunPartitionCount(runPartitionCount);
            }
            if (peakOwnerBytes > 0)
            {
                spillCounters!.RecordPeakOwnerBytes(peakOwnerBytes);
            }
        }
        bool alreadyEmitted = _planTracker.HasContinuation(PlanContinuationEventKind.RunSpilled, spillOpId)
            || (executionOptions?.PlanTracker is not null
                && _planTracker.HasContinuation(PlanContinuationEventKind.RunSpilled, executionOptions.HashOperatorId));
        if (!alreadyEmitted)
        {
            _planTracker.RecordContinuation(
                PlanContinuationEventKind.RunSpilled,
                spillOpId,
                oldSegmentId: "resident",
                newSegmentId: "spilled-continuation",
                cause: "join operator exceeded ordinary memory budget and spilled to temporary storage",
                acceptedSemanticFrontier: 0,
                retainedInputReceipt: $"kind={kind},graceHash={_executedGraceHashJoin},writeBytes={tempWriteBytes},readBytes={tempReadBytes},runs={runPartitionCount}");
        }
    }

    private void FinalizeOpenPlanTelemetry()
    {
        if (_planTracker is null || _installedPhysicalPlan is null)
        {
            return;
        }
        bool matchedExecutedSeekNode = false;
        foreach (PhysicalPlanNode node in _installedPhysicalPlan.EnumerateNodes())
        {
            switch (node.Kind)
            {
                case PhysicalOperatorKind.IndexSeek:
                case PhysicalOperatorKind.MultiIndexSeek:
                    if (!matchedExecutedSeekNode
                        && !isSubquery
                        && _executedIndexSeek
                        && _executedIndexSeekTable is not null
                        && string.Equals(node.SourceName, _executedIndexSeekTable, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedExecutedSeekNode = true;
                        _planTracker.MarkOperatorExecuted(node.OperatorId);
                    }
                    else
                    {
                        // T-SQL-82 honesty: never claim ExecutedIndexSeek == true when this scan fell back to a table scan or full index scan!
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"table-scan:{node.SourceName}",
                            cause: "SelectCursor executed table scan or full index scan instead of planned index seek",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind},graceHash={_executedGraceHashJoin}");
                    }
                    break;

                case PhysicalOperatorKind.IndexOnlyExtrema:
                    if (_executedIndexOnlyExtrema)
                    {
                        _planTracker.MarkOperatorExecuted(node.OperatorId);
                    }
                    else
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"table-scan-aggregate:{node.SourceName}",
                            cause: "SelectCursor executed table scan aggregation instead of index-only extrema",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind}");
                    }
                    break;

                case PhysicalOperatorKind.CoveringIndexScan:
                    if (_executedCoveringIndexScan)
                    {
                        _planTracker.MarkOperatorExecuted(node.OperatorId);
                    }
                    else
                    {
                        _planTracker.RecordContinuation(
                            PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced,
                            node.OperatorId,
                            oldSegmentId: node.SegmentId,
                            newSegmentId: $"table-scan:{node.SourceName}",
                            cause: "SelectCursor reads base table rows instead of covering-only index scan",
                            acceptedSemanticFrontier: 0,
                            retainedInputReceipt: $"kind={kind}");
                    }
                    break;

                case PhysicalOperatorKind.GraceHashJoin:
                case PhysicalOperatorKind.IndexedNestedLoopJoin:
                case PhysicalOperatorKind.MergeJoin:
                case PhysicalOperatorKind.NestedLoopJoin:
                    if (!_joinTelemetryRecordedOnTracker)
                    {
                        // Streaming COUNT(*) or empty-join short-circuit that did not go through RecordJoinTelemetry:
                        _planTracker.MarkOperatorExecuted(node.OperatorId);
                    }
                    break;

                default:
                    _planTracker.MarkOperatorExecuted(node.OperatorId);
                    break;
            }
        }
    }

    private SqlFailure At(ExpressionFailure f)
    {
        if (_subqueryCache?.StructuredFailure is { } structured)
        {
            _subqueryCache.StructuredFailure = null;
            return structured;
        }
        return SqlFailure.Of(f, SqlPhase.Open, plan.Source, 0, plan.Source.Length);
    }

    private static NativeVariant Copy(in NativeVariant v) => SelectValues.Copy(v);

    private void ClearSortedColumnCache()
    {
        if (_sortedCachedColumns is not null)
        {
            foreach (NativeVariant[] vals in _sortedCachedColumns.Values)
            {
                for (int i = 0; i < vals.Length; i++)
                {
                    SelectValues.Clear(ref vals[i]);
                }
            }
            _sortedCachedColumns = null;
            _sortedCachedValid = null;
        }
    }

    private bool TryProjectSortedColumnValue(ResultColumn col, int column, in NativeVariant raw, bool valueIsExtendedDateTime, bool valueIsGuid, out NativeVariant owned)
    {
        owned = default;
        if (SelectProjectionCoercer.IsBarePrecision38DecimalRead(col, raw))
        {
            return false;
        }
        if (col.Origin == ColumnOrigin.Expression)
        {
            if (SelectProjectionCoercer.TryProjectValue(raw, _types[column], plan.Context, SqlPhase.Read, out NativeVariant projected, out SqlFailure? projFailure, valueIsExtendedDateTime, col.IsExtendedDateTimeIIf, allowDomainExtendedDateTimeText: true, valueIsGuid: valueIsGuid))
            {
                owned = projected;
                return true;
            }
            if (projFailure is not null)
            {
                return false;
            }
        }
        else if (col.Origin == ColumnOrigin.Parameter && SelectProjectionCoercer.TryProjectParameterValue(raw, _types[column], out NativeVariant paramProjected))
        {
            owned = paramProjected;
            return true;
        }
        owned = Copy(raw);
        return true;
    }

    private void SaveSortedColumnCache(
        int[] order,
        Dictionary<int, NativeVariant[]>? rawCache,
        Dictionary<int, NativeVariant[]>? projectedCache,
        Dictionary<int, bool[]>? projectedValid)
    {
        if (rawCache is not null)
        {
            foreach (NativeVariant[] vals in rawCache.Values)
            {
                for (int i = 0; i < vals.Length; i++)
                {
                    SelectValues.Clear(ref vals[i]);
                }
            }
        }
        ClearSortedColumnCache();
        if (projectedCache is null || projectedValid is null)
        {
            return;
        }
        _sortedCachedColumns = new Dictionary<int, NativeVariant[]>(projectedCache.Count);
        _sortedCachedValid = new Dictionary<int, bool[]>(projectedCache.Count);
        foreach ((int oc, NativeVariant[] srcVals) in projectedCache)
        {
            bool[] srcValid = projectedValid[oc];
            var orderedVals = new NativeVariant[order.Length];
            var orderedValid = new bool[order.Length];
            for (int i = 0; i < order.Length; i++)
            {
                int orig = order[i];
                if (srcValid[orig])
                {
                    orderedVals[i] = srcVals[orig];
                    srcVals[orig] = default;
                    orderedValid[i] = true;
                }
            }
            for (int i = 0; i < srcVals.Length; i++)
            {
                SelectValues.Clear(ref srcVals[i]);
            }
            _sortedCachedColumns[oc] = orderedVals;
            _sortedCachedValid[oc] = orderedValid;
        }
    }

    /// <summary>
    /// Evaluates a row-dependent column and applies the same static DAO Field.Type projection as <see cref="SelectCursor.Read(int, out NativeVariant, out SqlFailure?)"/>,
    /// returning an owned <see cref="NativeVariant"/> that the caller must release via <see cref="SelectValues.Clear"/>.
    /// </summary>
    private bool EvaluateProjected(int column, SqlPhase phase, out NativeVariant owned, out SqlFailure? failure)
    {
        owned = default;
        failure = null;
        ResultColumn col = plan.ColumnList[column];
        _columnEvaluators ??= new SelectProjectionCoercer.ColumnEvaluatorSet(plan.ColumnList);
        if (!_columnEvaluators.TryEvaluate(column, this, plan.Context, phase, plan.Source, out NativeVariant rawValue, out ColumnSemanticFlags rawFlags, out failure))
        {
            return false;
        }
        bool rawIsExtDt = (rawFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
        if (SelectProjectionCoercer.IsBarePrecision38DecimalRead(col, rawValue))
        {
            // Keep non-Null bare Precision-38 reads at NotModelled across DISTINCT/GROUP BY/subqueries/Ambiguous too.
            failure = SelectProjectionCoercer.CreateBarePrecision38DecimalFailure(col, phase);
            return false;
        }
        if (col.Origin == ColumnOrigin.Expression)
        {
            if (SelectProjectionCoercer.TryProjectValue(rawValue, _types[column], plan.Context, phase, out NativeVariant projected, out failure, rawIsExtDt, col.IsExtendedDateTimeIIf))
            {
                owned = projected;
                return true;
            }
            if (failure is not null)
            {
                return false;
            }
        }
        else if (col.Origin == ColumnOrigin.Parameter && SelectProjectionCoercer.TryProjectParameterValue(rawValue, _types[column], out NativeVariant paramProjected))
        {
            owned = paramProjected;
            return true;
        }
        owned = Copy(rawValue);
        return true;
    }

    public Prepared? Run(out SqlFailure? failure)
    {
        try
        {
            return RunCore(out failure);
        }
        finally
        {
            ClearSubqueryCache();
        }
    }

    private Prepared? RunCore(out SqlFailure? failure)
    {
        if (kind != ResultKind.Snapshot
            && plan.Subqueries.Any(static s => s.Kind == SubqueryKind.Exists && s.OuterBindings.Count > 0 && s.Plan.Top is not null))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.CorrelatedExistsTop", $"correlated EXISTS with TOP on cursor kind {kind} (only Snapshot is recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
            return null;
        }
        if (plan.Predicate == SelectPredicate.DistinctRow && !HashDistinctOp.IsDistinctRowSupported(plan, out _distinctRowSource))
        {
            // qualified.md R-SQL-3 SQL-DR-01..05: single-table, single saved/derived query (ungrouped or grouped,
            // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table 64115f5026.a1 calls 25, 29), and
            // ungrouped base-table joins with 0, 1, or all contributing base sources are modelled (r-sql-2-3/dr-*);
            // grouped base-table or joined DISTINCTROW, joined derived tables, and multi-source proper subsets stay
            // refused at cursor open.
            failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.DistinctRow", "DISTINCTROW over grouped base-table or joined queries, joined derived tables, or multi-source proper subsets (R-SQL-3 SQL-DR)");
            return null;
        }
        int n = plan.ColumnList.Count;
        _constants = new NativeVariant[n];
        _constantIsGuid = new bool[n];
        _types = new int?[n];
        _open = new string?[n];
        _reads = new SqlFailure?[n];
        bool hasSubquery = plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null;
        for (int i = 0; i < n; i++)
        {
            ResultColumn c = plan.ColumnList[i];
            _types[i] = c.FieldType;
            _open[i] = c.TypeOpen;
            // r-expr-1/b-numeric-text-compare (pn = pt fails 3464 at open), r-expr-1/b-fixed-point-fidelity (pc +
            // CCur(0.0001) overflows at open): a column over parameters and no field is computed once at open. In a
            // plain SELECT over base tables the only slots are the parameters.
            if (c.ConditionalPlan is not null)
            {
                continue;
            }
            bool parametersOnly = !c.Program.IsConstant
                && c.Program.Fields.Count == 0
                && !c.Program.UsesSubqueries
                && outerValues.Length == 0
                && !plan.Grouped
                && !plan.IsUnion
                && !hasSubquery
                && !c.Program.UsesSlotInRange(0, BoundSelect.ParameterSlot0);
            if (!c.Program.IsConstant && !parametersOnly)
            {
                continue;
            }
            using ExpressionEvaluator constEval = c.Program.CreateEvaluator();
            if (!constEval.Evaluate(this))
            {
                ExpressionFailure f = constEval.LastFailure!;
                if (f.IsNotModelled)
                {
                    failure = At(f);
                    return null;
                }
                if (!c.FoldsAtOpen && !parametersOnly)
                {
                    // EXPR-STAGE: operators over literals alone are evaluated at the read (1/0, 1\0, 0/0, 'q'+7), so
                    // the failure is the read's; the read evaluates the column again.
                    continue;
                }
                if (Fold(c, constEval, out _reads[i]) is { } folded)
                {
                    failure = folded;
                    return null;
                }
                if (_reads[i] is not null)
                {
                    continue;
                }
            }
            if (c.Origin == ColumnOrigin.Expression && !(plan.SuppressUnboundExpressionProjection && c.TypeRule != ColumnTypeRule.Bound))
            {
                if (SelectProjectionCoercer.TryProjectValue(constEval.Value, _types[i], plan.Context, SqlPhase.Read, out NativeVariant projected, out SqlFailure? projFailure, constEval.ValueIsExtendedDateTime, allowDomainExtendedDateTimeText: c.IsDomainFunctionCall && plan.Predicate != SelectPredicate.Distinct && !plan.IsUnion))
                {
                    _constants[i] = projected;
                }
                else if (projFailure is not null)
                {
                    _reads[i] = projFailure;
                    continue;
                }
                else
                {
                    _constants[i] = Copy(constEval.Value);
                    _constantIsGuid[i] = constEval.ValueIsGuid;
                }
            }
            else if (c.Origin == ColumnOrigin.Parameter && SelectProjectionCoercer.TryProjectParameterValue(constEval.Value, _types[i], out NativeVariant paramProjected))
            {
                _constants[i] = paramProjected;
            }
            else
            {
                _constants[i] = Copy(constEval.Value);
                _constantIsGuid[i] = constEval.ValueIsGuid;
            }
            if (c.TypeRule == ColumnTypeRule.NullAtOpen && (_constants[i].Vt == (ushort)VarType.Null || c.NonNullType is not null))
            {
                // qualified.md "the DAO Field.Type of a projected column": a Null-literal operator whose value is Null is
                // 9; otherwise its operator's type where recorded (1 <> Null and False And Null are 3, 7 & Null is 10).
                _types[i] = _constants[i].Vt == (ushort)VarType.Null ? 9 : c.NonNullType;
                _open[i] = null;
            }
            else if (c.TypeRule == ColumnTypeRule.DoubleAtOpen && _constants[i].Vt == (ushort)VarType.R8)
            {
                // evidence/r-expr-1/c-date-payloads (bd3dea3b00.a1 #180[0].1[2].1): [ua] - [ub] evaluated to VT_R8 is 7 (Double).
                _types[i] = 7;
                _open[i] = null;
            }
            else if (c.Origin == ColumnOrigin.Parameter
                && _types[i] is null
                && c.Program.BareSlot is int paramSlot
                && paramSlot >= BoundSelect.ParameterSlot0
                && !plan.Parameters[paramSlot - BoundSelect.ParameterSlot0].Declared)
            {
                // evidence/r-expr-1/a-parameter-inputs (d375f6c653.a1 #160..#256): an undeclared bare parameter
                // projected at open has Field.Type = 0 when Null (VT_NULL / VT_EMPTY / Missing / "") and 10 when VT_BSTR.
                // Declared Value parameters keep FieldType = null / NotModelled.ParameterFieldType.
                if (_constants[i].Vt == (ushort)VarType.Null)
                {
                    _types[i] = 0;
                    _open[i] = null;
                }
                else if (_constants[i].Vt == (ushort)VarType.Bstr)
                {
                    _types[i] = 10;
                    _open[i] = null;
                }
            }
        }
        if (plan.ShadowedAlias is { } shadowedAlias)
        {
            failure = SqlFailure.Open(SqlPhase.Bind, "NotModelled.AliasShadowsColumn", $"alias '{shadowedAlias}' is also a field name and is referenced in the statement");
            return null;
        }
        failure = null;
        bool hasSelectSubquery = false;
        for (int i = 0; i < n; i++)
        {
            if (plan.ColumnList[i].Program.UsesSubqueries && _constants[i].Vt == (ushort)VarType.Empty)
            {
                hasSelectSubquery = true;
                break;
            }
        }
        bool hasOrder = !elideOrderBy && plan.Order.Count > 0;
        bool streams = !forceEmptyRows
            && !plan.IsUnion
            && !hasSubquery
            && plan.Sources.Count > 0
            && plan.Subqueries.Count == 0
            && !hasSelectSubquery
            && plan.Tree is null
            && !plan.Grouped
            && !hasOrder
            && plan.Predicate != SelectPredicate.Distinct
            && plan.Top is null
            && plan.ComplexExpansionList.Count == 0;
        List<ResultRow>? rows = null;
        IndexNavigator? streamIndex = null;
        RowId[]? streamCandidates = null;
        IPhysicalOperator? streamOperator = null;
        PhysicalExecutionContext? streamOperatorContext = null;
        bool streamMaterializesValues = false;
        Ambiguity? ambiguity = null;

        // Wave R5 Route 1B: Live zero-OpenRows CoveringIndexScanOp (+ ProjectOp) for eligible single-table Snapshot/ForwardOnly queries!
        bool handledByLiveCovering = false;
        if (useLiveCoveringScan && _installedPhysicalPlan is not null)
        {
            if (TryOpenLiveFamily1Operator(
                _installedPhysicalPlan,
                includeProjectOp: true,
                out IPhysicalOperator? covOp,
                out PhysicalExecutionContext? covCtx,
                out Family1PipelineInfo covInfo,
                out failure))
            {
                streamOperator = covOp;
                streamOperatorContext = covCtx;
                streamMaterializesValues = covInfo.MaterializesOutputRows;
                _executedCoveringIndexScan = covInfo.UsesCoveringIndexScan;
                _executedFamily1Pipeline = true;
                _rootReportedByLiveOperator = true;
                if (covInfo.UsesIndexSeek)
                {
                    _executedIndexSeek = true;
                    _executedIndexSeekTable = covInfo.SourceTableName;
                }
                handledByLiveCovering = true;
            }
            else if (failure is not null)
            {
                return null;
            }
            else
            {
                // Fallback: lazily open base RowReader if covering scan couldn't bind at Open.
                if (!EnsureBaseReaderOpen(0, out failure))
                {
                    return null;
                }
            }
        }

        if (handledByLiveCovering)
        {
            // Incremental OperatorRowSource pulls scalar PullNext into OccurrenceStore;
            // CompleteAtOpen (e.g. Snapshot with ORDER BY) will drain via _store.ProduceAll().
        }
        else if (!streams)
        {
            rows = forceEmptyRows
                ? []
                : plan.IsUnion
                    ? SetOp.ExecuteForCursor(this, out failure)
                    : plan.IsCrosstab
                        ? CrosstabOp.ExecuteForCursor(this, out failure)
                        : Materialize(out failure);
            if (rows is null)
            {
                return null;
            }
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i] = rows[i] with { Index = i };
            }
            if (_sortedCachedColumns is not null)
            {
                if (rows.Count > 0)
                {
                    _subqueryCells ??= new NativeVariant[rows.Count * n];
                    _cachedValid ??= new bool[rows.Count * n];
                    foreach ((int oc, NativeVariant[] vals) in _sortedCachedColumns)
                    {
                        bool[] validArr = _sortedCachedValid![oc];
                        int take = Math.Min(rows.Count, vals.Length);
                        for (int r = 0; r < take; r++)
                        {
                            if (validArr[r])
                            {
                                int cellIdx = (r * n) + oc;
                                _subqueryCells[cellIdx] = vals[r];
                                vals[r] = default;
                                _cachedValid[cellIdx] = true;
                            }
                        }
                        for (int r = take; r < vals.Length; r++)
                        {
                            SelectValues.Clear(ref vals[r]);
                        }
                    }
                }
                else
                {
                    ClearSortedColumnCache();
                }
                _sortedCachedColumns = null;
                _sortedCachedValid = null;
            }
            // r-q53-conv-abspos-subq-loc/subq-scalar-corr-dao-*, r-sql-1/sub-scalar:
            // evaluate SELECT-list subqueries at Open so multi-row scalar 3354 fails OpenRecordset.
            if (hasSelectSubquery && rows.Count > 0)
            {
                _subqueryCells ??= new NativeVariant[rows.Count * n];
                _cachedValid ??= new bool[rows.Count * n];
                for (int r = 0; r < rows.Count; r++)
                {
                    Stand(rows[r]);
                    for (int c = 0; c < n; c++)
                    {
                        if (!plan.ColumnList[c].Program.UsesSubqueries || _constants[c].Vt != (ushort)VarType.Empty)
                        {
                            continue;
                        }
                        int cellIdx = (r * n) + c;
                        if (_cachedValid[cellIdx])
                        {
                            continue;
                        }
                        if (!EvaluateProjected(c, SqlPhase.Open, out NativeVariant cell, out failure))
                        {
                            return null;
                        }
                        _subqueryCells[cellIdx] = cell;
                        _cachedValid[cellIdx] = true;
                    }
                }
            }
            // Book v1.3 RC-66 (SemanticContract): top-level cursors never refuse NotModelled.RowOrder, so only
            // compute Ambiguous when an internal derived-table or UNION-arm caller explicitly tracks `unordered`
            // (avoids eager O(R*C) Open-time evaluation and double volatile/UDF calls on top-level queries).
            if (trackUnordered)
            {
                ambiguity = Ambiguous(rows, out failure);
                if (failure is not null)
                {
                    return null;
                }
            }
        }
        else if (kind == ResultKind.Dynaset)
        {
            if (!SelectSingleDynaset(out streamIndex, out streamCandidates, out rows, out failure))
            {
                return null;
            }
        }
        else if (kind is ResultKind.Snapshot or ResultKind.ForwardOnly && !derived)
        {
            bool handledByFloatOrLegacySeek = false;
            if (plan.Where is not null && TryFloatIndexRangeRows(out List<ResultRow>? floatRows, out failure))
            {
                _executedIndexSeek = true;
                _executedIndexSeekTable = plan.Sources[0].TableName;
                if (floatRows is not null && !hasOrder)
                {
                    floatRows.Sort(static (a, b) => a.Root.Page != b.Root.Page ? a.Root.Page.CompareTo(b.Root.Page) : a.Root.Row.CompareTo(b.Root.Row));
                    for (int i = 0; i < floatRows.Count; i++)
                    {
                        floatRows[i] = floatRows[i] with { Index = i };
                    }
                }
                rows = floatRows;
                handledByFloatOrLegacySeek = true;
            }
            else if (failure is not null)
            {
                return null;
            }

            // Wave R5 Route 1C: Live Family 1 IPhysicalOperator pipeline (IndexSeekOp / MultiIndexSeekOp / TableScanOp + FilterOp)!
            // Keep lazy per-column projection on Read() to preserve ACE EXPR-STAGE error timing.
            if (!handledByFloatOrLegacySeek
                && _installedPhysicalPlan is not null
                && CanRunLiveStreamingFamily1(_installedPhysicalPlan.Root, allowTableScan: false)
                && TryOpenLiveFamily1Operator(
                    _installedPhysicalPlan,
                    includeProjectOp: false,
                    out IPhysicalOperator? f1Op,
                    out PhysicalExecutionContext? f1Ctx,
                    out Family1PipelineInfo f1Info,
                    out failure))
            {
                streamOperator = f1Op;
                streamOperatorContext = f1Ctx;
                streamMaterializesValues = false;
                _executedFamily1Pipeline = true;
                if (f1Info.UsesIndexSeek)
                {
                    _executedIndexSeek = true;
                    _executedIndexSeekTable = f1Info.SourceTableName;
                }
            }
            else if (failure is not null)
            {
                return null;
            }
            else if (!handledByFloatOrLegacySeek)
            {
                if (plan.Where is not null)
                {
                    if (CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: false, out streamCandidates, out _, out failure))
                    {
                        if (failure is not null)
                        {
                            return null;
                        }
                    }
                    else if (failure is not null)
                    {
                        return null;
                    }
                    else if (MultiIndexSeekOp.TryCollectMultiSeekCandidates(plan, database, parameters, out streamCandidates, out failure))
                    {
                        if (failure is not null)
                        {
                            return null;
                        }
                    }
                    else if (failure is not null)
                    {
                        return null;
                    }
                }

                // If no index seek matched, run live TableScanOp (+ FilterOp) via IPhysicalOperator!
                if (streamCandidates is null
                    && _installedPhysicalPlan is not null
                    && CanRunLiveStreamingFamily1(_installedPhysicalPlan.Root, allowTableScan: true)
                    && TryOpenLiveFamily1Operator(
                        _installedPhysicalPlan,
                        includeProjectOp: false,
                        out IPhysicalOperator? scanOp,
                        out PhysicalExecutionContext? scanCtx,
                        out _,
                        out failure))
                {
                    streamOperator = scanOp;
                    streamOperatorContext = scanCtx;
                    streamMaterializesValues = false;
                    _executedFamily1Pipeline = true;
                }
                else if (failure is not null)
                {
                    return null;
                }
            }
        }
        // Gate 4 B-2: ONLY streamCandidates (CompositeIndexSeek / MultiIndexSeekOp) is an actual index seek;
        // streamIndex alone is a full B-tree index scan and must NEVER be reported as ExecutedIndexSeek!
        if (streamCandidates is not null && plan.Sources.Count == 1 && plan.Sources[0].Subquery is null)
        {
            _executedIndexSeek = true;
            _executedIndexSeekTable = plan.Sources[0].TableName;
        }
        ClearSubqueryCache();
        FinalizeOpenPlanTelemetry();

        bool singleDynasetUsesIndex = kind == ResultKind.Dynaset && (streamIndex is not null || streamCandidates is not null);
        int initialCandidateCount = kind == ResultKind.Dynaset
            && !derived
            && plan.Where is not null
            && plan.Order.Count == 0
            && !plan.IsUnion
            && !plan.IsCrosstab
            && !plan.Grouped
            && plan.Top is null
            && plan.Tree is null
            && !hasSubquery
            && plan.Sources.Count == 1
            && plan.Predicate is SelectPredicate.All or SelectPredicate.DistinctRow
            && streamCandidates is { Length: > 0 }
            && SelectPopulationClassifier.HasUncoveredWhereConjunct(plan)
            ? streamCandidates.Length
            : 0;
        (PopulationMode popMode, string? popOpenName, string? popOpenDetail) = SelectPopulationClassifier.ClassifyPopulation(plan, kind, hasSubquery, singleDynasetUsesIndex);
        return new Prepared
        {
            Database = database,
            Columns = _columns,
            PivotCells = _pivotCells,
            RowHeadingCount = _rowHeadingCount,
            PivotWidth = _pivotWidth,
            Constants = _constants,
            ConstantIsGuid = _constantIsGuid,
            Types = _types,
            TypeOpen = _open,
            ReadFailures = _reads,
            Rows = rows,
            Slots = _slots,
            SlotWidth = _slotWidth,
            DerivedSlots = _derivedSlots,
            DerivedWidth = _derivedWidth,
            JoinedDerived = _joinedDerived,
            JoinedDerivedBaseRowIds = _joinedDerivedBaseRowIds,
            ComplexSlots = _complexSlots,
            ComplexWidth = _complexWidth,
            Tuples = _tuples,
            Parameters = parameters,
            OuterValues = outerValues,
            SubqueryCells = _subqueryCells,
            CachedValid = _cachedValid,
            IsSubquery = isSubquery,
            JoinOrderIdentified = _joinOrderIdentified,
            TwoTableOuterSlot = _twoTableOuterSlot,
            TopExpandedTies = _topExpandedTies,
            Ambiguity = ambiguity,
            PopulationMode = popMode,
            InitialCandidateCount = initialCandidateCount,
            PopulationOpenName = popOpenName,
            PopulationOpenDetail = popOpenDetail,
            StreamOperator = streamOperator,
            StreamOperatorContext = streamOperatorContext,
            StreamMaterializesValues = streamMaterializesValues,
            RootReportedByLiveOperator = _rootReportedByLiveOperator,
            InstalledPhysicalPlan = _installedPhysicalPlan,
            LivePlanTracker = _planTracker,
            StreamIndex = streamIndex,
            StreamCandidates = streamCandidates,
            UnionRowMoveFailures = _unionRowMoveFailures,
            UnionRowFailureDetails = _unionRowFailureDetails,
            UnionCellReadFailures = _unionCellReadFailures,
            ExecutionOptions = executionOptions,
            ExecutedCoveringIndexScan = _executedCoveringIndexScan,
            ExecutedFamily1Pipeline = _executedFamily1Pipeline,
            ExecutedGraceHashJoin = _executedGraceHashJoin,
            ExecutedIndexedNestedLoopJoin = _executedIndexedNestedLoopJoin,
            ExecutedMergeJoin = _executedMergeJoin,
            ExecutedNestedLoopJoin = _executedNestedLoopJoin,
            ExecutedInljSeekCount = _executedInljSeekCount,
        };
    }

    private bool EnsureBaseReaderOpen(int sourceIndex, out SqlFailure? failure)
    {
        failure = null;
        if (readers[sourceIndex] is not null)
        {
            return true;
        }
        RowReader? opened = database.OpenRows(plan.Sources[sourceIndex].Table, out string? storage);
        if (opened is null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage ?? "the table cannot be read");
            return false;
        }
        opened.QueryTextRoundTrip = queryTextRoundTrip;
        readers[sourceIndex] = opened;
        return true;
    }

    private bool CanRunLiveStreamingFamily1(PhysicalPlanNode root, bool allowTableScan)
    {
        if (plan.HavingPreFilter is not null || !PhysicalPlanBuilder.IsFamily1PlanTree(root))
        {
            return false;
        }
        PhysicalPlanNode? leaf = SelectOpenValidator.FindLeafNode(root);
        if (leaf is null)
        {
            return false;
        }
        if (leaf.Kind is PhysicalOperatorKind.CoveringIndexScan or PhysicalOperatorKind.IndexOnlyExtrema)
        {
            return false;
        }
        TableDefinition table = plan.Sources[0].Table;
        if (leaf.Kind == PhysicalOperatorKind.IndexSeek)
        {
            if (leaf.PhysicalIndexNumber is not int idxNum
                || idxNum < 0
                || idxNum >= table.PhysicalIndexes.Count
                || leaf.SeekBounds.IsDefaultOrEmpty)
            {
                return false;
            }
            PhysicalIndex pi = table.PhysicalIndexes[idxNum];
            var probeCtx = new PhysicalExecutionContext(
                database,
                plan,
                kind,
                parameters,
                executionOptions,
                cancellationToken: cancellationToken)
            {
                QueryTextRoundTrip = queryTextRoundTrip,
                SkipDeletedRows = skipDeletedRows,
                IsSubquery = isSubquery,
                OuterValues = outerValues,
            };
            SargableBoundResolver.ResolvedSeekRange resolved = SargableBoundResolver.TryResolveRange(table, pi, leaf.SeekBounds, probeCtx);
            if (!resolved.Resolved)
            {
                return false;
            }
            // Never short-circuit an AlwaysEmpty bound if WHERE contains a non-PureTotal conjunct (r-par-1)!
            if (resolved.AlwaysEmpty && leaf.Contract.Effect != EffectClass.PureTotal)
            {
                return false;
            }
            return true;
        }
        if (leaf.Kind == PhysicalOperatorKind.MultiIndexSeek)
        {
            if (leaf.PhysicalIndexNumber is not int idxNum
                || idxNum < 0
                || idxNum >= table.PhysicalIndexes.Count
                || leaf.SeekBounds.IsDefaultOrEmpty)
            {
                return false;
            }
            PhysicalIndex pi = table.PhysicalIndexes[idxNum];
            var probeCtx = new PhysicalExecutionContext(
                database,
                plan,
                kind,
                parameters,
                executionOptions,
                cancellationToken: cancellationToken)
            {
                QueryTextRoundTrip = queryTextRoundTrip,
                SkipDeletedRows = skipDeletedRows,
                IsSubquery = isSubquery,
                OuterValues = outerValues,
            };
            return SargableBoundResolver.TryResolveMultiSeekKeys(table, pi, leaf.SeekBounds, probeCtx, out _);
        }
        if (leaf.Kind == PhysicalOperatorKind.TableScan)
        {
            return allowTableScan;
        }
        return false;
    }

    private bool TryOpenLiveFamily1Operator(
        PhysicalPlan physicalPlan,
        bool includeProjectOp,
        out IPhysicalOperator? op,
        out PhysicalExecutionContext? ctx,
        out Family1PipelineInfo info,
        out SqlFailure? failure)
    {
        op = null;
        ctx = null;
        info = default;
        failure = null;

        RowReader? shared = readers.Length > 0 ? readers[0] : null;
        if (!PhysicalPlanBuilder.TryBuildFamily1(
            physicalPlan.Root,
            plan,
            database,
            out IPhysicalOperator? built,
            out info,
            sharedReader: shared,
            effectiveFieldTypes: _types,
            includeProjectOp: includeProjectOp)
            || built is null)
        {
            return false;
        }

        ctx = new PhysicalExecutionContext(
            database,
            plan,
            kind,
            parameters,
            executionOptions,
            tracker: _planTracker,
            cancellationToken: cancellationToken)
        {
            QueryTextRoundTrip = queryTextRoundTrip,
            SkipDeletedRows = skipDeletedRows,
            IsSubquery = isSubquery,
            OuterValues = outerValues,
        };

        if (!built.Open(ctx, out failure))
        {
            built.Dispose();
            ctx = null;
            // When an index is unavailable (OpenIndex returned null without a storage failure) or a covering scan
            // cannot enforce all seek bounds cleanly (Gate 4 B-1), allow clean fallback to base-table scan + FilterOp
            // so honest QualifiedPhysicalSegmentReplaced is recorded (T-SQL-82) and unfiltered rows are never returned!
            if (failure is { IsNotModelled: true, Message: { } msg }
                && (msg.Contains("unavailable", StringComparison.Ordinal)
                    || msg.Contains("CoveringIndexIneligible", StringComparison.Ordinal)
                    || msg.Contains("seek bounds could not be fully enforced", StringComparison.Ordinal)))
            {
                failure = null;
            }
            return false;
        }

        op = built;
        return true;
    }

    /// <summary>
    /// Single-table unordered dynaset order (qualified.md R-CURSOR-1 CUR-POP, R-SQL-1 SQL-J, PAR-ORDER;
    /// evidence/r-q14-dynaset-order/*; Book v1.3 RC-66 SemanticContract):
    /// - No WHERE: non-IgnoreNulls PK, else unique index (unless a non-unique index has more distinct keys),
    ///   else non-IgnoreNulls single-column index with most true distinct keys (ties by last name, OrdinalIgnoreCase);
    ///   IgnoreNulls/unavailable/compound-only/unindexed tables fall back deterministically to storage (Page, Row) order.
    /// - WHERE = single range on one bare column with a recorded ascending non-IgnoreNulls index: that index's order.
    /// - Any other WHERE (including previously refused compound/IgnoreNulls/parameter/LIKE/OR shapes): deterministic
    ///   storage (Page, Row) order (narrowed via B-tree where eligible) without refusing NotModelled.DynasetOrder.
    /// </summary>
    private bool SelectSingleDynaset(out IndexNavigator? streamIndex, out RowId[]? streamCandidates, out List<ResultRow>? probedRows, out SqlFailure? failure)
    {
        streamIndex = null;
        streamCandidates = null;
        probedRows = null;
        failure = null;
        TableDefinition table = plan.Sources[0].Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        // r-cursor-1b/filter-expression-forms (#24 S Like 'a*', #33 D > #1/1/2020#):
        // a derived Filter dynaset preserves its base cursor's index/PK order rather than switching to a range index on the filtered column.
        SingleTableWhereOrder whereOrder = derived
            ? new SingleTableWhereOrder(SingleTableWhereKind.None, null)
            : plan.SingleWhereOrder ?? new SingleTableWhereOrder(SingleTableWhereKind.None, null);

        switch (whereOrder.Kind)
        {
            case SingleTableWhereKind.None:
                {
                    if (table.PhysicalIndexes.Count == 0 || table.LogicalIndexes.Count == 0)
                    {
                        return true;
                    }
                    if (!ProbeAtMostOneRow(applyWhere: false, out bool hasAtLeastTwo, out List<ResultRow>? small, out failure))
                    {
                        return false;
                    }
                    if (!hasAtLeastTwo)
                    {
                        probedRows = small;
                        return true;
                    }
                    // Primary key wins unconditionally over any other index (XC3).
                    LogicalIndex? pkLogical = null;
                    foreach (LogicalIndex li in table.LogicalIndexes)
                    {
                        if (li.IndexType == idxRules.PrimaryKeyType && li.PhysicalNumber >= 0 && li.PhysicalNumber < table.PhysicalIndexes.Count)
                        {
                            pkLogical = li;
                            break;
                        }
                    }
                    if (pkLogical is not null)
                    {
                        PhysicalIndex pkPhys = table.PhysicalIndexes[pkLogical.PhysicalNumber];
                        // Book v1.3 RC-66 (SemanticContract): never walk an IgnoreNulls index (omits NULL-key rows);
                        // fall back deterministically to storage (Page, Row) order.
                        if (pkPhys.IgnoreNulls(idxRules))
                        {
                            return true;
                        }
                        return TryOpenDynasetIndex(table, pkPhys, out streamIndex, out failure);
                    }
                    var candidates = new List<(LogicalIndex Logical, PhysicalIndex Physical)>();
                    foreach (LogicalIndex li in table.LogicalIndexes)
                    {
                        if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
                        {
                            continue;
                        }
                        PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
                        // Book v1.3 RC-66 (SemanticContract): skip IgnoreNulls indexes (omits NULL-key rows)
                        // and unrecorded compound indexes; fall back deterministically to storage (Page, Row)
                        // order if no eligible single-column index remains.
                        if (pi.Columns.Count > 1 || pi.IgnoreNulls(idxRules))
                        {
                            continue;
                        }
                        candidates.Add((li, pi));
                    }
                    if (candidates.Count == 0)
                    {
                        return true;
                    }
                    if (candidates.Count == 1)
                    {
                        return TryOpenDynasetIndex(table, candidates[0].Physical, out streamIndex, out failure);
                    }
                    var usable = new List<(LogicalIndex Logical, PhysicalIndex Physical)>(candidates.Count);
                    var navByPhys = new Dictionary<int, IndexNavigator>();
                    var trueDistinctByPhys = new Dictionary<int, long>();
                    foreach ((LogicalIndex li, PhysicalIndex pi) in candidates)
                    {
                        if (!navByPhys.TryGetValue(pi.Number, out IndexNavigator? nav))
                        {
                            if (!TryOpenDynasetIndex(table, pi, out nav, out failure))
                            {
                                return false;
                            }
                            if (nav is null)
                            {
                                continue;
                            }
                            if (!CountDistinctKeys(nav, out long trueDistinct, out failure))
                            {
                                return false;
                            }
                            navByPhys[pi.Number] = nav;
                            trueDistinctByPhys[pi.Number] = trueDistinct;
                        }
                        usable.Add((li, pi));
                    }
                    candidates = usable;
                    if (candidates.Count == 0)
                    {
                        return true;
                    }
                    if (candidates.Count == 1)
                    {
                        streamIndex = navByPhys[candidates[0].Physical.Number];
                        return true;
                    }
                    var unique = candidates.Where(c => c.Physical.Unique(idxRules)).ToList();
                    if (unique.Count > 0 && unique.Count < candidates.Count)
                    {
                        long bestUniqueTrue = unique.Max(c => trueDistinctByPhys[c.Physical.Number]);
                        long bestUniqueCounter = unique.Max(c => c.Physical.UniqueEntryCount);
                        bool nonUniqueHasHigherDistinct = candidates.Any(c =>
                            !c.Physical.Unique(idxRules)
                            && (trueDistinctByPhys[c.Physical.Number] > bestUniqueTrue || c.Physical.UniqueEntryCount > bestUniqueCounter));
                        if (!nonUniqueHasHigherDistinct)
                        {
                            // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1 calls 274..275 ACCDB, 692..693 MDB):
                            // a single unique index (UX) wins over an equally distinct non-unique index (IX) even when rows were inserted after CREATE INDEX.
                            candidates = unique;
                        }
                    }
                    if (candidates.Count == 1)
                    {
                        streamIndex = navByPhys[candidates[0].Physical.Number];
                        return true;
                    }
                    (LogicalIndex Logical, PhysicalIndex Physical) byTrue = PickBestIndex(candidates, c => trueDistinctByPhys[c.Physical.Number], database.Context.DatabaseOrder, out _);
                    streamIndex = navByPhys[byTrue.Physical.Number];
                    return true;
                }
            case SingleTableWhereKind.ColumnRange:
                {
                    int colNum = whereOrder.Column!.PhysicalNumber;
                    int pkPhysNum = -1;
                    foreach (LogicalIndex li in table.LogicalIndexes)
                    {
                        if (li.IndexType == idxRules.PrimaryKeyType && li.PhysicalNumber >= 0 && li.PhysicalNumber < table.PhysicalIndexes.Count)
                        {
                            pkPhysNum = li.PhysicalNumber;
                            break;
                        }
                    }
                    PhysicalIndex? chosen = null;
                    bool hasAllAscendingCompoundPk = false;
                    int ascendingMatchCount = 0;
                    bool unrecordedIndexShape = false;
                    foreach (PhysicalIndex pi in table.PhysicalIndexes)
                    {
                        if (pi.Columns.Count == 0 || pi.Columns[0].PhysicalNumber != colNum || !pi.Columns[0].Ascending)
                        {
                            continue;
                        }
                        ascendingMatchCount++;
                        if (pi.Columns.Count > 1)
                        {
                            // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1
                            // calls 255..256 ACCDB, 673..674 MDB): leading-column range on a sole all-ascending compound PK (TCPK WHERE A >= 2)
                            // yields PK order; non-PK, descending, or competing compound indexes fall back to storage order under Book v1.3 RC-66.
                            bool isAllAscendingCompoundPk = pi.Number == pkPhysNum
                                && !pi.IgnoreNulls(idxRules)
                                && pi.Columns.All(static c => c.Ascending);
                            if (isAllAscendingCompoundPk)
                            {
                                hasAllAscendingCompoundPk = true;
                            }
                            else
                            {
                                unrecordedIndexShape = true;
                            }
                        }
                        else if (pi.IgnoreNulls(idxRules))
                        {
                            unrecordedIndexShape = true;
                        }
                        chosen ??= pi;
                    }
                    if (hasAllAscendingCompoundPk && ascendingMatchCount > 1)
                    {
                        unrecordedIndexShape = true;
                    }
                    if (chosen is null || unrecordedIndexShape)
                    {
                        if (!CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: false, out streamCandidates, out _, out failure)
                            && failure is not null)
                        {
                            return false;
                        }
                        return true;
                    }
                    if (whereOrder.Column.TypeCode is NativeTypes.Double or NativeTypes.Single
                        && TryFloatIndexRangeRows(out List<ResultRow>? floatRows, out failure))
                    {
                        if (failure is not null)
                        {
                            return false;
                        }
                        if (floatRows is not null)
                        {
                            _executedIndexSeek = true;
                            _executedIndexSeekTable = plan.Sources[0].TableName;
                            probedRows = floatRows;
                            return true;
                        }
                    }
                    if (CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: chosen, preserveIndexOrderIfPurePk: true, out streamCandidates, out _, out failure))
                    {
                        return true;
                    }
                    if (failure is not null)
                    {
                        return false;
                    }
                    IndexNavigator? nav = database.OpenIndex(table, chosen, out string? indexFailure);
                    if (indexFailure is not null)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
                        return false;
                    }
                    streamIndex = nav;
                    return true;
                }
            case SingleTableWhereKind.ParameterRange:
            case SingleTableWhereKind.UnrecordedRangeShape:
            case SingleTableWhereKind.LeadingWildcardLike:
            case SingleTableWhereKind.NonTextLike:
            case SingleTableWhereKind.OrEqualities:
                {
                    if (CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: false, out streamCandidates, out _, out failure))
                    {
                        return true;
                    }
                    if (failure is not null)
                    {
                        return false;
                    }
                    if (!MultiIndexSeekOp.TryCollectMultiSeekCandidates(plan, database, parameters, out streamCandidates, out failure)
                        && failure is not null)
                    {
                        return false;
                    }
                    return true;
                }
            default:
                // evidence/r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb (0e3ee585a8.a1):
                // pure PK equality/prefix/range predicates yield PK order; secondary-index predicates and
                // predicates with a residual non-indexed conjunct yield storage order (still narrowed via B-tree).
                if (!derived
                    && plan.Where is not null
                    && !CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: true, out streamCandidates, out _, out failure)
                    && failure is not null)
                {
                    return false;
                }
                return true;
        }
    }

    private bool TryOpenDynasetIndex(TableDefinition table, PhysicalIndex index, out IndexNavigator? nav, out SqlFailure? failure)
    {
        failure = null;
        nav = database.OpenIndex(table, index, out string? indexFailure);
        if (indexFailure is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
            return false;
        }
        return true;
    }

    private bool ProbeAtMostOneRow(bool applyWhere, out bool hasAtLeastTwo, out List<ResultRow>? rows, out SqlFailure? failure)
    {
        hasAtLeastTwo = false;
        rows = null;
        failure = null;
        var probe = new List<ResultRow>(2);
        RowReader reader = readers[0]!;
        for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
        {
            var row = new ResultRow(r, -1, probe.Count);
            if (applyWhere)
            {
                if (Where(row, out failure) is not bool keep)
                {
                    return false;
                }
                if (!keep)
                {
                    continue;
                }
            }
            if (probe.Count >= 1)
            {
                hasAtLeastTwo = true;
                return true;
            }
            probe.Add(row);
        }
        if (reader.Scan.LastFailure is { } storage)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
            return false;
        }
        rows = probe;
        return true;
    }

    internal static (LogicalIndex Logical, PhysicalIndex Physical) PickBestIndex(
        List<(LogicalIndex Logical, PhysicalIndex Physical)> candidates,
        Func<(LogicalIndex Logical, PhysicalIndex Physical), long> scoreOf,
        TextCollation? databaseOrder,
        out bool collationDisagrees)
    {
        collationDisagrees = false;
        long bestScore = candidates.Max(scoreOf);
        var tied = new List<(LogicalIndex Logical, PhysicalIndex Physical)>();
        foreach ((LogicalIndex Logical, PhysicalIndex Physical) c in candidates)
        {
            if (scoreOf(c) == bestScore)
            {
                tied.Add(c);
            }
        }
        (LogicalIndex Logical, PhysicalIndex Physical) best = tied[0];
        for (int i = 1; i < tied.Count; i++)
        {
            if (string.Compare(tied[i].Logical.Name, best.Logical.Name, StringComparison.OrdinalIgnoreCase) > 0)
            {
                best = tied[i];
            }
        }
        if (tied.Count > 1 && databaseOrder is not null)
        {
            for (int i = 0; i < tied.Count; i++)
            {
                for (int j = i + 1; j < tied.Count; j++)
                {
                    int ord = Math.Sign(string.Compare(tied[i].Logical.Name, tied[j].Logical.Name, StringComparison.OrdinalIgnoreCase));
                    if (!databaseOrder.TryCompare(tied[i].Logical.Name, tied[j].Logical.Name, out int cmp))
                    {
                        collationDisagrees = true;
                        return best;
                    }
                    int gen = Math.Sign(cmp);
                    if (ord != gen)
                    {
                        collationDisagrees = true;
                        return best;
                    }
                }
            }
        }
        return best;
    }

    private static bool CountDistinctKeys(IndexNavigator nav, out long count, out SqlFailure? failure)
    {
        count = 0;
        failure = null;
        byte[]? previous = null;
        for (IndexPosition? at = nav.First(); at is { } p; at = nav.Next(p))
        {
            byte[]? key = nav.KeyBytes(p);
            if (key is null)
            {
                break;
            }
            if (previous is null || !previous.AsSpan().SequenceEqual(key))
            {
                count++;
                previous = key;
            }
        }
        if (nav.LastFailure is { } navFailure)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
            return false;
        }
        return true;
    }

    /// <summary>
    /// The runs whose order is not identified, with the columns on which their rows differ: each row of a run is read
    /// in every column; a constant column agrees everywhere.
    /// </summary>
    private Ambiguity? Ambiguous(List<ResultRow> rows, out SqlFailure? failure)
    {
        failure = null;
        if (_runs.Count == 0 || plan.IsCrosstab)
        {
            return null;
        }
        int[] run = new int[rows.Count];
        Array.Fill(run, -1);
        var differs = new List<bool[]>();
        var reasons = new List<string>();
        int n = plan.ColumnList.Count;
        var first = new NativeVariant[n];
        var firstOk = new bool[n];
        var firstOwned = new bool[n];
        foreach ((int start, int count, string reason) in _runs)
        {
            var columns = new bool[n];
            for (int c = 0; c < n; c++)
            {
                if (_constants[c].Vt != (ushort)VarType.Empty || _reads[c] is not null)
                {
                    continue;
                }
                ResultColumn col = plan.ColumnList[c];
                bool cacheVolatile = Family2ExecutionHelpers.IsVolatileOrExternalColumn(col);
                firstOwned[c] = false;
                for (int i = start; i < start + count && !columns[c]; i++)
                {
                    int cellIdx = (rows[i].Index * n) + c;
                    bool ok;
                    NativeVariant v;
                    bool owned;
                    if (_cachedValid is not null && _cachedValid[cellIdx])
                    {
                        ok = true;
                        v = _subqueryCells![cellIdx];
                        owned = false;
                    }
                    else
                    {
                        Stand(rows[i]);
                        ok = EvaluateProjected(c, SqlPhase.Read, out v, out _);
                        if (ok && cacheVolatile)
                        {
                            _subqueryCells ??= new NativeVariant[rows.Count * n];
                            _cachedValid ??= new bool[rows.Count * n];
                            _subqueryCells[cellIdx] = v;
                            _cachedValid[cellIdx] = true;
                            owned = false;
                        }
                        else
                        {
                            owned = ok;
                        }
                    }
                    if (i == start)
                    {
                        firstOk[c] = ok;
                        first[c] = v;
                        firstOwned[c] = owned;
                        continue;
                    }
                    columns[c] = ok != firstOk[c] || (ok && !Same(first[c], v));
                    if (owned)
                    {
                        SelectValues.Clear(ref v);
                    }
                }
                if (firstOwned[c])
                {
                    SelectValues.Clear(ref first[c]);
                }
                first[c] = default;
                firstOwned[c] = false;
            }
            if (!columns.Any(d => d))
            {
                continue;
            }
            differs.Add(columns);
            reasons.Add(reason);
            for (int i = start; i < start + count; i++)
            {
                run[i] = differs.Count - 1;
            }
        }
        return differs.Count == 0 ? null : new Ambiguity(run, differs, reasons);
    }

    /// <summary>
    /// A constant with a function call whose evaluation failed (qualified.md R-EXPR-1 EXPR-STAGE, r-q3-sql/constant-phase
    /// and constant-phase-2): ACE evaluates it once at open with oleaut32's operator rules.
    /// </summary>
    private SqlFailure? Fold(ResultColumn c, ExpressionEvaluator eval, out SqlFailure? read)
    {
        read = null;
        ExpressionFailure first = eval.LastFailure!;
        if (first.Number != AceError.Overflow || c.Program.BoundHostFunctions.Count > 0)
        {
            return At(first);
        }
        SyntaxNode root = c.Root!;
        if (root is { Kind: SyntaxKind.Call, Text: { } callName }
            && callName.Equals("DateDiff", StringComparison.OrdinalIgnoreCase)
            && first.Site == root.Offset)
        {
            // r-expr-1b/date-datediff-boundaries (#335/#342, #349/#356): DateDiff's own result overflow
            // (DateDiff('s', #1900-01-01#, #2024-03-05#)) opens with Field.Type = 4 (Long) and fails 6 at Field.Value read;
            // argument overflows keep the normal open-time failure.
            read = SqlFailure.Ace(SqlPhase.Read, AceError.Overflow, AceError.Describe(AceError.Overflow));
            return null;
        }
        if (!eval.Evaluate(this, plan.Context.Folding))
        {
            return At(eval.LastFailure!);
        }
        if (root.Kind == SyntaxKind.Call)
        {
            return null;
        }
        if (root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Add or ScalarOperation.Subtract or ScalarOperation.Multiply }
            && root.Left!.Kind is SyntaxKind.Call or SyntaxKind.Literal && root.Right!.Kind is SyntaxKind.Call or SyntaxKind.Literal)
        {
            read = SqlFailure.Ace(SqlPhase.Read, AceError.Overflow, AceError.Describe(AceError.Overflow));
            return null;
        }
        if (root is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { Kind: SyntaxKind.Call, Text: { } callee } }
            && (callee.Equals("CInt", StringComparison.OrdinalIgnoreCase) || callee.Equals("CLng", StringComparison.OrdinalIgnoreCase)))
        {
            // r-expr-1b/arith-overflow-promotion (#176/#183 -CInt(-32768), #200/#207 -CLng(-2147483648)):
            // unary minus over CInt/CLng that widens under Folding does not fit its static Integer/Long column and fails 6 at read.
            read = SqlFailure.Ace(SqlPhase.Read, AceError.Overflow, AceError.Describe(AceError.Overflow));
            return null;
        }
        return SqlFailure.Open(SqlPhase.Open, "NotModelled.FoldWidening", $"a folded Long overflow widened to Double under an operator ({c.Name}): its static type is not recorded");
    }

    private List<ResultRow>? Qualifying(out SqlFailure? failure)
    {
        failure = null;
        var roots = new List<ResultRow>();
        if (plan.Sources.Count == 0)
        {
            // r-q52-ddl-make-domain/domain-all-scalar-dao-*: FROM-less SELECT produces one synthetic row.
            var synthetic = new ResultRow(default, -1, 0);
            if (Where(synthetic, out failure) is not bool keep)
            {
                return null;
            }
            if (keep)
            {
                roots.Add(synthetic);
            }
            return roots;
        }
        if (plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null)
        {
            return DerivedScopeOp.ExecuteSingleSourceForCursor(this, out failure);
        }
        if (plan.Tree is { } tree)
        {
            return Family3JoinExecutor.ExecuteJoinedQualifying(this, tree, out failure);
        }
        if (TryFloatIndexRangeRows(out List<ResultRow>? floatIndexRows, out failure))
        {
            _executedIndexSeek = true;
            _executedIndexSeekTable = plan.Sources[0].TableName;
            if (floatIndexRows is not null)
            {
                floatIndexRows.Sort(static (a, b) => a.Root.Page != b.Root.Page ? a.Root.Page.CompareTo(b.Root.Page) : a.Root.Row.CompareTo(b.Root.Row));
                for (int i = 0; i < floatIndexRows.Count; i++)
                {
                    floatIndexRows[i] = floatIndexRows[i] with { Index = i };
                }
            }
            return floatIndexRows;
        }
        if (failure is not null)
        {
            return null;
        }
        if (!derived
            && (CompositeIndexSeek.TryCollectCandidates(plan, database, parameters, requiredIndex: null, preserveIndexOrderIfPurePk: false, out RowId[]? intCandidates, out _, out bool exactFullWhere, out failure)
                || (failure is null && MultiIndexSeekOp.TryCollectMultiSeekCandidates(plan, database, parameters, out intCandidates, out failure))))
        {
            _executedIndexSeek = true;
            _executedIndexSeekTable = plan.Sources[0].TableName;
            bool skipWhereRecheck = exactFullWhere
                && plan.HavingPreFilter is null
                && !skipDeletedRows
                && !isSubquery
                && !plan.IsDomainAggregate
                && plan.Where is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false };
            if (skipWhereRecheck)
            {
                roots.EnsureCapacity(intCandidates!.Length);
                for (int ci = 0; ci < intCandidates.Length; ci++)
                {
                    roots.Add(new ResultRow(intCandidates[ci], -1, ci));
                }
                if (intCandidates.Length > 0)
                {
                    _hasWhereMatch = true;
                }
            }
            else
            {
                foreach (RowId r in intCandidates!)
                {
                    var row = new ResultRow(r, -1, roots.Count);
                    if (Where(row, out failure) is not bool keep)
                    {
                        return null;
                    }
                    if (keep)
                    {
                        roots.Add(row);
                    }
                }
            }
            return roots;
        }
        if (failure is not null)
        {
            return null;
        }
        RowReader reader = readers[0]!;
        if (SubqueryApplyOp.TryHandleIndexedScalarSubqueryTextOverflow(this, reader, out List<ResultRow>? overflowSubqRows, out failure))
        {
            return overflowSubqRows;
        }
        bool hasComplex = plan.ComplexExpansionList.Count > 0;
        // Wave R5 Route 1D: Live ComplexUnnestOp (+ FilterOp) for plain single-table MVF/Attachment queries!
        if (hasComplex
            && plan.Sources.Count == 1
            && plan.Sources[0].Subquery is null
            && !plan.IsUnion
            && !plan.IsCrosstab
            && !plan.Grouped
            && plan.Tree is null
            && plan.Top is null
            && plan.Order.Count == 0
            && plan.Predicate == SelectPredicate.All
            && plan.Subqueries.Count == 0)
        {
            TableDefinition table = plan.Sources[0].Table;
            SemanticContract contract = SemanticContractClassifier.ClassifySelect(plan, kind);
            var zeroCounts = new EstimatedOperationCounts(0, 0, 0, 0, 0, 0, 0, 0);
            SqlCostBreakdown zeroCost = new SqlCostModel().Estimate(zeroCounts, WorkloadFamily.BulkSqlResidentOrSpilled);
            var scanMeta = new PhysicalPlanNode(
                OperatorId: 1,
                Kind: PhysicalOperatorKind.TableScan,
                SegmentId: $"table-scan:{plan.Sources[0].TableName}",
                SourceName: plan.Sources[0].TableName,
                Detail: "complex-parent-scan",
                Contract: contract,
                DeliveredOrder: PhysicalOrderProperty.Storage,
                EstimatedRows: table.RowCount,
                EstimatedCounts: zeroCounts,
                Cost: zeroCost,
                Children: []);
            var unnestMeta = scanMeta with { OperatorId = 2, Kind = PhysicalOperatorKind.ComplexUnnest, SegmentId = $"complex-unnest:{plan.Sources[0].TableName}" };
            IPhysicalOperator pipe = new ComplexUnnestOp(unnestMeta, new TableScanOp(scanMeta, table, sharedReader: reader), table, plan.ComplexExpansionList, sharedParentReader: reader);
            if (plan.Where is not null)
            {
                var filterMeta = unnestMeta with { OperatorId = 3, Kind = PhysicalOperatorKind.Filter, SegmentId = $"filter:{plan.Sources[0].TableName}" };
                pipe = new FilterOp(filterMeta, pipe, plan.Where, table, sharedReader: reader, childCarriesComplexSlots: true);
            }
            using (pipe)
            {
                var ctx = new PhysicalExecutionContext(
                    database,
                    plan,
                    kind,
                    parameters,
                    executionOptions,
                    tracker: _planTracker,
                    cancellationToken: cancellationToken)
                {
                    QueryTextRoundTrip = queryTextRoundTrip,
                    SkipDeletedRows = skipDeletedRows,
                    IsSubquery = isSubquery,
                    OuterValues = outerValues,
                };
                if (!pipe.Open(ctx, out failure))
                {
                    return null;
                }
                int width = plan.ComplexExpansionList.Count;
                while (true)
                {
                    PullStatus st = pipe.PullNext(ctx, out PhysicalRow physRow, out failure);
                    if (st == PullStatus.Failure)
                    {
                        if (failure is { Phase: SqlPhase.Fetch })
                        {
                            failure = failure with { Phase = SqlPhase.Open };
                        }
                        return null;
                    }
                    if (st == PullStatus.End)
                    {
                        break;
                    }
                    int complexRowIdx = _complexSlots.Count / width;
                    NativeVariant[]? vals = physRow.MaterializedValues;
                    for (int i = 0; i < width; i++)
                    {
                        _complexSlots.Add(vals is not null && i < vals.Length ? vals[i] : new NativeVariant { Vt = (ushort)VarType.Null });
                    }
                    roots.Add(new ResultRow(physRow.PrimaryRowId, -1, roots.Count, complexRowIdx));
                }
            }
            _executedFamily1Pipeline = true;
            return roots;
        }
        for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
        {
            if (!hasComplex)
            {
                var row = new ResultRow(r, -1, roots.Count);
                if (Where(row, out failure) is not bool keep)
                {
                    return null;
                }
                if (keep)
                {
                    roots.Add(row);
                }
                continue;
            }
            if (!SelectPopulationClassifier.ExpandSingleTableComplexRow(this, r, reader, roots, out failure))
            {
                return null;
            }
        }
        if (reader.Scan.LastFailure is { } storage)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
            return null;
        }
        return roots;
    }

    private bool TryFloatIndexRangeRows(out List<ResultRow>? rows, out SqlFailure? failure)
    {
        rows = null;
        failure = null;
        if (plan.Where is null || plan.HavingPreFilter is not null || plan.Sources.Count != 1 || plan.Sources[0].Subquery is not null || plan.ComplexExpansionList.Count > 0)
        {
            return false;
        }
        if (plan.Syntax.Where?.Syntax.Root is not { Kind: SyntaxKind.Binary } root)
        {
            return false;
        }
        ScalarOperation op = root.Operation;
        if (op is not (ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
        {
            return false;
        }
        TableDefinition table = plan.Sources[0].Table;
        ColumnDescriptor? col = null;
        SyntaxNode? litNode = null;
        if (TryMatchBareColumn(table, root.Left!, out ColumnDescriptor? leftCol))
        {
            col = leftCol;
            litNode = root.Right!;
        }
        else if (TryMatchBareColumn(table, root.Right!, out ColumnDescriptor? rightCol))
        {
            col = rightCol;
            litNode = root.Left!;
            op = op switch
            {
                ScalarOperation.Less => ScalarOperation.Greater,
                ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                ScalarOperation.Greater => ScalarOperation.Less,
                ScalarOperation.GreaterOrEqual => ScalarOperation.LessOrEqual,
                _ => op,
            };
        }
        if (col is null || col.TypeCode is not (NativeTypes.Double or NativeTypes.Single) || !TryGetFloatLiteral(litNode!, out double litVal))
        {
            return false;
        }
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        PhysicalIndex? floatIndex = null;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.Columns.Count == 1 && pi.Columns[0].Ascending && pi.Columns[0].PhysicalNumber == col.PhysicalNumber && !pi.IgnoreNulls(idxRules))
            {
                floatIndex = pi;
                break;
            }
        }
        if (floatIndex is null)
        {
            return false;
        }
        IndexNavigator? nav = database.OpenIndex(table, floatIndex, out string? indexFailure);
        if (indexFailure is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
            return false;
        }
        if (nav is null || IndexKeys.CodecFor(col, out _, ascending: true) is not { } codec)
        {
            return false;
        }
        if (litVal == 0.0)
        {
            litVal = 0.0;
        }
        KeyValue kv;
        if (col.TypeCode == NativeTypes.Single)
        {
            // BUG-CRB-101 / BUG-REV-043: Access compares Single columns against Double literals by widening
            // Single -> Double. Narrowing litVal to float is only exact when finite and lossless ((double)f == litVal).
            float f = (float)litVal;
            if (!float.IsFinite(f) || (double)f != litVal)
            {
                return false;
            }
            kv = new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((uint)BitConverter.SingleToInt32Bits(f)));
        }
        else
        {
            kv = new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(litVal)));
        }
        byte[] buf = new byte[codec.MaxFieldBytes];
        if (!IndexKeys.TryWriteField(buf, codec, ascending: true, kv, out int written, TextKeyExtent.WholeSeekArgument))
        {
            return false;
        }
        ReadOnlySpan<byte> q = buf.AsSpan(0, written);
        var matched = new List<ResultRow>();
        switch (op)
        {
            case ScalarOperation.Equal:
                for (IndexPosition? p = nav.LowerBound(KeyBound.Low(q)); p is { } at && nav.CompareKey(at, q) == 0; p = nav.Next(at))
                {
                    matched.Add(new ResultRow(at.Row, -1, matched.Count));
                }
                break;
            case ScalarOperation.Greater:
                for (IndexPosition? p = nav.LowerBound(KeyBound.After(q)); p is { } at; p = nav.Next(at))
                {
                    matched.Add(new ResultRow(at.Row, -1, matched.Count));
                }
                break;
            case ScalarOperation.GreaterOrEqual:
                for (IndexPosition? p = nav.LowerBound(KeyBound.Low(q)); p is { } at; p = nav.Next(at))
                {
                    matched.Add(new ResultRow(at.Row, -1, matched.Count));
                }
                break;
            case ScalarOperation.Less:
                for (IndexPosition? p = nav.LowerBound(KeyBound.Low(NonNullAscendingPrefix)); p is { } at && nav.CompareKey(at, q) < 0; p = nav.Next(at))
                {
                    matched.Add(new ResultRow(at.Row, -1, matched.Count));
                }
                break;
            case ScalarOperation.LessOrEqual:
                for (IndexPosition? p = nav.LowerBound(KeyBound.Low(NonNullAscendingPrefix)); p is { } at && nav.CompareKey(at, q) <= 0; p = nav.Next(at))
                {
                    matched.Add(new ResultRow(at.Row, -1, matched.Count));
                }
                break;
        }
        if (nav.LastFailure is { } navFailure)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
            return false;
        }
        rows = matched;
        return true;
    }

    private static bool TryMatchBareColumn(TableDefinition table, SyntaxNode node, out ColumnDescriptor? col)
    {
        col = null;
        if (node.Kind != SyntaxKind.Name || node.Text is not { } name || name.Contains('.'))
        {
            return false;
        }
        string bare = name.Length >= 2 && name[0] == '[' && name[^1] == ']' ? name[1..^1] : name;
        foreach (ColumnDescriptor c in table.Columns)
        {
            if (string.Equals(c.Name, bare, StringComparison.OrdinalIgnoreCase))
            {
                col = c;
                return true;
            }
        }
        return false;
    }

    private static bool TryGetFloatLiteral(SyntaxNode node, out double value)
    {
        bool neg = false;
        if (node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { } inner })
        {
            neg = true;
            node = inner;
        }
        if (node is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number })
        {
            value = 0;
            return false;
        }
        NativeVariant v = node.Value;
        value = (VarType)v.Vt switch
        {
            VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8 => v.Int64,
            VarType.R4 or VarType.R8 => v.Double,
            VarType.Currency => v.Int64 / 10000.0,
            VarType.Decimal when node.Text is { } text
                && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) => parsed,
            _ => double.NaN,
        };
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return false;
        }
        if (neg)
        {
            value = -value;
        }
        return true;
    }

    private bool? Where(ResultRow row, out SqlFailure? failure)
    {
        if (plan.Where is null && plan.HavingPreFilter is null)
        {
            failure = null;
            return true;
        }
        Stand(row);
        return WhereCurrent(out failure);
    }

    private bool? WhereCurrent(out SqlFailure? failure)
    {
        failure = null;
        if (plan.Where is null && plan.HavingPreFilter is null)
        {
            return true;
        }
        if (plan.Where is { } where)
        {
            bool? whereKeep = EvaluatePreFilter(where, ref _whereEvaluator, out failure);
            if (whereKeep is not true)
            {
                return whereKeep;
            }
        }
        if (plan.HavingPreFilter is { } havingPreFilter)
        {
            bool? havingPreKeep = EvaluatePreFilter(havingPreFilter, ref _havingPreFilterEvaluator, out failure);
            if (havingPreKeep is not true)
            {
                return havingPreKeep;
            }
        }
        _hasWhereMatch = true;
        return true;
    }

    private bool? EvaluatePreFilter(ExpressionProgram predicate, ref ExpressionEvaluator? evaluator, out SqlFailure? failure)
    {
        failure = null;
        // r-q2-wire/feff-compare-copy #22: WHERE reads raw stored Text without QueryTextRoundTrip.
        ulong prevRtMask = 0;
        bool[]? prevRtWide = readers.Length > 64 ? new bool[readers.Length] : null;
        for (int ri = 0; ri < readers.Length; ri++)
        {
            if (readers[ri] is { } r)
            {
                if (prevRtWide is not null)
                {
                    prevRtWide[ri] = r.QueryTextRoundTrip;
                }
                else if (r.QueryTextRoundTrip)
                {
                    prevRtMask |= 1UL << ri;
                }
                r.QueryTextRoundTrip = false;
            }
        }
        RowTest t;
        ExpressionFailure? domainWhereFailure = null;
        ExpressionEvaluator eval = evaluator ??= predicate.CreateEvaluator();
        try
        {
            if (plan.IsDomainAggregate)
            {
                if (!eval.Evaluate(this))
                {
                    domainWhereFailure = eval.LastFailure;
                    t = RowTest.Failed;
                }
                else if (!DomainEvaluator.TryIsTruthy(eval.Value, plan.Context, site: 0, out bool match, out domainWhereFailure))
                {
                    t = RowTest.Failed;
                }
                else
                {
                    t = match ? RowTest.Match : RowTest.NoMatch;
                }
            }
            else
            {
                t = eval.Test(this);
            }
        }
        finally
        {
            for (int ri = 0; ri < readers.Length; ri++)
            {
                if (readers[ri] is { } r)
                {
                    r.QueryTextRoundTrip = prevRtWide is not null
                        ? prevRtWide[ri]
                        : ((prevRtMask & (1UL << ri)) != 0);
                }
            }
        }
        if (t == RowTest.Failed)
        {
            ExpressionFailure wf = domainWhereFailure ?? eval.LastFailure!;
            if (skipDeletedRows && !wf.IsNotModelled && wf.Number == 3167)
            {
                return false;
            }
            if (wf.IsNotModelled || isSubquery || plan.IsDomainAggregate || eval.LastFailureWasSubqueryOrDomain)
            {
                failure = At(wf);
                return null;
            }
            if (plan.Tree is null
                && plan.Sources.Count == 1
                && plan.Sources[0].Subquery is null
                && !plan.Grouped
                && ((wf.Number == AceError.TypeMismatch
                        && (((eval.LastFailureWasStoredBooleanComparison
                                || eval.LastFailureWasStoredTypedComparison
                                || eval.LastFailureWasBetweenTypeMismatch
                                || predicate.Fields.Count > 0) && plan.Order.Count > 0)
                            || eval.LastFailureWasExtendedDateTimeComparison))
                    || (wf.Number == AceError.DivisionByZero && plan.Order.Count > 0 && predicate.Fields.Count > 0)
                    || (wf.Number is AceError.InvalidPatternString or AceError.InvalidUseOfNull && plan.Order.Count > 0)))
            {
                failure = At(wf);
                return null;
            }
            if (kind == ResultKind.Snapshot
                && plan.Tree is JoinNode { Kind: JoinKind.Left, Left: TableNode, Right: TableNode }
                && !plan.Grouped
                && wf.Number == AceError.TypeMismatch
                && (plan.Order.Count > 0 || !_hasWhereMatch))
            {
                failure = At(wf);
                return null;
            }
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.WhereFailureAtOpen", wf.ToString());
            return null;
        }
        return t == RowTest.Match;
    }

    private RowTest TestSingleSlotWhere(int slot, RowId rowId)
    {
        _nullExtended[slot] = false;
        RowReader reader = readers[slot]!;
        reader.Position(rowId);
        bool prevRt = reader.QueryTextRoundTrip;
        reader.QueryTextRoundTrip = false;
        try
        {
            ExpressionEvaluator whereEval = _whereEvaluator ??= plan.Where!.CreateEvaluator();
            return whereEval.Test(this);
        }
        finally
        {
            reader.QueryTextRoundTrip = prevRt;
        }
    }

    private List<RowId>? ScanAll(int slot, out SqlFailure? failure)
    {
        failure = null;
        var list = new List<RowId>();
        RowReader reader = readers[slot]!;
        int count = 0;
        for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
        {
            if ((++count & 4095) == 0 && cancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return null;
            }
            list.Add(r);
        }
        if (reader.Scan.LastFailure is { } storage)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
            return null;
        }
        return list;
    }

    private void StandOn(RowId?[] tuple)
    {
        for (int s = 0; s < tuple.Length; s++)
        {
            _nullExtended[s] = tuple[s] is null;
            if (readers[s] is { } rdr)
            {
                if (tuple[s] is { } r)
                {
                    rdr.Position(r);
                }
            }
            else if (_joinedDerivedRow is not null)
            {
                _joinedDerivedRow[s] = SelectCursor.PackJoinedDerivedRow(tuple[s]);
            }
        }
    }

    private List<ResultRow>? Materialize(out SqlFailure? failure)
    {
        failure = null;
        List<ResultRow>? rows;
        if (plan.Grouped && plan.Keys.Count == 0 && plan.Tree is { } crossTree && plan.TwoTable is null && IsPureCrossTree(crossTree))
        {
            rows = HashAggregateOp.ExecuteStreamingCrossGroupsForCursor(this, crossTree, out failure);
        }
        else if (plan.Grouped
            && plan.Keys.Count == 0
            && plan.Having is null
            && plan.HavingPreFilter is null
            && plan.ComplexExpansionList.Count == 0
            && plan.TwoTable is { } twoCount
            && twoCount.Form != TwoTableJoinForm.Cross
            && plan.Aggregates.Count == 1
            && plan.Aggregates[0] is { Kind: AggregateKind.CountRows }
            && (plan.Where is null || (plan.Tree is CrossNode && twoCount.IsCommaJoin && twoCount.Form == TwoTableJoinForm.InnerEquality && !twoCount.HasExtraWhere))
            && Family3JoinExecutor.TryStreamingTwoTableCountStar(this, twoCount, out List<ResultRow>? streamedCountRows, out failure))
        {
            rows = streamedCountRows;
        }
        else if (failure is null
            && plan.Grouped
            && plan.Keys.Count == 0
            && plan.Having is null
            && plan.HavingPreFilter is null
            && plan.Where is null
            && plan.ComplexExpansionList.Count == 0
            && plan.TwoTable is null
            && plan.Aggregates.Count == 1
            && plan.Aggregates[0] is { Kind: AggregateKind.CountRows }
            && plan.Tree is JoinNode threeTree
            && Family3JoinExecutor.TryStreamingThreeTableCountStar(this, threeTree, out List<ResultRow>? streamedThreeRows, out failure))
        {
            rows = streamedThreeRows;
        }
        else if (failure is null
            && plan.Grouped
            && plan.Keys.Count == 0
            && plan.Having is null
            && plan.HavingPreFilter is null
            && plan.Tree is null
            && !plan.IsUnion
            && !plan.IsCrosstab
            && plan.Sources.Count == 1
            && plan.Sources[0].Subquery is null
            && plan.ComplexExpansionList.Count == 0
            && plan.Aggregates.Count == 1
            && plan.Subqueries.Count == 0
            && plan.Parameters.Count == 0
            && IndexOnlyExtremaOp.TryExecuteSingleTableExtrema(plan, database, parameters, _planTracker, out NativeVariant extremaVal, out failure))
        {
            _executedIndexOnlyExtrema = true;
            _slotWidth = 1;
            _slots.Add(extremaVal);
            rows = [new ResultRow(default, 0, 0)];
        }
        else if (failure is not null)
        {
            return null;
        }
        else
        {
            if (readers.Length > 0 && plan.Sources.Count > 0 && plan.Sources[0].Subquery is null && readers[0] is null)
            {
                if (!EnsureBaseReaderOpen(0, out failure))
                {
                    return null;
                }
            }
            if (plan.Grouped
                && HashAggregateOp.TryExecuteSingleTableScanForCursor(this, skipDeletedRows, out List<ResultRow>? streamedGroupRows, out failure))
            {
                rows = streamedGroupRows;
            }
            else
            {
                List<ResultRow>? roots = Qualifying(out failure);
                if (roots is null)
                {
                    return null;
                }
                rows = plan.Grouped ? HashAggregateOp.ExecuteForCursor(this, roots, out failure) : roots;
            }
        }
        if (rows is null)
        {
            return null;
        }
        if (plan.Predicate == SelectPredicate.Distinct)
        {
            if (!CanElideDistinctAfterGroupBy())
            {
                rows = HashDistinctOp.ExecuteForCursor(this, rows, out failure);
                if (rows is null)
                {
                    return null;
                }
            }
        }
        else if (plan.Predicate == SelectPredicate.DistinctRow && _distinctRowSource >= 0)
        {
            rows = HashDistinctOp.ExecuteDistinctRowForCursor(this, rows, _distinctRowSource);
        }
        if (plan.Tree is not null && !_joinOrderIdentified && !plan.Grouped && plan.Predicate != SelectPredicate.Distinct && plan.Order.Count == 0 && rows.Count > 1)
        {
            // qualified.md R-SQL-1 SQL-J, PAR-ORDER, r-par-1/order-join-duplicate-matches, r-sql-13b/join-cross-forms:
            // outside the identified two-table join cases, the row order of a join is not identified.
            _runs.Add((0, rows.Count, "the row order of a join is not identified (PAR-ORDER)"));
        }
        using SortOp.CursorSortResult? sortResult = !elideOrderBy && plan.Order.Count > 0
            ? SortOp.ExecuteForCursor(this, rows, out failure)
            : null;
        if (!elideOrderBy && plan.Order.Count > 0)
        {
            if (sortResult is null)
            {
                return null;
            }
            rows = sortResult.Rows;
        }
        if (plan.Top is { } top)
        {
            rows = TopNHeapOperator.CutForCursor(this, rows, top, sortResult);
        }
        return rows;
    }

    private void Stand(ResultRow row) => SelectCursor.Stand(row, readers, _tuples, _nullExtended, ref _group, ref _derivedRow, _joinedDerivedRow);

    private NativeVariant?[] CopyNullableParameters()
    {
        if (parameters.Length == 0)
        {
            return [];
        }
        var values = new NativeVariant?[parameters.Length];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = parameters[i];
        }
        return values;
    }

    internal static bool Same(in NativeVariant a, in NativeVariant b)
    {
        if (a.Vt != b.Vt)
        {
            return false;
        }
        switch ((VarType)a.Vt)
        {
            case VarType.Empty or VarType.Null:
                return true;
            case VarType.I1 or VarType.UI1:
                return (byte)a.Int64 == (byte)b.Int64;
            case VarType.I2 or VarType.UI2 or VarType.Bool:
                return (short)a.Int64 == (short)b.Int64;
            case VarType.I4 or VarType.UI4 or VarType.Error or VarType.Int or VarType.UInt or VarType.R4:
                return (int)a.Int64 == (int)b.Int64;
            case VarType.I8 or VarType.UI8 or VarType.Currency or VarType.R8 or VarType.Date:
                return a.Int64 == b.Int64;
            case VarType.Decimal:
                if (OwnedVariant.TryReadDecimal(a, out DecimalValue da, out _)
                    && OwnedVariant.TryReadDecimal(b, out DecimalValue db, out _))
                {
                    return da.Scale == db.Scale
                        && da.Negative == db.Negative
                        && da.High32 == db.High32
                        && da.Low64 == db.Low64;
                }
                NativeVariant dx = a, dy = b;
                return new ReadOnlySpan<byte>((byte*)&dx + 2, 14).SequenceEqual(new ReadOnlySpan<byte>((byte*)&dy + 2, 14));
            case VarType.Bstr:
                return Bstrs.Bytes(a.Pointer).SequenceEqual(Bstrs.Bytes(b.Pointer));
            case VarType.Array | VarType.UI1:
                {
                    if (a.Pointer == b.Pointer)
                    {
                        return true;
                    }
                    if (a.Pointer == 0 || b.Pointer == 0)
                    {
                        return false;
                    }
                    (int Lower, int Count)[] shapeA = SafeArrays.Shape(a.Pointer);
                    (int Lower, int Count)[] shapeB = SafeArrays.Shape(b.Pointer);
                    if (shapeA.Length != 1 || shapeB.Length != 1)
                    {
                        return false;
                    }
                    (int lowerA, int countA) = shapeA[0];
                    (int lowerB, int countB) = shapeB[0];
                    if (lowerA != lowerB || countA != countB)
                    {
                        return false;
                    }
                    return countA == 0 || new ReadOnlySpan<byte>(SafeArrays.ElementPointer(a.Pointer, lowerA), countA)
                        .SequenceEqual(new ReadOnlySpan<byte>(SafeArrays.ElementPointer(b.Pointer, lowerB), countB));
                }
            case VarType.Unknown or VarType.Dispatch:
                return a.Pointer == b.Pointer;
            default:
                return a.Int64 == b.Int64 && a.Pointer2 == b.Pointer2;
        }
    }

    private static bool IsPureCrossTree(SourceNode node) =>
        node is TableNode || (node is CrossNode cross && cross.Items.All(IsPureCrossTree));

    /// <summary>
    /// Returns true when <c>SELECT DISTINCT</c> over a <c>GROUP BY</c> result is provably redundant because every
    /// group key is projected directly without Memo/Text/expression-error hazards and (when no explicit
    /// <c>ORDER BY</c> follows) the leading projected columns match the ascending <c>GROUP BY</c> key order
    /// already emitted by <see cref="HashAggregateOp"/> (Wave W225).
    /// </summary>
    private bool CanElideDistinctAfterGroupBy()
    {
        if (!plan.Grouped
            || plan.Keys.Count == 0
            || plan.IsRecordedDerivedMemoDistinct
            || plan.ColumnList.Count < plan.Keys.Count)
        {
            return false;
        }

        int keyCount = plan.Keys.Count;
        int totalSlots = keyCount + plan.Aggregates.Count;

        for (int k = 0; k < keyCount; k++)
        {
            if (plan.KeyMemoPrefix[k] || plan.KeyCoerceToText[k])
            {
                return false;
            }
            if (plan.Keys[k].BareField is not { Column: { CalculatedResultType: null } keyCol }
                || keyCol.TypeCode is not (NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer
                    or NativeTypes.Long or NativeTypes.BigInt or NativeTypes.Currency
                    or NativeTypes.Single or NativeTypes.Double or NativeTypes.DateTime))
            {
                return false;
            }
        }

        Span<bool> seenKey = keyCount <= 16 ? stackalloc bool[keyCount] : new bool[keyCount];
        bool noDatabaseOrder = plan.Context.DatabaseOrder is null;
        for (int c = 0; c < plan.ColumnList.Count; c++)
        {
            if (_reads[c] is not null)
            {
                return false;
            }
            ResultColumn col = plan.ColumnList[c];
            if (_constants[c].Vt != (ushort)VarType.Empty)
            {
                if (col.FieldType is 12 or 9 or 11 or 26
                    || (noDatabaseOrder && (col.FieldType == 10 || _constants[c].Vt == (ushort)VarType.Bstr)))
                {
                    return false;
                }
                continue;
            }
            if (col.ConditionalPlan is not null
                || col.Origin is not (ColumnOrigin.GroupKey or ColumnOrigin.Aggregate)
                || col.Program.BareSlot is not int slot
                || slot < 0
                || slot >= totalSlots)
            {
                return false;
            }
            if (col.FieldType is 12 or 9 or 11 or 26
                || col.SourceColumn?.Column.TypeCode is NativeTypes.Memo or NativeTypes.Binary or NativeTypes.Ole or NativeTypes.ExtendedDateTime
                || col.AggregateColumn?.TypeCode is NativeTypes.Memo or NativeTypes.Binary or NativeTypes.Ole or NativeTypes.ExtendedDateTime
                || (col.SourceColumn?.Column is { TypeCode: NativeTypes.Numeric, NumericPrecision: > 28 })
                || (col.AggregateColumn is { TypeCode: NativeTypes.Numeric, NumericPrecision: > 28 })
                || (noDatabaseOrder
                    && (col.FieldType == 10
                        || col.SourceColumn?.Column.TypeCode == NativeTypes.Text
                        || col.AggregateColumn?.TypeCode == NativeTypes.Text)))
            {
                return false;
            }
            if (col.Origin == ColumnOrigin.GroupKey && slot < keyCount)
            {
                seenKey[slot] = true;
            }
        }

        for (int k = 0; k < keyCount; k++)
        {
            if (!seenKey[k])
            {
                return false;
            }
        }

        bool hasOrder = !elideOrderBy && plan.Order.Count > 0;
        if (!hasOrder)
        {
            // Without an explicit ORDER BY, DISTINCT orders by projected columns 0..N-1.
            // HashAggregateOp already outputs rows strictly ordered by Keys[0..K-1], so elision is order-exact
            // when the leading K projected columns are Keys[0..K-1] in exact ascending order.
            for (int k = 0; k < keyCount; k++)
            {
                ResultColumn col = plan.ColumnList[k];
                if (_constants[k].Vt != (ushort)VarType.Empty
                    || col.Origin != ColumnOrigin.GroupKey
                    || col.Program.BareSlot != k)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
