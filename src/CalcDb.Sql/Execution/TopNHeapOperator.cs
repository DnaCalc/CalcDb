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
/// Live physical <c>TOP k [PERCENT] [WITH TIES]</c> operator implementing <see cref="IPhysicalOperator"/>
/// and wrapping <see cref="TopNHeapOp"/> (Book v1.3 II-11 §§12, 18, 33, <c>SQL-TOP</c>, <c>T-SQL-35</c>,
/// Master Plan §§5.3–5.4, Wave R6).
/// <para>
/// Supports four modes:
/// <list type="bullet">
/// <item>Invalid <c>TOP 0</c> / non-positive <c>k</c>: returns ACE <c>3141</c> (<see cref="SqlParser.SelectSyntaxError"/>).</item>
/// <item>Ordered <c>TOP k</c> (<c>!TopPercent &amp;&amp; !SortEliminated</c>): <c>O(N log k)</c> tie-preserving max-heap
/// via <see cref="TopNHeapOp"/>, transparently spilling tie overflow through <see cref="SqlExecutionBudget"/> /
/// <see cref="ISqlTempStore"/>.</item>
/// <item>Sort-eliminated or unordered <c>TOP k</c>: <c>O(1)</c>-memory streaming pull from the child operator,
/// preserving <c>WITH TIES</c> cutoff rows when ordered.</item>
/// <item><c>TOP p PERCENT</c>: computes <c>Ceiling(N * p / 100.0)</c> and preserves cutoff ties when ordered.</item>
/// </list>
/// </para>
/// </summary>
public sealed class TopNHeapOperator : IPhysicalOperator
{
    private readonly IPhysicalOperator _child;
    private readonly BoundSelect _bound;
    private readonly TableDefinition? _table;
    private readonly RowReader? _externalReader;
    private readonly IReadOnlyDictionary<int, int>? _coveringPhysicalToSlot;
    private readonly bool _childCarriesComplexSlots;
    private readonly bool _childMaterializesValues;
    private readonly int _materializedWidth;

    private RowReader? _ownedReader;
    private RowReader? _activeReader;
    private CoveringTupleRecordCursor? _coveringCursor;
    private OperatorExpressionRow? _evalRow;

    // Buffered output (for heap or PERCENT modes)
    private List<PhysicalRow>? _bufferedRows;
    private int _bufferedPos;

    // Streaming mode (for unordered TOP k or sort-eliminated ordered TOP k)
    private bool _streamingMode;
    private long _streamLimit;
    private long _streamEmitted;
    private bool _streamWithTies;
    private SqlKeyComparer? _streamTieComparer;
    private NativeVariant[]? _streamCutoffKeys;
    private NativeVariant[]? _streamProbeKeys;
    private bool _streamDone;

    private bool _opened;
    private bool _disposed;

