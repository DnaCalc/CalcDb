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
/// Unified resident + spillable (<see cref="SpillableHashDistinct"/>) physical <c>DISTINCT</c> / <c>DISTINCTROW</c>
/// operator implementing <see cref="IPhysicalOperator"/> (Book v1.3 II-11 §§3.1, 14, 20, 33, <c>SQL-EQ</c>,
/// <c>R-SQL-3 SQL-DR</c>, <c>RC66-AD-07</c>, Master Plan §§5.3–5.4, Wave R6).
/// <para>
/// Honors <see cref="SemanticContract.RepresentativeSpelling"/> (<see cref="RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative"/>
/// via <see cref="SortOp.ApplyAceQuicksort"/> when resident vs <see cref="RepresentativeSpellingPolicy.AnyInputRepresentative"/>
/// via <c>O(N)</c> hash deduplication), direct Memo <c>&gt; 255</c> ACE <c>3163</c>/<c>3049</c> overflow,
/// <c>DISTINCTROW</c> provenance, and <see cref="SqlExecutionOptions.OnDemandSpillOnly"/> overflow-only spilling.
/// </para>
/// </summary>
public sealed class HashDistinctOp : IPhysicalOperator
{
    private const long ResidentDistinctRowOverheadBytes = 48;

    private readonly IPhysicalOperator _child;
    private readonly BoundSelect _bound;
    private readonly TableDefinition? _table;
    private readonly RowReader? _externalReader;
    private readonly int?[]? _effectiveFieldTypes;
    private readonly bool _childCarriesComplexSlots;
    private readonly bool _childMaterializesValues;
    private readonly int _materializedWidth;

    private RowReader? _ownedReader;
    private RowReader? _activeReader;
    private OperatorExpressionRow? _evalRow;

    // Standalone resident output (used when RecordedAceQuicksortRepresentative fits in budget)
    private List<PhysicalRow>? _residentOutput;
    private int _residentPos;

    // Standalone hash / spill state (used for AnyInputRepresentative or overflow/forced spill)
    private SpillableHashDistinct? _hashDistinct;
    private HashDrainCursor? _drainCursor;
    private bool _spilledHasValues;
    private int _spilledValueWidth;
    private bool _distinctRowPassThrough;

    private bool _opened;
    private bool _disposed;