    public TopNHeapOperator(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        BoundSelect bound,
        TableDefinition? table = null,
        RowReader? sharedReader = null,
        bool childCarriesComplexSlots = false,
        bool childMaterializesValues = false,
        int materializedWidth = 0,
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
        _materializedWidth = materializedWidth;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool DidSpill { get; private set; }

    public bool ExpandedTies { get; private set; }

    public long AcceptedCount { get; private set; }

    public long EmittedCount { get; private set; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ResetExecutionState();
        failure = null;

        // Validate TOP count: TOP 0 or negative fails ACE 3141 (r-sql-2-3/top-arguments).
        // Fractional 0 < TopClause.Count < 1 (e.g. TOP 0.5) is valid and yields 0 rows.
        TopClause? boundTop = _bound.Top;
        bool topPercent = boundTop?.Percent ?? Metadata.TopPercent;
        double rawCount = boundTop?.Count ?? Metadata.TopCount;
        if (rawCount <= 0 || (topPercent && rawCount > 100))
        {
            failure = SqlFailure.Ace(SqlPhase.Open, 3141, SqlParser.SelectSyntaxError);
            return false;
        }

        if (!_child.Open(context, out failure))
        {
            return false;
        }

        if (_coveringPhysicalToSlot is not null && _table is not null && !_bound.Grouped)
        {
            _coveringCursor = new CoveringTupleRecordCursor(_table, _coveringPhysicalToSlot);
        }
        else if (_table is not null && !_bound.Grouped)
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

        bool hasOrder = _bound.Order.Count > 0;
        bool withTies = Metadata.TopWithTies || hasOrder;

        // Mode 1: Non-PERCENT fractional TOP < 1 (e.g. TOP 0.5 -> Floor = 0 rows).
        if (!topPercent && (long)Math.Floor(rawCount) <= 0)
        {
            _bufferedRows = [];
            _opened = true;
            context.MarkOperatorExecuted(Metadata.OperatorId);
            return true;
        }

        // Mode 2: Unordered TOP k OR sort-eliminated ordered TOP k -> O(1)-memory streaming!
        if (!topPercent && (!hasOrder || Metadata.SortEliminated))
        {
            _streamingMode = true;
            _streamLimit = (long)Math.Floor(rawCount);
            _streamEmitted = 0;
            _streamWithTies = hasOrder && withTies;
            if (_streamWithTies)
            {
                SqlKeyColumnSpec[] specs = Family2ExecutionHelpers.BuildOrderKeySpecs(_bound);
                _streamTieComparer = new SqlKeyComparer(_bound.Context.DatabaseOrder, specs, useCompositeIndexKeys: false);
                _streamProbeKeys = new NativeVariant[_bound.Order.Count];
            }
            _opened = true;
            context.MarkOperatorExecuted(Metadata.OperatorId);
            return true;
        }

        // Mode 3: TOP p PERCENT -> collect rows (child is already sorted when ordered), compute Ceiling(N * p / 100), cut with ties!
        if (topPercent)
        {
            if (!ExecuteStandalonePercent(context, rawCount, hasOrder && withTies, out failure))
            {
                ResetExecutionState();
                return false;
            }
            _opened = true;
            context.MarkOperatorExecuted(Metadata.OperatorId);
            return true;
        }

        // Mode 4: Ordered TOP k via O(N log k) tie-preserving TopNHeapOp!
        int k = (int)Math.Min(int.MaxValue, (long)Math.Floor(rawCount));
        if (!ExecuteStandaloneHeap(context, k, out failure))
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
            failure = SqlFailure.Open(SqlPhase.Fetch, "InvalidState", "TopNHeapOperator has not been opened.");
            return PullStatus.Failure;
        }

        if (_streamingMode)
        {
            return PullStreamingNext(context, out row, out failure);
        }

        if (_bufferedRows is null || _bufferedPos >= _bufferedRows.Count)
        {
            row = default;
            return PullStatus.End;
        }

        row = _bufferedRows[_bufferedPos];
        _bufferedRows[_bufferedPos] = default;
        _bufferedPos++;
        EmittedCount++;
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
    // Standalone Mode Helpers
    // =========================================================================

    private PullStatus PullStreamingNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        if (_streamDone)
        {
            row = default;
            return PullStatus.End;
        }

        if (_streamEmitted >= _streamLimit && !_streamWithTies)
        {
            _streamDone = true;
            row = default;
            return PullStatus.End;
        }

        PullStatus st = _child.PullNext(context, out row, out failure);
        if (st != PullStatus.Row)
        {
            _streamDone = true;
            return st;
        }

        AcceptedCount++;
        if (!_streamWithTies)
        {
            _streamEmitted++;
            EmittedCount++;
            return PullStatus.Row;
        }

        if (_streamEmitted < _streamLimit)
        {
            _streamEmitted++;
            if (_streamEmitted == _streamLimit)
            {
                _streamCutoffKeys = new NativeVariant[_bound.Order.Count];
                if (!EvaluateStandaloneOrderKeys(row, _streamCutoffKeys, out failure))
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(_streamCutoffKeys, _streamCutoffKeys.Length);
                    _streamCutoffKeys = null;
                    _streamDone = true;
                    return PullStatus.Failure;
                }
            }
            EmittedCount++;
            return PullStatus.Row;
        }

        // Beyond limit: emit only while keys match cutoff key (WITH TIES).
        if (!EvaluateStandaloneOrderKeys(row, _streamProbeKeys!, out failure))
        {
            ReleasePhysicalRowValues(ref row);
            _streamDone = true;
            return PullStatus.Failure;
        }
        bool eqOk = _streamTieComparer!.TryAreSqlKeysEqual(_streamCutoffKeys!, _streamProbeKeys!, out bool tied, out failure);
        Family2ExecutionHelpers.ClearProbe(_streamProbeKeys!, _streamProbeKeys!.Length);
        if (!eqOk)
        {
            ReleasePhysicalRowValues(ref row);
            _streamDone = true;
            return PullStatus.Failure;
        }
        if (tied)
        {
            ExpandedTies = true;
            _streamEmitted++;
            EmittedCount++;
            return PullStatus.Row;
        }

        ReleasePhysicalRowValues(ref row);
        _streamDone = true;
        row = default;
        return PullStatus.End;
    }

    private bool ExecuteStandaloneHeap(PhysicalExecutionContext context, int k, out SqlFailure? failure)
    {
        failure = null;
        int keyCount = _bound.Order.Count;
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildOrderKeySpecs(_bound);
        var comparer = new SqlKeyComparer(_bound.Context.DatabaseOrder, keySpecs, useCompositeIndexKeys: false);
        int tieSign = Metadata.Contract.TieOrder == TieOrderPolicy.ReverseStorageTies ? -1 : 1;

        using var heap = new TopNHeapOp(
            comparer,
            k,
            context.Budget,
            context.TempStore,
            context.ExecutionOptions,
            tieSign: tieSign,
            tracker: context.Tracker,
            operatorId: Metadata.OperatorId,
            cancellation: context.CancellationToken);

        var keyRow = new NativeVariant[keyCount];
        NativeVariant[]? payloadRow = null;
        int valWidth = _childMaterializesValues ? _materializedWidth : 0;
        bool hasMatValues = valWidth > 0;
        long seq = 0;

        while (true)
        {
            PullStatus st = _child.PullNext(context, out PhysicalRow row, out failure);
            if (st == PullStatus.Failure)
            {
                return false;
            }
            if (st == PullStatus.End)
            {
                break;
            }

            if (payloadRow is null)
            {
                if (valWidth == 0 && row.MaterializedValues is { Length: > 0 } mv)
                {
                    valWidth = mv.Length;
                    hasMatValues = true;
                }
                payloadRow = new NativeVariant[Family2ExecutionHelpers.PhysicalRowPayloadHeaderCells + valWidth];
            }

            if (!EvaluateStandaloneOrderKeys(row, keyRow, out failure))
            {
                ReleasePhysicalRowValues(ref row);
                Family2ExecutionHelpers.ClearProbe(keyRow, keyCount);
                return false;
            }

            Family2ExecutionHelpers.PackPhysicalRowPayload(row, valWidth, payloadRow, out _);
            bool added = heap.TryAdd(keyRow, payloadRow, orderToken: seq, provenanceHandle: (uint)seq, out failure);
            Family2ExecutionHelpers.ClearProbe(keyRow, keyCount);
            Family2ExecutionHelpers.ClearProbe(payloadRow, payloadRow.Length);
            ReleasePhysicalRowValues(ref row);
            if (!added)
            {
                return false;
            }
            seq++;
        }

        var drained = new List<PhysicalRow>(Math.Min((int)Math.Min(seq, int.MaxValue), k + 8));
        bool ok = heap.TryDrain(rec =>
        {
            drained.Add(Family2ExecutionHelpers.UnpackPhysicalRowPayload(
                rec.PayloadCells,
                valWidth,
                rec.OrderToken,
                hasMatValues));
            return null;
        }, out failure);
        if (!ok)
        {
            ClearPhysicalRowList(drained);
            return false;
        }

        DidSpill = heap.DidSpill;
        AcceptedCount = heap.AcceptedCount;
        ExpandedTies = drained.Count > k;
        _bufferedRows = drained;
        _bufferedPos = 0;

        if (context.TryCounters(Metadata.OperatorId) is { } cnt)
        {
            cnt.RecordPeakOwnerBytes(context.Budget.PeakOrdinaryUsedBytes);
        }
        return true;
    }

    private bool ExecuteStandalonePercent(PhysicalExecutionContext context, double percent, bool withTies, out SqlFailure? failure)
    {
        failure = null;
        var all = new List<PhysicalRow>();
        while (true)
        {
            PullStatus st = _child.PullNext(context, out PhysicalRow row, out failure);
            if (st == PullStatus.Failure)
            {
                ClearPhysicalRowList(all);
                return false;
            }
            if (st == PullStatus.End)
            {
                break;
            }
            all.Add(row);
        }

        AcceptedCount = all.Count;
        long limit = (long)Math.Ceiling(all.Count * percent / 100.0);
        if (limit >= all.Count)
        {
            _bufferedRows = all;
            return true;
        }
        if (limit <= 0)
        {
            ClearPhysicalRowList(all);
            _bufferedRows = [];
            return true;
        }

        int end = (int)limit;
        if (withTies && _bound.Order.Count > 0)
        {
            SqlKeyColumnSpec[] specs = Family2ExecutionHelpers.BuildOrderKeySpecs(_bound);
            var comparer = new SqlKeyComparer(_bound.Context.DatabaseOrder, specs, useCompositeIndexKeys: false);
            int k = _bound.Order.Count;
            var cutoffKeys = new NativeVariant[k];
            var nextKeys = new NativeVariant[k];
            try
            {
                if (!EvaluateStandaloneOrderKeys(all[end - 1], cutoffKeys, out failure))
                {
                    ClearPhysicalRowList(all);
                    return false;
                }
                while (end < all.Count)
                {
                    if (!EvaluateStandaloneOrderKeys(all[end], nextKeys, out failure))
                    {
                        ClearPhysicalRowList(all);
                        return false;
                    }
                    bool eqOk = comparer.TryAreSqlKeysEqual(cutoffKeys, nextKeys, out bool tied, out failure);
                    Family2ExecutionHelpers.ClearProbe(nextKeys, k);
                    if (!eqOk)
                    {
                        ClearPhysicalRowList(all);
                        return false;
                    }
                    if (!tied)
                    {
                        break;
                    }
                    end++;
                }
            }
            finally
            {
                Family2ExecutionHelpers.ClearProbe(cutoffKeys, k);
                Family2ExecutionHelpers.ClearProbe(nextKeys, k);
            }
            if (end > (int)limit)
            {
                ExpandedTies = true;
            }
        }

        for (int i = end; i < all.Count; i++)
        {
            PhysicalRow extra = all[i];
            ReleasePhysicalRowValues(ref extra);
        }
        all.RemoveRange(end, all.Count - end);
        _bufferedRows = all;
        return true;
    }

    private bool EvaluateStandaloneOrderKeys(in PhysicalRow row, NativeVariant[] dest, out SqlFailure? failure)
    {
        failure = null;
        if (_coveringCursor is not null)
        {
            _coveringCursor.BindValues(row.MaterializedValues);
            _evalRow!.BindReader(_coveringCursor);
        }
        else if (_activeReader is not null && row.PrimaryRowId != default)
        {
            _activeReader.Position(row.PrimaryRowId);
        }
        if (_childCarriesComplexSlots)
        {
            _evalRow!.BindComplex(row.MaterializedValues, row.MaterializedFlags);
        }
        else if (row.MaterializedValues is not null)
        {
            _evalRow!.BindTuple(row.MaterializedValues, row.MaterializedFlags);
        }

        int k = _bound.Order.Count;
        for (int j = 0; j < k; j++)
        {
            OrderKey key = _bound.Order[j];
            NativeVariant kv;
            bool kvIsDt2 = false;
            if (!_bound.Grouped
                && !_childCarriesComplexSlots
                && _coveringCursor is null
                && row.MaterializedValues is { } matVals
                && key.OutputColumnIndex is int oc and >= 0
                && oc < matVals.Length)
            {
                kv = matVals[oc];
                if (row.MaterializedFlags is { } matFlags && oc < matFlags.Length)
                {
                    kvIsDt2 = (matFlags[oc] & ColumnSemanticFlags.ExtendedDateTime) != 0;
                }
            }
            else
            {
                _orderKeyEvaluators ??= new ExpressionEvaluator?[_bound.Order.Count];
                ExpressionEvaluator keyEval = _orderKeyEvaluators[j] ??= key.Program.CreateEvaluator();
                if (!keyEval.Evaluate(_evalRow!))
                {
                    Family2ExecutionHelpers.ClearProbe(dest, j);
                    failure = SqlFailure.Of(keyEval.LastFailure!, SqlPhase.Open, _bound.Source, 0, _bound.Source.Length);
                    return false;
                }
                kv = keyEval.Value;
                kvIsDt2 = keyEval.ValueIsExtendedDateTime;
            }
            if (key.CoerceToText && kv.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (kvIsDt2 || kv.Vt != (ushort)VarType.Bstr))
            {
                if (!SelectProjectionCoercer.TryProjectValue(kv, 10, _bound.Context, SqlPhase.Open, out NativeVariant asText, out failure, kvIsDt2))
                {
                    Family2ExecutionHelpers.ClearProbe(dest, j);
                    failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY text coercion failed");
                    return false;
                }
                dest[j] = asText;
            }
            else
            {
                dest[j] = SelectValues.Copy(kv);
            }
        }
        return true;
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

    private static void ClearPhysicalRowList(List<PhysicalRow>? list)
    {
        if (list is null)
        {
            return;
        }
        for (int i = 0; i < list.Count; i++)
        {
            PhysicalRow r = list[i];
            ReleasePhysicalRowValues(ref r);
        }
        list.Clear();
    }

    private ExpressionEvaluator?[]? _orderKeyEvaluators;

    private void ResetExecutionState()
    {
        SelectProjectionCoercer.DisposeEvaluators(_orderKeyEvaluators);
        _orderKeyEvaluators = null;
        ClearPhysicalRowList(_bufferedRows);
        _bufferedRows = null;
        _bufferedPos = 0;

        if (_streamCutoffKeys is not null)
        {
            Family2ExecutionHelpers.ClearProbe(_streamCutoffKeys, _streamCutoffKeys.Length);
            _streamCutoffKeys = null;
        }
        if (_streamProbeKeys is not null)
        {
            Family2ExecutionHelpers.ClearProbe(_streamProbeKeys, _streamProbeKeys.Length);
            _streamProbeKeys = null;
        }
        _streamTieComparer = null;
        _streamingMode = false;
        _streamLimit = 0;
        _streamEmitted = 0;
        _streamWithTies = false;
        _streamDone = false;

        _ownedReader?.Dispose();
        _ownedReader = null;
        _activeReader = null;
        _coveringCursor = null;
        _evalRow = null;

        DidSpill = false;
        ExpandedTies = false;
        AcceptedCount = 0;
        EmittedCount = 0;
        _opened = false;
    }

    // =========================================================================
    // Cursor-Host Live Cutover (Replaces SelectCursor.SpilledTopNHeap & Cut)
    // =========================================================================

    /// <summary>
    /// Executes bounded <c>TOP k ORDER BY</c> for <see cref="SelectCursor"/> via <see cref="TopNHeapOp"/> in
    /// <c>O(N log k)</c> time and <c>O(k + cutoff_ties)</c> memory while preserving exact Access <c>WITH TIES</c>
    /// semantics and spilling cleanly on tie overflow (Book v1.3 II-11 §§12, 18, 33, <c>T-SQL-35</c>, Wave R6).
    /// </summary>
    internal static List<ResultRow>? ExecuteForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> rows,
        int topK,
        SqlKeyColumnSpec[] keySpecs,
        int sortTieSign,
        SortOp.TieDisposition disposition,
        string? tieOpen,
        out bool allOrderKeysEqual,
        out SqlFailure? failure)
    {
        failure = null;
        allOrderKeysEqual = false;
        BoundSelect plan = host.Plan;
        int k = plan.Order.Count;
        var comparer = new SqlKeyComparer(plan.Context.DatabaseOrder, keySpecs, useCompositeIndexKeys: false);
        SqlExecutionBudget budget = host.GetSpillBudget();
        using var heap = new TopNHeapOp(
            comparer,
            topK,
            budget,
            host.ExecutionOptions?.TempStore,
            host.ExecutionOptions,
            tieSign: sortTieSign,
            tracker: host.ExecutionOptions?.PlanTracker,
            operatorId: host.ExecutionOptions?.SortOperatorId ?? 1,
            cancellation: host.CancellationToken);

        var keyRow = new NativeVariant[k];
        var payloadRow = new NativeVariant[4];
        NativeVariant[]? firstKeyRow = null;
        bool allEqualToFirst = true;
        var orderKeyEvals = new ExpressionEvaluator?[k];

        try
        {
            for (int i = 0; i < rows.Count; i++)
            {
                ResultRow row = rows[i];
                host.Stand(row);
                for (int j = 0; j < k; j++)
                {
                    OrderKey key = plan.Order[j];
                    int oc = key.OutputColumnIndex;
                    int reusedPrior = -1;
                    if (oc >= 0)
                    {
                        for (int prev = 0; prev < j; prev++)
                        {
                            if (plan.Order[prev].OutputColumnIndex == oc && plan.Order[prev].CoerceToText == key.CoerceToText)
                            {
                                reusedPrior = prev;
                                break;
                            }
                        }
                    }
                    if (reusedPrior >= 0)
                    {
                        keyRow[j] = SelectValues.Copy(keyRow[reusedPrior]);
                        continue;
                    }
                    NativeVariant kv;
                    bool kvIsDt2 = false;
                    if (oc >= 0 && oc < host.Constants.Length && host.Constants[oc].Vt != (ushort)VarType.Empty)
                    {
                        kv = host.Constants[oc];
                    }
                    else
                    {
                        ExpressionEvaluator keyEval = orderKeyEvals[j] ??= key.Program.CreateEvaluator();
                        if (!keyEval.Evaluate(host))
                        {
                            Family2ExecutionHelpers.ClearProbe(keyRow, j);
                            failure = host.At(keyEval.LastFailure!);
                            return null;
                        }
                        kv = keyEval.Value;
                        kvIsDt2 = keyEval.ValueIsExtendedDateTime;
                    }
                    if (kvIsDt2 && !key.CoerceToText
                        && ((oc >= 0 && oc < plan.ColumnList.Count && plan.ColumnList[oc].IsDomainFunctionCall)
                            || key.Program.UsesDomainFunctions))
                    {
                        Family2ExecutionHelpers.ClearProbe(keyRow, j);
                        failure = SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.ExtendedDateTimeProjection",
                            "ORDER BY over a DATETIME2 domain-function expression is not recorded");
                        return null;
                    }
                    if (key.CoerceToText && kv.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (kvIsDt2 || kv.Vt != (ushort)VarType.Bstr))
                    {
                        if (!SelectProjectionCoercer.TryProjectValue(kv, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, kvIsDt2))
                        {
                            Family2ExecutionHelpers.ClearProbe(keyRow, j);
                            failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY text coercion failed");
                            return null;
                        }
                        keyRow[j] = asText;
                    }
                    else
                    {
                        keyRow[j] = SelectValues.Copy(kv);
                    }
                }

                if (disposition != SortOp.TieDisposition.StorageOrder && allEqualToFirst)
                {
                    if (firstKeyRow is null)
                    {
                        firstKeyRow = new NativeVariant[k];
                        for (int j = 0; j < k; j++)
                        {
                            firstKeyRow[j] = SelectValues.Copy(keyRow[j]);
                        }
                    }
                    else
                    {
                        if (!comparer.TryAreSqlKeysEqual(firstKeyRow, keyRow, out bool eq, out failure))
                        {
                            Family2ExecutionHelpers.ClearProbe(keyRow, k);
                            return null;
                        }
                        if (!eq)
                        {
                            allEqualToFirst = false;
                        }
                    }
                }

                Family2ExecutionHelpers.PackResultRow(row, payloadRow);
                if (!heap.TryAdd(keyRow, payloadRow, orderToken: i, provenanceHandle: (uint)i, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(keyRow, k);
                    return null;
                }
                Family2ExecutionHelpers.ClearProbe(keyRow, k);
            }

            if (disposition == SortOp.TieDisposition.AceQuicksortOrRefuse)
            {
                if (allEqualToFirst)
                {
                    allOrderKeysEqual = true;
                    int[] order = new int[rows.Count];
                    for (int i = 0; i < order.Length; i++)
                    {
                        order[i] = i;
                    }
                    bool unusedRefused = false;
                    SortOp.ApplyAceQuicksort(order, static (int _, int _, ref bool _) => 0, ref unusedRefused);
                    return SortOp.ReorderRows(rows, order);
                }
                tieOpen ??= "a spilled external merge sort of >= 16 rows with distinct ORDER BY keys uses an unrecorded tie permutation";
            }

            var sorted = new List<ResultRow>(Math.Min(rows.Count, topK + 8));
            NativeVariant[]? prevKeys = null;
            int runStart = 0;
            int runLen = 0;
            string? runReason = tieOpen is not null ? $"{tieOpen} (qualified.md R-SORT-3 tie order)" : null;

            try
            {
                bool drainedOk = heap.TryDrain(rec =>
                {
                    int outIdx = sorted.Count;
                    sorted.Add(Family2ExecutionHelpers.UnpackResultRow(rec.PayloadCells, outIdx));
                    if (runReason is not null)
                    {
                        if (prevKeys is null)
                        {
                            prevKeys = new NativeVariant[k];
                            for (int j = 0; j < k; j++)
                            {
                                prevKeys[j] = SelectValues.Copy(rec.KeyCells[j]);
                            }
                            runStart = 0;
                            runLen = 1;
                        }
                        else
                        {
                            if (!comparer.TryAreSqlKeysEqual(prevKeys, rec.KeyCells, out bool sameKey, out SqlFailure? eqFail))
                            {
                                return eqFail;
                            }
                            if (sameKey)
                            {
                                runLen++;
                            }
                            else
                            {
                                if (runLen > 1)
                                {
                                    host.AddUndecidedRun(runStart, runLen, runReason);
                                }
                                Family2ExecutionHelpers.ClearProbe(prevKeys, k);
                                for (int j = 0; j < k; j++)
                                {
                                    prevKeys[j] = SelectValues.Copy(rec.KeyCells[j]);
                                }
                                runStart = outIdx;
                                runLen = 1;
                            }
                        }
                    }
                    return null;
                }, out failure);

                if (!drainedOk)
                {
                    return null;
                }
                if (runReason is not null && runLen > 1)
                {
                    host.AddUndecidedRun(runStart, runLen, runReason);
                }
            }
            finally
            {
                if (prevKeys is not null)
                {
                    Family2ExecutionHelpers.ClearProbe(prevKeys, k);
                }
            }

            if (heap.DidSpill)
            {
                host.RecordSpill(PlanOperatorKind.Sort, 1, budget.PeakOrdinaryUsedBytes);
            }

            if (host.ExecutionOptions?.PlanTracker is { } sortTracker)
            {
                int sortOp = host.ExecutionOptions.SortOperatorId;
                sortTracker.MarkOperatorExecuted(sortOp);
                sortTracker.CountersFor(sortOp).RecordPeakOwnerBytes(budget.PeakOrdinaryUsedBytes);
            }

            return sorted;
        }
        finally
        {
            SelectProjectionCoercer.DisposeEvaluators(orderKeyEvals);
            if (firstKeyRow is not null)
            {
                Family2ExecutionHelpers.ClearProbe(firstKeyRow, k);
            }
        }
    }

    /// <summary>
    /// TOP n or n PERCENT slice for <see cref="SelectCursor"/> (replaces <c>SelectCursor.Preparer.Cut</c>;
    /// qualified.md <c>R-SQL-3 SQL-TOP</c>).
    /// </summary>
    internal static List<ResultRow> CutForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> rows,
        TopClause top,
        SortOp.CursorSortResult? sortResult)
    {
        long count = Family2ExecutionHelpers.ComputeTopCount(top, rows.Count);
        if (count >= rows.Count)
        {
            return rows;
        }
        if (host.Plan.Order.Count == 0)
        {
            int limit = (int)Math.Max(0, count);
            host.ClampUndecidedRuns(limit);
            return limit == 0 ? [] : rows.GetRange(0, limit);
        }
        if (sortResult is { TopAlreadyCut: true })
        {
            if (rows.Count > (int)count)
            {
                host.TopExpandedTies = true;
            }
            host.RemoveUndecidedRunsFrom(rows.Count);
            return rows;
        }
        if (count <= 0)
        {
            host.ClearUndecidedRuns();
            return [];
        }
        if (sortResult is { AllOrderKeysEqual: true })
        {
            if (rows.Count > (int)count)
            {
                host.TopExpandedTies = true;
            }
            return rows;
        }

        int end = (int)count;
        if (sortResult is not null)
        {
            while (end < rows.Count && sortResult.AreSortedRowsTied(end - 1, end))
            {
                end++;
            }
        }
        if (end > (int)count)
        {
            host.TopExpandedTies = true;
        }
        // SQL-TOP: evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb (3366f553c4.a1) and
        // r-def-cursor-dao/pos-query-top show TOP N WITH TIES uses Snapshot tie order (<= 15 reverse;
        // >= 16 all-equal quicksort permutation), even for Dynaset; any remaining undecided runs from
        // SortOp (joins, unions, DISTINCT, > 15 multi-key) stay recorded on 0..end only.
        host.RemoveUndecidedRunsFrom(end);
        return rows.GetRange(0, end);
    }
}