    public HashDistinctOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        BoundSelect bound,
        TableDefinition? table = null,
        RowReader? sharedReader = null,
        int?[]? effectiveFieldTypes = null,
        bool childCarriesComplexSlots = false,
        bool childMaterializesValues = false,
        int materializedWidth = 0)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(bound);
        Metadata = metadata;
        _child = child;
        _bound = bound;
        _table = table;
        _externalReader = sharedReader;
        _effectiveFieldTypes = effectiveFieldTypes;
        _childCarriesComplexSlots = childCarriesComplexSlots;
        _childMaterializesValues = childMaterializesValues;
        _materializedWidth = materializedWidth;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool DidSpill { get; private set; }

    public long InputRowCount { get; private set; }

    public long DistinctRowCount { get; private set; }

    public long HashCollisionCount { get; private set; }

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

        // R-SQL-3 SQL-DR: single-table SELECT DISTINCTROW never deduplicates by projected values (each base row
        // already has a distinct underlying row identity); multi-table DISTINCTROW requires row-tuple provenance.
        if (_bound.Predicate == SelectPredicate.DistinctRow)
        {
            if (_bound.Sources.Count == 1 && _bound.Tree is null && _bound.Sources[0].Subquery is null)
            {
                _distinctRowPassThrough = true;
                _opened = true;
                context.MarkOperatorExecuted(Metadata.OperatorId);
                return true;
            }
            failure = SqlFailure.Open(
                SqlPhase.Open,
                "NotModelled.DistinctRowMultiTable",
                "standalone HashDistinctOp does not support multi-table DISTINCTROW without row provenance");
            return false;
        }

        if (_table is not null && !_childMaterializesValues)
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
        _evalRow.BindReader(_activeReader);

        int width = _bound.ColumnList.Count;
        if (width == 0)
        {
            _residentOutput = [];
            PullStatus st = _child.PullNext(context, out PhysicalRow first, out failure);
            if (st == PullStatus.Failure)
            {
                ResetExecutionState();
                return false;
            }
            if (st == PullStatus.Row)
            {
                _residentOutput.Add(first);
                InputRowCount = 1;
                DistinctRowCount = 1;
            }
            _opened = true;
            context.MarkOperatorExecuted(Metadata.OperatorId);
            return true;
        }

        bool forceSpill = context.ExecutionOptions is { OnDemandSpillOnly: false } opts
            && (opts.Budget is not null || opts.TempStore is not null);
        bool preserveAceQuicksortSpelling = Metadata.Contract.RepresentativeSpelling == RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative
            && !forceSpill;

        if (preserveAceQuicksortSpelling)
        {
            if (!ExecuteStandaloneResidentAceQuicksort(context, width, out failure))
            {
                ResetExecutionState();
                return false;
            }
            _opened = true;
            context.MarkOperatorExecuted(Metadata.OperatorId);
            return true;
        }

        if (!ExecuteStandaloneHash(context, width, preloadedRows: null, preloadedKeys: null, pendingRow: default, hasPendingRow: false, pendingKey: null, out failure))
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
            failure = SqlFailure.Open(SqlPhase.Fetch, "InvalidState", "HashDistinctOp has not been opened.");
            return PullStatus.Failure;
        }

        if (_distinctRowPassThrough)
        {
            PullStatus passthrough = _child.PullNext(context, out row, out failure);
            if (passthrough == PullStatus.Row)
            {
                InputRowCount++;
                DistinctRowCount++;
            }
            return passthrough;
        }

        if (_drainCursor is not null)
        {
            if (!_drainCursor.TryNext(out SortSpillRecord rec, out failure))
            {
                row = default;
                return failure is not null ? PullStatus.Failure : PullStatus.End;
            }
            using (rec)
            {
                row = Family2ExecutionHelpers.UnpackPhysicalRowPayload(
                    rec.PayloadCells,
                    _spilledValueWidth,
                    rec.OrderToken,
                    _spilledHasValues);
                DistinctRowCount++;
                return PullStatus.Row;
            }
        }

        if (_residentOutput is null || _residentPos >= _residentOutput.Count)
        {
            row = default;
            return PullStatus.End;
        }

        row = _residentOutput[_residentPos];
        _residentOutput[_residentPos] = default;
        _residentPos++;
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
    // Standalone Resident + Hash/Spill Execution
    // =========================================================================

    private bool ExecuteStandaloneResidentAceQuicksort(PhysicalExecutionContext context, int width, out SqlFailure? failure)
    {
        failure = null;
        var rows = new List<PhysicalRow>();
        var values = new List<NativeVariant>();
        var leases = new List<BudgetLease>();
        var probe = new NativeVariant[width];
        bool trackBudget = context.ExecutionOptions?.Budget is not null;

        void ReleaseLeases()
        {
            for (int i = 0; i < leases.Count; i++)
            {
                BudgetLease l = leases[i];
                context.Budget.Release(ref l);
            }
            leases.Clear();
        }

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
                if (!EvaluateStandaloneDistinctKeys(row, width, probe, isDerivedOrSubquery: context.IsSubquery, out failure))
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(probe, width);
                    return false;
                }

                long rowBytes = ResidentDistinctRowOverheadBytes + TempRecordCodec.EstimateOwnedBytes(probe);
                if (row.MaterializedValues is { Length: > 0 } mv)
                {
                    rowBytes += TempRecordCodec.EstimateOwnedBytes(mv);
                }

                BudgetLease lease = default;
                if (trackBudget && !context.Budget.TryReserve(BudgetAccount.OperatorState, rowBytes, out lease))
                {
                    // Budget overflow: release resident leases and hand off all prior + pending + remaining rows
                    // to SpillableHashDistinct!
                    ReleaseLeases();
                    bool spilledOk = ExecuteStandaloneHash(
                        context,
                        width,
                        rows,
                        values,
                        row,
                        hasPendingRow: true,
                        probe,
                        out failure);
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(probe, width);
                    return spilledOk;
                }

                rows.Add(row);
                for (int c = 0; c < width; c++)
                {
                    values.Add(probe[c]);
                    probe[c] = default;
                }
                if (trackBudget)
                {
                    leases.Add(lease);
                }
            }

            if (rows.Count == 0)
            {
                _residentOutput = [];
                return true;
            }

            int[] order = new int[rows.Count];
            for (int i = 0; i < order.Length; i++)
            {
                order[i] = i;
            }
            bool refused = false;
            SortOp.ApplyAceQuicksort(
                order,
                (int x, int y, ref bool r) =>
                {
                    int c = CompareTuple(_bound, values, x * width, y * width, width, out bool cr);
                    r |= cr;
                    return c;
                },
                ref refused);
            if (refused)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "DISTINCT over values the relational order does not rank");
                return false;
            }

            var output = new List<PhysicalRow>();
            for (int start = 0; start < order.Length;)
            {
                int end = start + 1;
                int firstIdx = order[start];
                while (end < order.Length && CompareTuple(_bound, values, firstIdx * width, order[end] * width, width, out _) == 0)
                {
                    end++;
                }
                int winnerIdx = order[end - 1];
                output.Add(rows[winnerIdx]);
                rows[winnerIdx] = default;
                start = end;
            }

            _residentOutput = output;
            DistinctRowCount = output.Count;
            if (context.TryCounters(Metadata.OperatorId) is { } cnt)
            {
                cnt.RecordPeakOwnerBytes(context.Budget.PeakOrdinaryUsedBytes);
            }
            return true;
        }
        finally
        {
            ReleaseLeases();
            Family2ExecutionHelpers.ClearProbe(probe, width);
            Family2ExecutionHelpers.ClearSlots(values);
            ClearPhysicalRowList(rows);
        }
    }

    private bool ExecuteStandaloneHash(
        PhysicalExecutionContext context,
        int width,
        List<PhysicalRow>? preloadedRows,
        List<NativeVariant>? preloadedKeys,
        PhysicalRow pendingRow,
        bool hasPendingRow,
        NativeVariant[]? pendingKey,
        out SqlFailure? failure)
    {
        failure = null;
        int valWidth = _childMaterializesValues ? _materializedWidth : 0;
        if (valWidth == 0 && preloadedRows is { Count: > 0 } && preloadedRows[0].MaterializedValues is { Length: > 0 } firstVals)
        {
            valWidth = firstVals.Length;
        }
        else if (valWidth == 0 && hasPendingRow && pendingRow.MaterializedValues is { Length: > 0 } pendVals)
        {
            valWidth = pendVals.Length;
        }

        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildResultColumnKeySpecs(_bound, width);
        var comparer = new SqlKeyComparer(_bound.Context.DatabaseOrder, keySpecs);

        SpillableHashDistinct? distinct = null;
        NativeVariant[]? payloadRow = null;
        var probe = new NativeVariant[width];
        bool hasMatValues = valWidth > 0;
        long seq = 0;

        SpillableHashDistinct EnsureDistinct(int payloadValWidth)
        {
            if (distinct is not null)
            {
                return distinct;
            }
            valWidth = payloadValWidth;
            hasMatValues = payloadValWidth > 0;
            payloadRow = new NativeVariant[Family2ExecutionHelpers.PhysicalRowPayloadHeaderCells + payloadValWidth];
            distinct = new SpillableHashDistinct(
                comparer,
                keyCount: width,
                payloadCount: Family2ExecutionHelpers.PhysicalRowPayloadHeaderCells + payloadValWidth,
                context.Budget,
                context.TempStore,
                context.ExecutionOptions,
                keySpecs: keySpecs,
                cancellation: context.CancellationToken);
            return distinct;
        }

        bool InsertOne(in PhysicalRow r, ReadOnlySpan<NativeVariant> keyCells, out SqlFailure? insFail)
        {
            int w = valWidth > 0 ? valWidth : (r.MaterializedValues?.Length ?? 0);
            SpillableHashDistinct active = EnsureDistinct(w);
            Family2ExecutionHelpers.PackPhysicalRowPayload(r, valWidth, payloadRow!, out _);
            bool ok = active.TryInsert(keyCells, payloadRow!, orderToken: seq, provenanceHandle: (uint)seq, out _, out insFail);
            Family2ExecutionHelpers.ClearProbe(payloadRow!, payloadRow!.Length);
            seq++;
            return ok;
        }

        try
        {
            if (preloadedRows is not null && preloadedKeys is not null)
            {
                ReadOnlySpan<NativeVariant> pkSpan = CollectionsMarshal.AsSpan(preloadedKeys);
                for (int i = 0; i < preloadedRows.Count; i++)
                {
                    if (!InsertOne(preloadedRows[i], pkSpan.Slice(i * width, width), out failure))
                    {
                        distinct?.Dispose();
                        return false;
                    }
                }
            }

            if (hasPendingRow && pendingKey is not null)
            {
                if (!InsertOne(pendingRow, pendingKey, out failure))
                {
                    distinct?.Dispose();
                    return false;
                }
            }

            while (true)
            {
                PullStatus st = _child.PullNext(context, out PhysicalRow row, out failure);
                if (st == PullStatus.Failure)
                {
                    distinct?.Dispose();
                    return false;
                }
                if (st == PullStatus.End)
                {
                    break;
                }

                InputRowCount++;
                if (!EvaluateStandaloneDistinctKeys(row, width, probe, isDerivedOrSubquery: context.IsSubquery, out failure))
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(probe, width);
                    distinct?.Dispose();
                    return false;
                }
                bool inserted = InsertOne(row, probe, out failure);
                Family2ExecutionHelpers.ClearProbe(probe, width);
                ReleasePhysicalRowValues(ref row);
                if (!inserted)
                {
                    distinct?.Dispose();
                    return false;
                }
            }

            if (distinct is null)
            {
                _residentOutput = [];
                return true;
            }

            if (!distinct.TryDrainAscending(out HashDrainCursor? cursor, out failure))
            {
                distinct.Dispose();
                return false;
            }

            DidSpill = distinct.SpilledToContinuation;
            HashCollisionCount = distinct.HashCollisionCount;
            _hashDistinct = distinct;
            _drainCursor = cursor;
            _spilledHasValues = hasMatValues;
            _spilledValueWidth = valWidth;

            if (context.Tracker is { } tracker)
            {
                if (context.TryCounters(Metadata.OperatorId) is { } cnt)
                {
                    cnt.AddComparisonHashProbes(seq + distinct.HashCollisionCount);
                    cnt.RecordPeakOwnerBytes(context.Budget.PeakOrdinaryUsedBytes);
                }
                if (distinct.SpilledToContinuation)
                {
                    tracker.RecordContinuation(
                        PlanContinuationEventKind.HashStateTransferred,
                        Metadata.OperatorId,
                        oldSegmentId: "hash-distinct-resident",
                        newSegmentId: "hash-distinct-ordered-spill",
                        cause: "hash table exceeded ordinary budget or directory cap and transferred to ordered spill continuation",
                        acceptedSemanticFrontier: seq,
                        retainedInputReceipt: $"collisions={distinct.HashCollisionCount},rehashes={distinct.RehashCount}");
                }
            }
            return true;
        }
        catch
        {
            distinct?.Dispose();
            throw;
        }
    }

    private bool EvaluateStandaloneDistinctKeys(
        in PhysicalRow row,
        int width,
        NativeVariant[] dest,
        bool isDerivedOrSubquery,
        out SqlFailure? failure)
    {
        failure = null;
        if (row.MaterializedValues is { } matVals && !_childCarriesComplexSlots && matVals.Length >= width)
        {
            for (int c = 0; c < width; c++)
            {
                NativeVariant v = SelectValues.Copy(matVals[c]);
                if (CheckDirectMemoOverflow(_bound, c, v, isDerivedOrSubquery, out failure))
                {
                    SelectValues.Clear(ref v);
                    Family2ExecutionHelpers.ClearProbe(dest, c);
                    return false;
                }
                dest[c] = v;
            }
            return true;
        }

        if (_activeReader is not null && row.PrimaryRowId != default)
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

        _columnEvaluators ??= new SelectProjectionCoercer.ColumnEvaluatorSet(_bound.ColumnList);
        for (int c = 0; c < width; c++)
        {
            if (!Family2ExecutionHelpers.EvaluateStandaloneProjectedColumn(_bound, c, _effectiveFieldTypes, _evalRow!, _columnEvaluators, SqlPhase.Open, out NativeVariant v, out failure))
            {
                Family2ExecutionHelpers.ClearProbe(dest, c);
                return false;
            }
            if (CheckDirectMemoOverflow(_bound, c, v, isDerivedOrSubquery, out failure))
            {
                SelectValues.Clear(ref v);
                Family2ExecutionHelpers.ClearProbe(dest, c);
                return false;
            }
            dest[c] = v;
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

    private SelectProjectionCoercer.ColumnEvaluatorSet? _columnEvaluators;

    private void ResetExecutionState()
    {
        _columnEvaluators?.Dispose();
        _columnEvaluators = null;
        ClearPhysicalRowList(_residentOutput);
        _residentOutput = null;
        _residentPos = 0;

        _drainCursor?.Dispose();
        _drainCursor = null;
        _hashDistinct?.Dispose();
        _hashDistinct = null;
        _spilledHasValues = false;
        _spilledValueWidth = 0;
        _distinctRowPassThrough = false;

        _ownedReader?.Dispose();
        _ownedReader = null;
        _activeReader = null;
        _evalRow = null;

        DidSpill = false;
        InputRowCount = 0;
        DistinctRowCount = 0;
        HashCollisionCount = 0;
        _opened = false;
    }

    // =========================================================================
    // Cursor-Host Live Cutover (Replaces SelectCursor.Distinct / SpilledDistinct / DistinctDerivedMemo / DistinctRow)
    // =========================================================================

    /// <summary>
    /// Live cursor cutover entry point replacing <c>SelectCursor.Preparer.Distinct</c>,
    /// <c>SpilledDistinct</c>, and <c>DistinctDerivedMemo</c> (Master Plan §5.4, Wave R6).
    /// </summary>
    internal static List<ResultRow>? ExecuteForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> roots,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        if (plan.IsRecordedDerivedMemoDistinct)
        {
            return ExecuteDerivedMemoDistinctForCursor(host, roots, out failure);
        }

        bool isGeneralSingleTableSubqueryDistinct = host.IsSubquery
            && !host.Derived
            && plan.Tree is null
            && plan.Sources.Count == 1
            && plan.Sources[0].Subquery is null
            && !plan.Grouped
            && plan.ComplexExpansionList.Count == 0
            && Family2ExecutionHelpers.IsGeneralCollation(plan.Context.DatabaseOrder)
            && roots.Count <= 4096;

        if (plan.ColumnList.Count > 0
            && !isGeneralSingleTableSubqueryDistinct
            && host.ShouldSpillForEstimatedBytes((long)roots.Count * plan.ColumnList.Count * 48L))
        {
            return ExecuteSpilledForCursor(host, roots, out failure);
        }

        if (roots.Count == 0)
        {
            return [];
        }

        int n = plan.ColumnList.Count;
        if (n == 0)
        {
            return [roots[0] with { Index = 0 }];
        }

        var values = new List<NativeVariant>(roots.Count * n);
        var probe = new NativeVariant[n];
        var kept = new List<int>();
        bool isDerivedOrSubquery = host.Derived || host.IsDerivedTable || host.IsSubquery;
        try
        {
            for (int r = 0; r < roots.Count; r++)
            {
                host.Stand(roots[r]);
                for (int c = 0; c < n; c++)
                {
                    if (host.Constants[c].Vt != (ushort)VarType.Empty)
                    {
                        probe[c] = SelectValues.Copy(host.Constants[c]);
                        continue;
                    }
                    if (!host.EvaluateProjected(c, SqlPhase.Open, out NativeVariant v, out failure))
                    {
                        Family2ExecutionHelpers.ClearProbe(probe, c);
                        return null;
                    }
                    if (CheckDirectMemoOverflow(plan, c, v, isDerivedOrSubquery, out failure))
                    {
                        SelectValues.Clear(ref v);
                        Family2ExecutionHelpers.ClearProbe(probe, c);
                        return null;
                    }
                    probe[c] = v;
                }
                for (int c = 0; c < n; c++)
                {
                    values.Add(probe[c]);
                    probe[c] = default;
                }
            }

            int[] order = new int[roots.Count];
            for (int i = 0; i < order.Length; i++)
            {
                order[i] = i;
            }
            bool refused = false;
            SortOp.ApplyAceQuicksort(
                order,
                (int x, int y, ref bool r) =>
                {
                    int c = CompareTuple(plan, values, x * n, y * n, n, out bool cr);
                    r |= cr;
                    return c;
                },
                ref refused);
            if (refused)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "DISTINCT over values the relational order does not rank");
                return null;
            }

            for (int start = 0; start < order.Length;)
            {
                int end = start + 1;
                int firstIdx = order[start];
                while (end < order.Length && CompareTuple(plan, values, firstIdx * n, order[end] * n, n, out _) == 0)
                {
                    end++;
                }
                kept.Add(order[end - 1]);
                start = end;
            }
        }
        finally
        {
            Family2ExecutionHelpers.ClearProbe(probe, n);
            Family2ExecutionHelpers.ClearSlots(values);
        }

        var distinctRows = new List<ResultRow>(kept.Count);
        for (int i = 0; i < kept.Count; i++)
        {
            distinctRows.Add(roots[kept[i]] with { Index = i });
        }
        return distinctRows;
    }

    private static List<ResultRow>? ExecuteSpilledForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> roots,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        int n = plan.ColumnList.Count;
        bool isDerivedOrSubquery = host.Derived || host.IsDerivedTable || host.IsSubquery;

        // Match resident Distinct() row-major error precedence: evaluate columns 0..n-1 per row so expression
        // errors (e.g. 1/0) and direct Memo > 255 overflow (3163 / 3049 / NotModelled.DistinctMemoOverflowThreshold)
        // fire in identical row-major, column-major order before hash insertion.
        bool hasDirectMemoColumn = false;
        for (int c = 0; c < n; c++)
        {
            if (plan.ColumnList[c].Program.BareField is { Column: { } preMemoCol }
                && BoundSelect.EffectiveType(preMemoCol) == NativeTypes.Memo)
            {
                hasDirectMemoColumn = true;
                break;
            }
        }
        if (hasDirectMemoColumn)
        {
            for (int r = 0; r < roots.Count; r++)
            {
                host.Stand(roots[r]);
                for (int c = 0; c < n; c++)
                {
                    if (host.Constants[c].Vt != (ushort)VarType.Empty)
                    {
                        continue;
                    }
                    if (!host.EvaluateProjected(c, SqlPhase.Open, out NativeVariant mv, out failure))
                    {
                        return null;
                    }
                    bool overflow = CheckDirectMemoOverflow(plan, c, mv, isDerivedOrSubquery, out SqlFailure? memoFail);
                    SelectValues.Clear(ref mv);
                    if (overflow)
                    {
                        failure = memoFail;
                        return null;
                    }
                }
            }
        }

        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildResultColumnKeySpecs(plan, n);
        var comparer = new SqlKeyComparer(plan.Context.DatabaseOrder, keySpecs);
        using var distinct = new SpillableHashDistinct(
            comparer,
            keyCount: n,
            payloadCount: 4,
            host.GetSpillBudget(),
            host.ExecutionOptions!.TempStore,
            host.ExecutionOptions,
            keySpecs: keySpecs,
            cancellation: host.CancellationToken);

        var tuple = new NativeVariant[n];
        var payload = new NativeVariant[4];
        for (int r = 0; r < roots.Count; r++)
        {
            host.Stand(roots[r]);
            for (int c = 0; c < n; c++)
            {
                if (host.Constants[c].Vt != (ushort)VarType.Empty)
                {
                    tuple[c] = SelectValues.Copy(host.Constants[c]);
                    continue;
                }
                if (!host.EvaluateProjected(c, SqlPhase.Open, out NativeVariant v, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(tuple, c);
                    return null;
                }
                tuple[c] = v;
            }
            Family2ExecutionHelpers.PackResultRow(roots[r], payload);
            if (!distinct.TryInsert(tuple, payload, orderToken: r, provenanceHandle: (uint)r, out _, out failure))
            {
                Family2ExecutionHelpers.ClearProbe(tuple, n);
                return null;
            }
            Family2ExecutionHelpers.ClearProbe(tuple, n);
        }

        if (!distinct.TryDrainAscending(out HashDrainCursor? cursor, out failure))
        {
            return null;
        }
        long spillWriteBytes = distinct.TotalSpillWriteBytes;
        int spillRuns = Math.Max(distinct.SpilledRunCount, distinct.SpilledToContinuation ? 1 : 0);
        if (host.LivePlanTracker is { } hashTracker)
        {
            int hashOp = host.ExecutionOptions?.PlanTracker is not null
                ? host.ExecutionOptions.HashOperatorId
                : host.ResolveOperatorId(PlanOperatorKind.HashDistinct);
            hashTracker.MarkOperatorExecuted(hashOp);
            if (hashTracker.TryGetCounters(hashOp, out PlanOperatorExecutionCounters? hashCounters))
            {
                hashCounters!.AddComparisonHashProbes(roots.Count + distinct.HashCollisionCount);
                hashCounters.RecordPeakOwnerBytes(host.GetSpillBudget().PeakOrdinaryUsedBytes);
                if (spillWriteBytes > 0)
                {
                    hashCounters.AddTempWriteBytes(spillWriteBytes);
                }
                if (distinct.SpilledToContinuation)
                {
                    hashCounters.AddRunPartitionCount(spillRuns);
                }
            }
            if (distinct.SpilledToContinuation)
            {
                hashTracker.RecordContinuation(
                    PlanContinuationEventKind.HashStateTransferred,
                    hashOp,
                    oldSegmentId: "hash-distinct-resident",
                    newSegmentId: "hash-distinct-ordered-spill",
                    cause: "hash table exceeded ordinary budget or directory cap and transferred to ordered spill continuation",
                    acceptedSemanticFrontier: roots.Count,
                    retainedInputReceipt: $"runs={spillRuns},collisions={distinct.HashCollisionCount},rehashes={distinct.RehashCount},writeBytes={spillWriteBytes}");
            }
        }
        using (cursor!)
        {
            var result = new List<ResultRow>();
            int i = 0;
            while (cursor.TryNext(out SortSpillRecord rec, out failure))
            {
                result.Add(Family2ExecutionHelpers.UnpackResultRow(rec.PayloadCells, i++));
                rec.Dispose();
            }
            if (failure is not null)
            {
                return null;
            }
            return result;
        }
    }

    /// <summary>
    /// Sealed derived-table <c>SELECT DISTINCT M FROM (SELECT M FROM T [WHERE ...]) AS sub [ORDER BY M]</c> behaviour
    /// (<c>r-q76</c> call 172; <c>r-q94</c> calls 20, 24, 28, 36 ACCDB &amp; 109, 113, 117, 125 Jet 4 MDB).
    /// </summary>
    private static List<ResultRow>? ExecuteDerivedMemoDistinctForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> roots,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        TextCollation? collation = plan.Context.DatabaseOrder;
        if (host.Kind != ResultKind.Snapshot)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DistinctMemo", $"derived-table SELECT DISTINCT Memo on cursor kind {host.Kind} is not recorded (r-q76/r-q94 record Snapshot only)");
            return null;
        }
        if (!Family2ExecutionHelpers.IsGeneralCollation(collation))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DistinctMemo", "derived-table SELECT DISTINCT Memo on non-General collation is not recorded (r-q76/r-q94 record GeneralLegacy only)");
            return null;
        }
        if (roots.Count == 0)
        {
            return [];
        }
        BoundSelect inner = plan.Sources[0].Subquery!;
        if (plan.Order.Count > 0)
        {
            var all = new List<ResultRow>(roots.Count);
            for (int i = 0; i < roots.Count; i++)
            {
                all.Add(roots[i] with { Index = i });
            }
            return all;
        }
        if (inner.Where is null)
        {
            return [roots[0] with { Index = 0 }];
        }

        // Inner WHERE without outer ORDER BY:
        // - <= 255-char Memo values are preserved in scan order without deduplication (r-q100 d1cd977115.a1 calls 189-192).
        // - Pairwise-distinct > 255-char Memo values are preserved in scan order (r-q94 #24/#28 ACCDB & #113/#117 MDB).
        // - Duplicate > 255-char Memo values stay unrecorded and refuse NotModelled.DistinctMemo (resident and spill).
        if (host.ShouldSpillForEstimatedBytes((long)roots.Count * 512L))
        {
            var fullMemoComparer = new SqlKeyComparer(
                collation,
                [new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: null, UseIndexedPrefix: false)],
                useCompositeIndexKeys: false);
            using var spillCheck = new SpillableHashDistinct(
                fullMemoComparer,
                keyCount: 1,
                payloadCount: 0,
                host.GetSpillBudget(),
                host.ExecutionOptions!.TempStore,
                host.ExecutionOptions,
                duplicateValidator: static (_, _) => SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.DistinctMemo",
                    "derived-table SELECT DISTINCT Memo with inner WHERE and duplicate >255-char Memo values is not recorded (r-q94 #24/#28/#113/#117 have pairwise-distinct >255-char Memo values)"),
                cancellation: host.CancellationToken);
            var singleKey = new NativeVariant[1];
            for (int r = 0; r < roots.Count; r++)
            {
                host.Stand(roots[r]);
                if (!host.EvaluateProjected(0, SqlPhase.Open, out NativeVariant v, out failure))
                {
                    return null;
                }
                if (v.Vt != (ushort)VarType.Bstr || Bstrs.Chars(v.Pointer).Length <= 255)
                {
                    SelectValues.Clear(ref v);
                    continue;
                }
                singleKey[0] = v;
                bool ok = spillCheck.TryInsert(singleKey, ReadOnlySpan<NativeVariant>.Empty, orderToken: r, provenanceHandle: (uint)r, out _, out failure);
                SelectValues.Clear(ref singleKey[0]);
                if (!ok)
                {
                    return null;
                }
            }
            if (!spillCheck.TryDrainAscending(out HashDrainCursor? checkCursor, out failure))
            {
                return null;
            }
            using (checkCursor!)
            {
                while (checkCursor.TryNext(out SortSpillRecord rec, out failure))
                {
                    rec.Dispose();
                }
                if (failure is not null)
                {
                    return null;
                }
            }
        }
        else
        {
            var seenLong = new List<NativeVariant>();
            try
            {
                for (int r = 0; r < roots.Count; r++)
                {
                    host.Stand(roots[r]);
                    if (!host.EvaluateProjected(0, SqlPhase.Open, out NativeVariant v, out failure))
                    {
                        return null;
                    }
                    if (v.Vt != (ushort)VarType.Bstr || Bstrs.Chars(v.Pointer).Length <= 255)
                    {
                        SelectValues.Clear(ref v);
                        continue;
                    }
                    for (int prev = 0; prev < seenLong.Count; prev++)
                    {
                        if (RelationalOrder.TryCompare(v, seenLong[prev], collation, out int cmp) && cmp == 0)
                        {
                            SelectValues.Clear(ref v);
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DistinctMemo", "derived-table SELECT DISTINCT Memo with inner WHERE and duplicate >255-char Memo values is not recorded (r-q94 #24/#28/#113/#117 have pairwise-distinct >255-char Memo values)");
                            return null;
                        }
                    }
                    seenLong.Add(v);
                }
            }
            finally
            {
                Family2ExecutionHelpers.ClearSlots(seenLong);
            }
        }

        var preserved = new List<ResultRow>(roots.Count);
        for (int i = 0; i < roots.Count; i++)
        {
            preserved.Add(roots[i] with { Index = i });
        }
        return preserved;
    }

    /// <summary>
    /// <c>DISTINCTROW</c> eligibility and sole-contributing-source detection (qualified.md <c>R-SQL-3 SQL-DR-01..05</c>).
    /// </summary>
    internal static bool IsDistinctRowSupported(BoundSelect plan, out int singleSource)
    {
        singleSource = -1;
        if (plan.Sources.Count == 0)
        {
            return false;
        }
        if (plan.Grouped)
        {
            // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table (64115f5026.a1 calls 25, 29):
            // grouped DISTINCTROW over a single derived table or saved query does not deduplicate across
            // the subquery boundary; grouped DISTINCTROW over base tables or joins stays NotModelled.DistinctRow.
            return plan.Sources.Count == 1 && plan.Sources[0].Subquery is not null;
        }
        if (plan.Sources.Count == 1)
        {
            // r-sql-2-3/dr-participation #17, dr-long-values #9, r-def-cursor-dao/prov-distinct-distinctrow-plain:
            // single base table never merges rows. r-sql-2-3/dr-calc-saved-outer #17 (SELECT DISTINCTROW QAB.Label FROM QAB):
            // single saved/derived query does not deduplicate across the saved-query boundary.
            return true;
        }
        // All retained joined DISTINCTROW records (r-sql-2-3/dr-whole-row, dr-participation, dr-long-values,
        // dr-calc-saved-outer, dr-updatable) are two-table INNER/LEFT base-table joins without ORDER BY.
        if (plan.Sources.Count != 2
            || plan.Tree is not JoinNode { Kind: JoinKind.Inner or JoinKind.Left, PreservedOnFilter: null }
            || plan.Sources.Any(static s => s.Subquery is not null)
            || plan.ColumnList.Any(static c => c.Program.UsesSubqueries))
        {
            return false;
        }
        uint mask = 0;
        int count = 0;
        int sole = -1;
        foreach (ResultColumn c in plan.ColumnList)
        {
            foreach (ColumnBinding f in c.Program.Fields)
            {
                uint bit = 1u << f.Source;
                if ((mask & bit) == 0)
                {
                    mask |= bit;
                    count++;
                    sole = f.Source;
                }
            }
        }
        if (count == 0 || count == plan.Sources.Count)
        {
            // r-sql-2-3/dr-calc-saved-outer #5, #13, #21; r-sql-2-3/dr-participation #9:
            // 0 contributing base sources or all base sources contributing keep every join row without dedup.
            return true;
        }
        if (count == 1)
        {
            if (plan.Order.Count > 0)
            {
                // evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb (d0faa914be.a1 calls 16-22 ACCDB,
                // 289-290 MDB): 2-table INNER JOIN DISTINCTROW with ORDER BY over the sole contributing source is admitted;
                // LEFT JOIN with ORDER BY or ORDER BY referencing the non-contributing source stays refused.
                if (plan.Top is not null
                    || plan.Tree is not JoinNode { Kind: JoinKind.Inner }
                    || !plan.Order.All(o =>
                        !o.Program.UsesSubqueries
                        && !o.Program.UsesDomainFunctions
                        && o.Program.Fields.All(f => f.Source == sole)))
                {
                    return false;
                }
            }
            // r-sql-2-3/dr-whole-row #5, #17; dr-participation #5, #21, #25, #29; dr-long-values #5;
            // dr-calc-saved-outer #9, #25; dr-updatable #5: single contributing base source deduplicates by RowId.
            singleSource = sole;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Provenance-based <c>DISTINCTROW</c> deduplication for a single contributing base source (replaces
    /// <c>SelectCursor.Preparer.DistinctRow</c>).
    /// </summary>
    internal static List<ResultRow> ExecuteDistinctRowForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> roots,
        int sourceSlot)
    {
        int width = host.Readers.Length;
        List<RowId?> tuples = host.Tuples;
        var seen = new HashSet<RowId?>();
        var kept = new List<ResultRow>(roots.Count);
        uint? singlePage = null;
        bool allSamePage = true;
        foreach (ResultRow r in roots)
        {
            RowId? id = tuples[(r.Tuple * width) + sourceSlot];
            if (seen.Add(id))
            {
                kept.Add(r);
                if (id is { } nonNull)
                {
                    if (singlePage is null)
                    {
                        singlePage = nonNull.Page;
                    }
                    else if (singlePage.Value != nonNull.Page)
                    {
                        allSamePage = false;
                    }
                }
            }
        }
        kept.Sort((x, y) => CompareNullableRowId(tuples[(x.Tuple * width) + sourceSlot], tuples[(y.Tuple * width) + sourceSlot]));
        // RowId-ascending order is established on single-page small (<= 6 rows) contributing sources
        // (Snapshot or unindexed Dynaset, matching r-sql-2-3/dr-*). Larger/multi-page/indexed Dynasets stay unnamed.
        host.JoinOrderIdentified = allSamePage
            && kept.Count <= 6
            && (host.Kind == ResultKind.Snapshot
                || (host.Kind == ResultKind.Dynaset && host.Plan.Sources[sourceSlot].Table.PhysicalIndexes.Count == 0));
        return kept;
    }

    private static int CompareNullableRowId(RowId? a, RowId? b)
    {
        if (a is null)
        {
            return b is null ? 0 : -1;
        }
        if (b is null)
        {
            return 1;
        }
        int page = a.Value.Page.CompareTo(b.Value.Page);
        return page != 0 ? page : a.Value.Row.CompareTo(b.Value.Row);
    }

    internal static bool CheckDirectMemoOverflow(
        BoundSelect plan,
        int columnIndex,
        in NativeVariant v,
        bool isDerivedOrSubquery,
        out SqlFailure? failure)
    {
        failure = null;
        if (plan.ColumnList[columnIndex].Program.BareField is { Column: { } distinctCol }
            && BoundSelect.EffectiveType(distinctCol) == NativeTypes.Memo
            && v.Vt == (ushort)VarType.Bstr
            && Bstrs.Chars(v.Pointer).Length > 255)
        {
            int memoLen = Bstrs.Chars(v.Pointer).Length;
            failure = DirectDistinctMemoOverflowFailure(plan, memoLen, isDerivedOrSubquery);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Direct base-table <c>SELECT DISTINCT</c> Memo overflow error selection:
    /// 256..1000 UTF-16 code units fail ACE 3163 (<c>r-q94</c> 260 chars, <c>r-sql-13b/memo-distinct-scope</c> 256..1000 chars,
    /// <c>r-sql-2-3/dr-long-values</c>); &gt;= 4002 UTF-16 code units (multi-page chain LVAL) fail ACE 3049
    /// (<c>r-q93</c> calls 67, 92 ACCDB &amp; 162 MDB, 4006 chars); the unprobed 1001..4001 transition range refuses honestly.
    /// </summary>
    internal static SqlFailure DirectDistinctMemoOverflowFailure(BoundSelect plan, int memoLength, bool isDerivedOrSubquery)
    {
        if (memoLength <= 1000)
        {
            return SqlFailure.Ace(SqlPhase.Open, 3163, "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.");
        }
        if (memoLength >= 4002 && !isDerivedOrSubquery)
        {
            return SqlFailure.Ace(SqlPhase.Open, 3049, $"Cannot open database '{plan.Source}'. It may not be a database that your application recognizes, or the file may be corrupt.");
        }
        return SqlFailure.Open(
            SqlPhase.Open,
            "NotModelled.DistinctMemoOverflowThreshold",
            $"SELECT DISTINCT Memo length {memoLength} lies outside the recorded overflow domains (ACE 3163 for <= 1000 chars: r-q94, r-sql-13b/memo-distinct-scope; ACE 3049 for top-level >= 4002 chars: r-q93)");
    }

    internal static int CompareTuple(BoundSelect plan, List<NativeVariant> values, int a, int b, int n, out bool refused)
    {
        refused = false;
        TextCollation? collation = plan.Context.DatabaseOrder;
        for (int j = 0; j < n; j++)
        {
            bool ok = Family2ExecutionHelpers.IsGuidResultColumn(plan, j)
                ? RelationalOrder.TryCompareGuid(values[a + j], values[b + j], out int c)
                : RelationalOrder.TryCompare(values[a + j], values[b + j], collation, out c);
            if (!ok)
            {
                refused = true;
                return 0;
            }
            if (c != 0)
            {
                return c;
            }
        }
        return 0;
    }
}
