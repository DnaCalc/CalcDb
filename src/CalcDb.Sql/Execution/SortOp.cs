using System.Buffers;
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
/// Unified resident + spillable (<see cref="ExternalMergeSort"/>) physical sort operator implementing
/// <see cref="IPhysicalOperator"/> (Book v1.3 II-11 §§3.1, 12, 18, 33, <c>R-SORT-3</c>, <c>PAR-ORDER</c>,
/// <c>T-SQL-35</c>, Master Plan §§5.3–5.4, Wave R6).
/// <para>
/// Honors <see cref="SemanticContract.TieOrder"/>:
/// <list type="bullet">
/// <item><see cref="TieOrderPolicy.ExactAceQuicksortIfResident"/>: runs exact <see cref="ApplyAceQuicksort"/> when
/// resident (reversing ties for &lt;= 15 rows and matching ACE 16's Hoare quicksort + final insertion-sort pass for
/// &gt;= 16 rows), spilling cleanly to <see cref="ExternalMergeSort"/> only when forced (<c>!OnDemandSpillOnly</c>) or
/// on <see cref="SqlExecutionBudget.TryReserve"/> overflow.</item>
/// <item><see cref="TieOrderPolicy.ReverseStorageTies"/>, <see cref="TieOrderPolicy.PreserveStorageTies"/>, and
/// <see cref="TieOrderPolicy.ArbitraryTies"/>: deterministic tie handling with Memo-prefix (255 UTF-16 code units),
/// GUID, <see cref="DatabaseCollation"/>, 510-byte composite <see cref="IndexKeys"/>, and Access NULL placement.</item>
/// </list>
/// </para>
/// </summary>
public sealed unsafe class SortOp : IPhysicalOperator
{
    internal delegate int AceSortCompare(int x, int y, ref bool refused);

    internal enum TieDisposition : byte
    {
        StorageOrder = 0,
        AceQuicksortOrRefuse = 1,
        MemoPreserveAllEqualOrRefuse = 2,
        OpenRefusal = 3,
    }

    private const long ResidentRowOverheadBytes = 64;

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

    // Standalone resident state
    private List<PhysicalRow>? _residentRows;
    private List<NativeVariant>? _residentKeys;
    private List<BudgetLease>? _residentLeases;
    private SqlExecutionBudget? _activeBudget;
    private int[]? _residentOrder;
    private int _residentPos;
    private byte[]? _compositeSlab;
    private int[]? _compositeOffsets;

    // Standalone spilled state
    private ExternalMergeSort? _spillSorter;
    private SortMergeCursor? _spillCursor;
    private bool _spilledHasValues;
    private int _spilledValueWidth;

    private bool _opened;
    private bool _disposed;

    public SortOp(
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

    public int SpilledRunCount { get; private set; }

    public int MergePassCount { get; private set; }

    public long SortedRowCount { get; private set; }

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
        _activeBudget = context.Budget;

        int k = _bound.Order.Count;
        if (k == 0)
        {
            // Degenerate zero-key sort: preserve input stream as-is.
            _residentRows = [];
            while (true)
            {
                PullStatus st = _child.PullNext(context, out PhysicalRow r, out failure);
                if (st == PullStatus.Failure)
                {
                    ResetExecutionState();
                    return false;
                }
                if (st == PullStatus.End)
                {
                    break;
                }
                _residentRows.Add(r);
            }
            _residentOrder = new int[_residentRows.Count];
            for (int i = 0; i < _residentOrder.Length; i++)
            {
                _residentOrder[i] = i;
            }
            SortedRowCount = _residentRows.Count;
            _opened = true;
            context.MarkOperatorExecuted(Metadata.OperatorId);
            return true;
        }

        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildOrderKeySpecs(_bound);
        TextCollation? collation = _bound.Context.DatabaseOrder;
        TieOrderPolicy tiePolicy = Metadata.Contract.TieOrder;
        int spillTieSign = tiePolicy == TieOrderPolicy.ReverseStorageTies ? -1 : 1;

        bool forceSpill = context.ExecutionOptions is { OnDemandSpillOnly: false } opts
            && (opts.Budget is not null || opts.TempStore is not null);

        if (forceSpill)
        {
            if (!ExecuteStandaloneSpilled(context, keySpecs, collation, spillTieSign, preloadedRows: null, preloadedKeys: null, pendingRow: default, hasPendingRow: false, pendingKey: null, out failure))
            {
                ResetExecutionState();
                return false;
            }
            _opened = true;
            context.MarkOperatorExecuted(Metadata.OperatorId);
            return true;
        }

        // On-demand resident collection: stays resident unless Budget.TryReserve overflows, in which case
        // transitions cleanly into ExternalMergeSort with zero lost rows!
        _residentRows = [];
        _residentKeys = [];
        _residentLeases = [];
        var keyProbe = new NativeVariant[k];
        bool trackBudget = context.ExecutionOptions?.Budget is not null;

        try
        {
            while (true)
            {
                if (context.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    ResetExecutionState();
                    return false;
                }

                PullStatus st = _child.PullNext(context, out PhysicalRow row, out failure);
                if (st == PullStatus.Failure)
                {
                    ResetExecutionState();
                    return false;
                }
                if (st == PullStatus.End)
                {
                    break;
                }

                if (!EvaluateStandaloneOrderKeys(row, keyProbe, out failure))
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(keyProbe, k);
                    ResetExecutionState();
                    return false;
                }

                long rowBytes = EstimateResidentRowBytes(row, keyProbe);
                BudgetLease lease = default;
                if (trackBudget && !context.Budget.TryReserve(BudgetAccount.OperatorState, rowBytes, out lease))
                {
                    // Budget overflow -> spill existing resident rows + this pending row + rest of child!
                    if (context.TempStore is null)
                    {
                        ReleasePhysicalRowValues(ref row);
                        Family2ExecutionHelpers.ClearProbe(keyProbe, k);
                        ResetExecutionState();
                        failure = SqlFailure.ResourceExceeded(
                            SqlPhase.Open,
                            "Resource.SortBudgetExceeded",
                            $"SortOp exceeded resident budget ({context.Budget.OrdinaryLimitBytes} bytes) without an ISqlTempStore");
                        return false;
                    }

                    // Release resident leases BEFORE handing off to ExternalMergeSort so the spill sorter
                    // has the full ordinary budget to write runs and merge cleanly.
                    ReleaseResidentLeases();
                    List<PhysicalRow> priorRows = _residentRows;
                    List<NativeVariant> priorKeys = _residentKeys;
                    _residentRows = null;
                    _residentKeys = null;
                    _residentLeases = null;

                    bool spilledOk = ExecuteStandaloneSpilled(
                        context,
                        keySpecs,
                        collation,
                        spillTieSign,
                        priorRows,
                        priorKeys,
                        row,
                        hasPendingRow: true,
                        keyProbe,
                        out failure);
                    Family2ExecutionHelpers.ClearProbe(keyProbe, k);
                    ReleasePhysicalRowValues(ref row);
                    ClearPhysicalRowList(priorRows);
                    Family2ExecutionHelpers.ClearSlots(priorKeys);
                    if (!spilledOk)
                    {
                        ResetExecutionState();
                        return false;
                    }
                    _opened = true;
                    context.MarkOperatorExecuted(Metadata.OperatorId);
                    return true;
                }

                _residentRows.Add(row);
                for (int j = 0; j < k; j++)
                {
                    _residentKeys.Add(keyProbe[j]);
                    keyProbe[j] = default;
                }
                if (trackBudget)
                {
                    _residentLeases.Add(lease);
                }
            }
        }
        finally
        {
            Family2ExecutionHelpers.ClearProbe(keyProbe, k);
        }

        int rowCount = _residentRows.Count;
        SortedRowCount = rowCount;
        _residentOrder = new int[rowCount];
        for (int i = 0; i < rowCount; i++)
        {
            _residentOrder[i] = i;
        }

        if (rowCount > 1)
        {
            TryBuildCompositeOrderKeys(_bound, _residentKeys, rowCount, k, out _compositeSlab, out _compositeOffsets);
            bool refused = false;
            if (tiePolicy == TieOrderPolicy.ExactAceQuicksortIfResident)
            {
                // ApplyAceQuicksort naturally reverses ties for n <= 15 (final descending insertion sort + reverse)
                // and applies ACE 16's Hoare median-of-3 quicksort + insertion sort + reverse for n >= 16!
                ApplyAceQuicksort(
                    _residentOrder,
                    (int x, int y, ref bool r) => CompareResidentKeys(_bound, _residentKeys, _compositeSlab, _compositeOffsets, x, y, k, ref r),
                    ref refused);
            }
            else
            {
                int tieSign = tiePolicy == TieOrderPolicy.ReverseStorageTies ? -1 : 1;
                Array.Sort(_residentOrder, (x, y) =>
                {
                    int c = CompareResidentKeys(_bound, _residentKeys, _compositeSlab, _compositeOffsets, x, y, k, ref refused);
                    return c != 0 ? c : tieSign * x.CompareTo(y);
                });
            }

            if (refused)
            {
                ResetExecutionState();
                failure = SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.MixedOrderTypes",
                    "ORDER BY over values of types the relational order does not rank against each other (text and number, Decimal)");
                return false;
            }
        }

        if (context.TryCounters(Metadata.OperatorId) is { } counters)
        {
            counters.RecordPeakOwnerBytes(context.Budget.PeakOrdinaryUsedBytes);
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
            failure = SqlFailure.Open(SqlPhase.Fetch, "InvalidState", "SortOp has not been opened.");
            return PullStatus.Failure;
        }

        if (_spillCursor is not null)
        {
            if (!_spillCursor.TryNext(out SortSpillRecord rec, out failure))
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
                return PullStatus.Row;
            }
        }

        if (_residentRows is null || _residentOrder is null || _residentPos >= _residentOrder.Length)
        {
            row = default;
            return PullStatus.End;
        }

        int srcIdx = _residentOrder[_residentPos++];
        row = _residentRows[srcIdx];
        // Transfer ownership of materialized values to caller so Dispose does not double-free.
        _residentRows[srcIdx] = default;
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
    // Cursor-Host Live Cutover Execution (Replaces SelectCursor.Sorted / SpilledSorted)
    // =========================================================================

    /// <summary>
    /// Holds resident sort keys + composite slab long enough for downstream <see cref="TopNHeapOperator.CutSortedRows"/>
    /// to detect <c>WITH TIES</c> cutoff boundaries without retaining key buffers on <c>SelectCursor.Preparer</c>.
    /// </summary>
    internal sealed class CursorSortResult : IDisposable
    {
        private readonly BoundSelect _plan;
        private readonly List<NativeVariant>? _keys;
        private readonly int[]? _order;
        private readonly byte[]? _compositeSlab;
        private readonly int[]? _compositeOffsets;
        private bool _disposed;

        public CursorSortResult(
            BoundSelect plan,
            List<ResultRow> rows,
            bool topAlreadyCut,
            bool allOrderKeysEqual,
            List<NativeVariant>? keys = null,
            int[]? order = null,
            byte[]? compositeSlab = null,
            int[]? compositeOffsets = null)
        {
            _plan = plan;
            Rows = rows;
            TopAlreadyCut = topAlreadyCut;
            AllOrderKeysEqual = allOrderKeysEqual;
            _keys = keys;
            _order = order;
            _compositeSlab = compositeSlab;
            _compositeOffsets = compositeOffsets;
        }

        public List<ResultRow> Rows { get; }
        public bool TopAlreadyCut { get; }
        public bool AllOrderKeysEqual { get; }

        public bool AreSortedRowsTied(int sortedIndexA, int sortedIndexB)
        {
            if (_keys is null || _order is null)
            {
                return false;
            }
            bool refused = false;
            return CompareResidentKeys(
                _plan,
                _keys,
                _compositeSlab,
                _compositeOffsets,
                _order[sortedIndexA],
                _order[sortedIndexB],
                _plan.Order.Count,
                ref refused) == 0;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (_keys is not null)
            {
                Family2ExecutionHelpers.ClearSlots(_keys);
            }
        }
    }

    /// <summary>
    /// Live cursor cutover entry point replacing <c>SelectCursor.Preparer.Sorted</c> and <c>SpilledSorted</c>
    /// (Master Plan §5.4, Wave R6). Executes through <see cref="SortOp"/> and delegates eligible <c>TOP k ORDER BY</c>
    /// shapes to <see cref="TopNHeapOperator"/>.
    /// </summary>
    internal static CursorSortResult? ExecuteForCursor(
        IFamily2ExecutionHost host,
        List<ResultRow> rows,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        if (rows.Count == 0)
        {
            return new CursorSortResult(plan, rows, topAlreadyCut: false, allOrderKeysEqual: false);
        }

        // Check if resident TOP k ORDER BY can run live via O(N log k) TopNHeapOperator when ArbitraryTies!
        // (e.g. PK-ordered or unique-ordered TOP k queries where ACE quicksort tie permutation is unnecessary.)
        bool shouldSpill = host.ShouldSpillForEstimatedBytes((long)rows.Count * Math.Max(1, plan.Order.Count) * 48L);
        if (!shouldSpill
            && plan.Top is { Percent: false } residentTop
            && Family2ExecutionHelpers.ComputeTopCount(residentTop, rows.Count) is long resTopK
            && resTopK > 0
            && resTopK <= int.MaxValue
            && resTopK * 2L < rows.Count
            && !HasVolatileOrderKey(host))
        {
            SqlKeyColumnSpec[] resKeySpecs = Family2ExecutionHelpers.BuildOrderKeySpecs(plan);
            if (!MayNeedCompositeLength510Key(resKeySpecs))
            {
                SemanticContract contract = SemanticContractClassifier.ClassifySelect(plan, host.Kind);
                if (contract.TieOrder == TieOrderPolicy.ArbitraryTies)
                {
                    (int ties, TieDisposition disposition, string? tieOpen) = TieRule(host, rows.Count);
                    if (disposition != TieDisposition.MemoPreserveAllEqualOrRefuse)
                    {
                        int heapTieSign = disposition == TieDisposition.StorageOrder ? ties : 1;
                        List<ResultRow>? heapRows = TopNHeapOperator.ExecuteForCursor(
                            host,
                            rows,
                            (int)resTopK,
                            resKeySpecs,
                            heapTieSign,
                            disposition,
                            tieOpen,
                            out bool heapAllEqual,
                            out failure);
                        if (heapRows is null)
                        {
                            return null;
                        }
                        return new CursorSortResult(
                            plan,
                            heapRows,
                            topAlreadyCut: !heapAllEqual,
                            allOrderKeysEqual: heapAllEqual);
                    }
                }
            }
        }

        if (shouldSpill)
        {
            return ExecuteCursorSpilled(host, rows, out failure);
        }

        return ExecuteCursorResident(host, rows, out failure);
    }

    private static CursorSortResult? ExecuteCursorResident(
        IFamily2ExecutionHost host,
        List<ResultRow> rows,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        int k = plan.Order.Count;
        int rowCount = rows.Count;

        // Wave W225 fast path: single bare non-calculated Long ORDER BY key on a single base table (e.g. Q_ByCategory
        // ORDER BY ItemId in qdf-param-loop-1000). Reads directly via RowReader without allocating ExpressionEvaluator,
        // List<NativeVariant>, or int[] order when rows are already strictly ordered (or distinct non-null Longs).
        if (k == 1
            && plan.Top is null
            && rowCount > 0
            && plan.Sources.Count == 1
            && plan.Sources[0].Subquery is null
            && plan.Tree is null
            && !plan.Grouped
            && host.Readers.Length == 1
            && host.Readers[0] is { } fastReader)
        {
            OrderKey ord0 = plan.Order[0];
            int oc0 = ord0.OutputColumnIndex;
            bool isConstOrd0 = oc0 >= 0 && oc0 < host.Constants.Length && host.Constants[oc0].Vt != (ushort)VarType.Empty;
            bool isVolatileOrd0 = oc0 >= 0 && oc0 < plan.ColumnList.Count && Family2ExecutionHelpers.IsVolatileOrExternalColumn(plan.ColumnList[oc0]);
            if (!isConstOrd0
                && !isVolatileOrd0
                && !ord0.CoerceToText
                && !ord0.MemoPrefix
                && !ord0.IsGuid
                && ord0.Program.BareField is { Source: 0, Column: { CalculatedResultType: null, TypeCode: NativeTypes.Long } longCol })
            {
                int[]? rentedKeys = rowCount > 64 ? new int[rowCount] : null;
                Span<int> fastKeys = rentedKeys is not null ? rentedKeys : stackalloc int[rowCount];
                bool desc = ord0.Descending;
                bool allNonNullOk = true;
                bool strictlyOrdered = true;
                int prevKey = 0;

                for (int r = 0; r < rowCount; r++)
                {
                    ResultRow rr = rows[r];
                    if (rr.Tuple >= 0 || rr.Group >= 0)
                    {
                        allNonNullOk = false;
                        break;
                    }
                    fastReader.Position(rr.Root);
                    FieldResult fr = fastReader.Read(longCol);
                    if (!fr.Succeeded || fr.Value.Kind != NativeKind.Long)
                    {
                        allNonNullOk = false;
                        break;
                    }
                    int val = (int)fr.Value.Integer;
                    fastKeys[r] = val;
                    if (r > 0 && strictlyOrdered && (desc ? val >= prevKey : val <= prevKey))
                    {
                        strictlyOrdered = false;
                    }
                    prevKey = val;
                }

                if (allNonNullOk && strictlyOrdered)
                {
                    if (rows.Capacity > Math.Max(64, rowCount * 2))
                    {
                        rows.TrimExcess();
                    }
                    host.ClearSortedColumnCache();
                    return new CursorSortResult(plan, rows, topAlreadyCut: false, allOrderKeysEqual: false);
                }
                if (allNonNullOk && rowCount > 1)
                {
                    int[] sortKeys = rentedKeys ?? fastKeys.ToArray();
                    int[] sortIdx = new int[rowCount];
                    for (int i = 0; i < rowCount; i++)
                    {
                        sortIdx[i] = i;
                    }
                    Array.Sort(sortKeys, sortIdx);
                    bool allDistinct = true;
                    for (int i = 1; i < rowCount; i++)
                    {
                        if (sortKeys[i] == sortKeys[i - 1])
                        {
                            allDistinct = false;
                            break;
                        }
                    }
                    if (allDistinct)
                    {
                        if (desc)
                        {
                            Array.Reverse(sortIdx);
                        }
                        host.ClearSortedColumnCache();
                        return new CursorSortResult(plan, ReorderRows(rows, sortIdx), topAlreadyCut: false, allOrderKeysEqual: false);
                    }
                }
            }
        }

        var keys = new List<NativeVariant>(rowCount * k);
        Dictionary<int, NativeVariant[]>? sortRawKeyCache = null;
        Dictionary<int, bool[]>? sortRawKeyIsDt2 = null;
        Dictionary<int, bool[]>? sortRawKeyIsGuid = null;
        Dictionary<int, bool[]>? sortRowPopulated = null;
        Dictionary<int, NativeVariant[]>? sortProjectedCache = null;
        Dictionary<int, bool[]>? sortProjectedValid = null;

        for (int j = 0; j < k; j++)
        {
            int oc = plan.Order[j].OutputColumnIndex;
            if (oc >= 0
                && oc < plan.ColumnList.Count
                && host.Constants[oc].Vt == (ushort)VarType.Empty
                && host.Reads[oc] is null
                && (Family2ExecutionHelpers.IsVolatileOrExternalColumn(plan.ColumnList[oc]) || plan.ColumnList[oc].ConditionalPlan is not null))
            {
                sortRawKeyCache ??= [];
                sortRawKeyIsDt2 ??= [];
                sortRawKeyIsGuid ??= [];
                sortRowPopulated ??= [];
                sortProjectedCache ??= [];
                sortProjectedValid ??= [];
                if (!sortRawKeyCache.ContainsKey(oc))
                {
                    sortRawKeyCache[oc] = new NativeVariant[rows.Count];
                    sortRawKeyIsDt2[oc] = new bool[rows.Count];
                    sortRawKeyIsGuid[oc] = new bool[rows.Count];
                    sortRowPopulated[oc] = new bool[rows.Count];
                    sortProjectedCache[oc] = new NativeVariant[rows.Count];
                    sortProjectedValid[oc] = new bool[rows.Count];
                }
            }
        }

        using SelectProjectionCoercer.ColumnEvaluatorSet? sortColEvals = sortRawKeyCache is not null
            ? new SelectProjectionCoercer.ColumnEvaluatorSet(plan.ColumnList)
            : null;
        var orderKeyEvals = new ExpressionEvaluator?[k];
        SelectProjectionCoercer.ConditionalEvaluators?[]? orderKeyCondEvals = null;
        try
        {
            for (int r = 0; r < rows.Count; r++)
            {
                ResultRow row = rows[r];
                host.Stand(row);
                for (int j = 0; j < k; j++)
                {
                    OrderKey key = plan.Order[j];
                    int oc = key.OutputColumnIndex;
                    NativeVariant kv;
                    bool kvIsDt2 = false;
                    bool kvIsGuid = false;
                    if (oc >= 0 && oc < host.Constants.Length && host.Constants[oc].Vt != (ushort)VarType.Empty)
                    {
                        kv = host.Constants[oc];
                    }
                    else if (oc >= 0 && sortRawKeyCache is not null && sortRawKeyCache.TryGetValue(oc, out NativeVariant[]? rawArr))
                    {
                        bool[] popArr = sortRowPopulated![oc];
                        bool[] dt2Arr = sortRawKeyIsDt2![oc];
                        bool[] guidArr = sortRawKeyIsGuid![oc];
                        if (!popArr[r])
                        {
                            ResultColumn col = plan.ColumnList[oc];
                            if (!sortColEvals!.TryEvaluate(oc, host, plan.Context, SqlPhase.Open, plan.Source, out NativeVariant rawColVal, out ColumnSemanticFlags rawFlags, out failure))
                            {
                                Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                                Family2ExecutionHelpers.ClearSlots(keys);
                                return null;
                            }
                            bool rawColDt2 = (rawFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
                            bool rawColGuid = (rawFlags & ColumnSemanticFlags.Guid) != 0;
                            rawArr[r] = SelectValues.Copy(rawColVal);
                            dt2Arr[r] = rawColDt2;
                            guidArr[r] = rawColGuid;
                            popArr[r] = true;
                            if (host.TryProjectSortedColumnValue(col, oc, rawColVal, rawColDt2, rawColGuid, out NativeVariant projected))
                            {
                                sortProjectedCache![oc][r] = projected;
                                sortProjectedValid![oc][r] = true;
                            }
                        }
                        kv = rawArr[r];
                        kvIsDt2 = dt2Arr[r];
                        kvIsGuid = guidArr[r];
                    }
                    else if (key.ConditionalPlan is { } keyCondPlan)
                    {
                        orderKeyCondEvals ??= new SelectProjectionCoercer.ConditionalEvaluators?[k];
                        SelectProjectionCoercer.ConditionalEvaluators condEval = orderKeyCondEvals[j] ??= new SelectProjectionCoercer.ConditionalEvaluators(keyCondPlan);
                        if (!SelectProjectionCoercer.TryEvaluateWithEvaluator(null, condEval, host, plan.Context, SqlPhase.Open, plan.Source, out kv, out ColumnSemanticFlags keyFlags, out failure))
                        {
                            Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                            Family2ExecutionHelpers.ClearSlots(keys);
                            return null;
                        }
                        kvIsDt2 = (keyFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
                        kvIsGuid = (keyFlags & ColumnSemanticFlags.Guid) != 0;
                    }
                    else
                    {
                        ExpressionEvaluator keyEval = orderKeyEvals[j] ??= key.Program.CreateEvaluator();
                        if (!keyEval.Evaluate(host))
                        {
                            Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                            Family2ExecutionHelpers.ClearSlots(keys);
                            failure = host.At(keyEval.LastFailure!);
                            return null;
                        }
                        kv = keyEval.Value;
                        kvIsDt2 = keyEval.ValueIsExtendedDateTime;
                        kvIsGuid = keyEval.ValueIsGuid;
                    }
                    if (kvIsDt2 && !key.CoerceToText
                        && ((oc >= 0 && oc < plan.ColumnList.Count && plan.ColumnList[oc].IsDomainFunctionCall)
                            || key.Program.UsesDomainFunctions))
                    {
                        Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                        Family2ExecutionHelpers.ClearSlots(keys);
                        failure = SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.ExtendedDateTimeProjection",
                            "ORDER BY over a DATETIME2 domain-function expression is not recorded");
                        return null;
                    }
                    if (key.CoerceToText && kv.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty)
                    {
                        if (SelectProjectionCoercer.TryProjectValue(kv, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, kvIsDt2, allowDomainExtendedDateTimeText: true, valueIsGuid: kvIsGuid))
                        {
                            keys.Add(asText);
                        }
                        else if (failure is not null)
                        {
                            Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                            Family2ExecutionHelpers.ClearSlots(keys);
                            return null;
                        }
                        else if (kv.Vt == (ushort)VarType.Bstr)
                        {
                            keys.Add(SelectValues.Copy(kv));
                        }
                        else
                        {
                            Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                            Family2ExecutionHelpers.ClearSlots(keys);
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY text coercion failed");
                            return null;
                        }
                    }
                    else
                    {
                        keys.Add(SelectValues.Copy(kv));
                    }
                }
            }
        }
        finally
        {
            SelectProjectionCoercer.DisposeEvaluators(orderKeyEvals);
            HashAggregateOp.DisposeConditionalEvaluators(orderKeyCondEvals);
        }

        if (k == 1 && plan.Top is null && sortRawKeyCache is null && rowCount > 0)
        {
            OrderKey ord0 = plan.Order[0];
            if (!ord0.IsGuid && ord0.Program.BareField?.Column.TypeCode != NativeTypes.Guid && !ord0.MemoPrefix)
            {
                bool strictlyOrderedInt32 = keys[0].Vt == (ushort)VarType.I4;
                if (strictlyOrderedInt32)
                {
                    int prev = (int)keys[0].Int64;
                    bool desc = ord0.Descending;
                    for (int r = 1; r < rowCount; r++)
                    {
                        NativeVariant kv = keys[r];
                        if (kv.Vt != (ushort)VarType.I4)
                        {
                            strictlyOrderedInt32 = false;
                            break;
                        }
                        int cur = (int)kv.Int64;
                        if (desc ? cur >= prev : cur <= prev)
                        {
                            strictlyOrderedInt32 = false;
                            break;
                        }
                        prev = cur;
                    }
                }
                if (strictlyOrderedInt32)
                {
                    if (rows.Capacity > Math.Max(64, rowCount * 2))
                    {
                        rows.TrimExcess();
                    }
                    host.ClearSortedColumnCache();
                    Family2ExecutionHelpers.ClearSlots(keys);
                    return new CursorSortResult(plan, rows, topAlreadyCut: false, allOrderKeysEqual: false);
                }
            }
        }

        int[] order = new int[rowCount];
        for (int i = 0; i < rowCount; i++)
        {
            order[i] = i;
        }

        bool refused = false;
        TryBuildCompositeOrderKeys(plan, keys, rowCount, k, out byte[]? compositeSlab, out int[]? compositeOffsets);
        (int ties, TieDisposition disposition, string? tieOpen) = TieRule(host, rowCount);

        if (disposition != TieDisposition.StorageOrder)
        {
            if (disposition == TieDisposition.AceQuicksortOrRefuse && tieOpen is null)
            {
                ApplyAceQuicksort(
                    order,
                    (int x, int y, ref bool r) => CompareResidentKeys(plan, keys, compositeSlab, compositeOffsets, x, y, k, ref r),
                    ref refused);
                if (refused)
                {
                    Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                    Family2ExecutionHelpers.ClearSlots(keys);
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY over values of types the relational order does not rank against each other (text and number, Decimal)");
                    return null;
                }
                host.SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                return new CursorSortResult(plan, ReorderRows(rows, order), topAlreadyCut: false, allOrderKeysEqual: false, keys, order, compositeSlab, compositeOffsets);
            }

            bool allEqual = AreAllOrderKeysEqual(plan, keys, compositeSlab, compositeOffsets, rowCount, k, ref refused);
            if (refused)
            {
                Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
                Family2ExecutionHelpers.ClearSlots(keys);
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY over values of types the relational order does not rank against each other (text and number, Decimal)");
                return null;
            }

            if (disposition == TieDisposition.MemoPreserveAllEqualOrRefuse)
            {
                if (allEqual)
                {
                    // evidence/r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb (0a884ddbeb.a1):
                    // TMemo18 (18 rows sharing a 255-char prefix) preserves insertion/PK order (+1) for ASC and DESC.
                    host.SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                    return new CursorSortResult(plan, ReorderRows(rows, order), topAlreadyCut: false, allOrderKeysEqual: false, keys, order, compositeSlab, compositeOffsets);
                }
                tieOpen = "the order of tied rows under a Memo ORDER BY key is not recorded";
            }
            else if (disposition == TieDisposition.AceQuicksortOrRefuse)
            {
                if (allEqual)
                {
                    ApplyAceQuicksort(order, static (int _, int _, ref bool _) => 0, ref refused);
                    host.SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                    return new CursorSortResult(plan, ReorderRows(rows, order), topAlreadyCut: false, allOrderKeysEqual: false, keys, order, compositeSlab, compositeOffsets);
                }
            }
        }

        Array.Sort(order, (x, y) =>
        {
            int c = CompareResidentKeys(plan, keys, compositeSlab, compositeOffsets, x, y, k, ref refused);
            return c != 0 ? c : ties * x.CompareTo(y);
        });
        if (refused)
        {
            Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
            Family2ExecutionHelpers.ClearSlots(keys);
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY over values of types the relational order does not rank against each other (text and number, Decimal)");
            return null;
        }
        host.SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
        List<ResultRow> sorted = ReorderRows(rows, order);
        if (tieOpen is not null)
        {
            RecordUndecidedTieRuns(host, plan, keys, compositeSlab, compositeOffsets, order, k, $"{tieOpen} (qualified.md R-SORT-3 tie order)");
        }
        return new CursorSortResult(plan, sorted, topAlreadyCut: false, allOrderKeysEqual: false, keys, order, compositeSlab, compositeOffsets);
    }

    private static CursorSortResult? ExecuteCursorSpilled(
        IFamily2ExecutionHost host,
        List<ResultRow> rows,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        int k = plan.Order.Count;
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildOrderKeySpecs(plan);
        TextCollation? collation = plan.Context.DatabaseOrder;
        var comparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: collation is DatabaseCollation);
        bool compositeActive = comparer.UseCompositeIndexKeys;
        VarType[] seenTypes = new VarType[k];
        (int ties, TieDisposition disposition, string? tieOpen) = TieRule(host, rows.Count);
        int sortTieSign = disposition == TieDisposition.StorageOrder ? ties : 1;

        if (plan.Top is { Percent: false } topClause
            && Family2ExecutionHelpers.ComputeTopCount(topClause, rows.Count) is long topK
            && topK > 0
            && topK <= int.MaxValue
            && topK * 2L < rows.Count
            && disposition != TieDisposition.MemoPreserveAllEqualOrRefuse
            && !MayNeedCompositeLength510Key(keySpecs)
            && !HasVolatileOrderKey(host))
        {
            List<ResultRow>? heapRows = TopNHeapOperator.ExecuteForCursor(
                host,
                rows,
                (int)topK,
                keySpecs,
                sortTieSign,
                disposition,
                tieOpen,
                out bool heapAllEqual,
                out failure);
            if (heapRows is null)
            {
                return null;
            }
            return new CursorSortResult(
                plan,
                heapRows,
                topAlreadyCut: !heapAllEqual,
                allOrderKeysEqual: heapAllEqual);
        }

        ExternalMergeSort sorter = new(
            comparer,
            keyCount: k,
            payloadCount: 4,
            host.GetSpillBudget(),
            host.ExecutionOptions!.TempStore,
            host.ExecutionOptions,
            tieSign: sortTieSign,
            cancellation: host.CancellationToken);

        var keyRow = new NativeVariant[k];
        var payloadRow = new NativeVariant[4];
        NativeVariant[]? firstKeyRow = null;
        bool allEqualToFirst = true;
        int preFallbackSpilledRuns = 0;
        int preFallbackMergePasses = 0;
        long preFallbackSpillWriteBytes = 0;
        Dictionary<int, NativeVariant[]>? sortRawKeyCache = null;
        Dictionary<int, bool[]>? sortRawKeyIsDt2 = null;
        Dictionary<int, bool[]>? sortRawKeyIsGuid = null;
        Dictionary<int, bool[]>? sortRowPopulated = null;
        Dictionary<int, NativeVariant[]>? sortProjectedCache = null;
        Dictionary<int, bool[]>? sortProjectedValid = null;

        for (int j = 0; j < k; j++)
        {
            int oc = plan.Order[j].OutputColumnIndex;
            if (oc >= 0
                && oc < plan.ColumnList.Count
                && host.Constants[oc].Vt == (ushort)VarType.Empty
                && host.Reads[oc] is null
                && (Family2ExecutionHelpers.IsVolatileOrExternalColumn(plan.ColumnList[oc]) || plan.ColumnList[oc].ConditionalPlan is not null))
            {
                sortRawKeyCache ??= [];
                sortRawKeyIsDt2 ??= [];
                sortRawKeyIsGuid ??= [];
                sortRowPopulated ??= [];
                sortProjectedCache ??= [];
                sortProjectedValid ??= [];
                if (!sortRawKeyCache.ContainsKey(oc))
                {
                    sortRawKeyCache[oc] = new NativeVariant[rows.Count];
                    sortRawKeyIsDt2[oc] = new bool[rows.Count];
                    sortRawKeyIsGuid[oc] = new bool[rows.Count];
                    sortRowPopulated[oc] = new bool[rows.Count];
                    sortProjectedCache[oc] = new NativeVariant[rows.Count];
                    sortProjectedValid[oc] = new bool[rows.Count];
                }
            }
        }

        using SelectProjectionCoercer.ColumnEvaluatorSet? sortColEvals = sortRawKeyCache is not null
            ? new SelectProjectionCoercer.ColumnEvaluatorSet(plan.ColumnList)
            : null;
        var orderKeyEvals = new ExpressionEvaluator?[k];
        SelectProjectionCoercer.ConditionalEvaluators?[]? orderKeyCondEvals = null;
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
                    bool kvIsGuid = false;
                    if (oc >= 0 && oc < host.Constants.Length && host.Constants[oc].Vt != (ushort)VarType.Empty)
                    {
                        kv = host.Constants[oc];
                    }
                    else if (oc >= 0 && sortRawKeyCache is not null && sortRawKeyCache.TryGetValue(oc, out NativeVariant[]? rawArr))
                    {
                        bool[] popArr = sortRowPopulated![oc];
                        bool[] dt2Arr = sortRawKeyIsDt2![oc];
                        bool[] guidArr = sortRawKeyIsGuid![oc];
                        if (!popArr[i])
                        {
                            ResultColumn col = plan.ColumnList[oc];
                            if (!sortColEvals!.TryEvaluate(oc, host, plan.Context, SqlPhase.Open, plan.Source, out NativeVariant rawColVal, out ColumnSemanticFlags rawFlags, out failure))
                            {
                                Family2ExecutionHelpers.ClearProbe(keyRow, j);
                                return null;
                            }
                            bool rawColDt2 = (rawFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
                            bool rawColGuid = (rawFlags & ColumnSemanticFlags.Guid) != 0;
                            rawArr[i] = SelectValues.Copy(rawColVal);
                            dt2Arr[i] = rawColDt2;
                            guidArr[i] = rawColGuid;
                            popArr[i] = true;
                            if (host.TryProjectSortedColumnValue(col, oc, rawColVal, rawColDt2, rawColGuid, out NativeVariant projected))
                            {
                                sortProjectedCache![oc][i] = projected;
                                sortProjectedValid![oc][i] = true;
                            }
                        }
                        kv = rawArr[i];
                        kvIsDt2 = dt2Arr[i];
                        kvIsGuid = guidArr[i];
                    }
                    else if (key.ConditionalPlan is { } keyCondPlan)
                    {
                        orderKeyCondEvals ??= new SelectProjectionCoercer.ConditionalEvaluators?[k];
                        SelectProjectionCoercer.ConditionalEvaluators condEval = orderKeyCondEvals[j] ??= new SelectProjectionCoercer.ConditionalEvaluators(keyCondPlan);
                        if (!SelectProjectionCoercer.TryEvaluateWithEvaluator(null, condEval, host, plan.Context, SqlPhase.Open, plan.Source, out kv, out ColumnSemanticFlags keyFlags, out failure))
                        {
                            Family2ExecutionHelpers.ClearProbe(keyRow, j);
                            return null;
                        }
                        kvIsDt2 = (keyFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
                        kvIsGuid = (keyFlags & ColumnSemanticFlags.Guid) != 0;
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
                        kvIsGuid = keyEval.ValueIsGuid;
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
                    if (key.CoerceToText && kv.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty)
                    {
                        if (SelectProjectionCoercer.TryProjectValue(kv, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, kvIsDt2, allowDomainExtendedDateTimeText: true, valueIsGuid: kvIsGuid))
                        {
                            keyRow[j] = asText;
                        }
                        else if (failure is not null)
                        {
                            Family2ExecutionHelpers.ClearProbe(keyRow, j);
                            return null;
                        }
                        else if (kv.Vt == (ushort)VarType.Bstr)
                        {
                            keyRow[j] = SelectValues.Copy(kv);
                        }
                        else
                        {
                            Family2ExecutionHelpers.ClearProbe(keyRow, j);
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "ORDER BY text coercion failed");
                            return null;
                        }
                    }
                    else
                    {
                        keyRow[j] = SelectValues.Copy(kv);
                    }
                }

                if (compositeActive && !CompositeSqlKeys.TryCheckUniformRowCompatibility(keyRow, keySpecs, collation as DatabaseCollation, seenTypes))
                {
                    compositeActive = false;
                    if (sorter.SpilledRunCount > 0)
                    {
                        preFallbackSpilledRuns += sorter.SpilledRunCount;
                        preFallbackMergePasses += sorter.MergePassCount;
                        long oldFrameHeadroom = sorter.MaxObservedFrameBytes;
                        SqlExecutionBudget spillBudget = host.GetSpillBudget();
                        var relationalComparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: false);
                        ExternalMergeSort relationalSorter = new(
                            relationalComparer,
                            keyCount: k,
                            payloadCount: 4,
                            spillBudget,
                            host.ExecutionOptions!.TempStore,
                            host.ExecutionOptions,
                            tieSign: sortTieSign,
                            cancellation: host.CancellationToken);
                        if (!sorter.TryFinish(out SortMergeCursor? oldCursor, out failure))
                        {
                            relationalSorter.Dispose();
                            Family2ExecutionHelpers.ClearProbe(keyRow, k);
                            return null;
                        }
                        using (SortMergeCursor oldActive = oldCursor!)
                        {
                            while (oldActive.TryNext(out SortSpillRecord rec, out failure))
                            {
                                using (rec)
                                {
                                    if (disposition != TieDisposition.StorageOrder && allEqualToFirst && firstKeyRow is not null)
                                    {
                                        if (!relationalComparer.TryAreSqlKeysEqual(firstKeyRow, rec.KeyCells, out bool eqOld, out failure))
                                        {
                                            relationalSorter.Dispose();
                                            Family2ExecutionHelpers.ClearProbe(keyRow, k);
                                            return null;
                                        }
                                        if (!eqOld)
                                        {
                                            allEqualToFirst = false;
                                        }
                                    }
                                    if (!relationalSorter.TryAdd(rec.KeyCells, rec.PayloadCells, rec.OrderToken, rec.ProvenanceHandle, out failure))
                                    {
                                        relationalSorter.Dispose();
                                        Family2ExecutionHelpers.ClearProbe(keyRow, k);
                                        return null;
                                    }
                                    if (relationalSorter.ResidentCount > 0 && spillBudget.OrdinaryRemainingBytes < oldFrameHeadroom)
                                    {
                                        if (!relationalSorter.TryFlushResidentRun(out failure))
                                        {
                                            relationalSorter.Dispose();
                                            Family2ExecutionHelpers.ClearProbe(keyRow, k);
                                            return null;
                                        }
                                    }
                                }
                            }
                            if (failure is not null)
                            {
                                relationalSorter.Dispose();
                                Family2ExecutionHelpers.ClearProbe(keyRow, k);
                                return null;
                            }
                        }
                        preFallbackSpillWriteBytes += sorter.TotalSpillWriteBytes;
                        sorter.Dispose();
                        sorter = relationalSorter;
                        comparer = relationalComparer;
                    }
                    else
                    {
                        comparer.UseCompositeIndexKeys = false;
                        if (disposition != TieDisposition.StorageOrder && allEqualToFirst && firstKeyRow is not null && comparer.SawCompositeOverflow)
                        {
                            if (!sorter.TryAreAllResidentKeysEqual(firstKeyRow, out allEqualToFirst, out failure))
                            {
                                Family2ExecutionHelpers.ClearProbe(keyRow, k);
                                return null;
                            }
                        }
                    }
                }

                if (disposition != TieDisposition.StorageOrder && allEqualToFirst)
                {
                    if (firstKeyRow is null)
                    {
                        firstKeyRow = new NativeVariant[k];
                        for (int j = 0; j < k; j++)
                        {
                            firstKeyRow[j] = SelectValues.Copy(keyRow[j]);
                        }
                    }
                    else if (!comparer.TryAreSqlKeysEqual(firstKeyRow, keyRow, out bool eq, out failure))
                    {
                        Family2ExecutionHelpers.ClearProbe(keyRow, k);
                        return null;
                    }
                    else if (!eq)
                    {
                        allEqualToFirst = false;
                    }
                }

                Family2ExecutionHelpers.PackResultRow(row, payloadRow);
                if (!sorter.TryAdd(keyRow, payloadRow, orderToken: i, provenanceHandle: (uint)i, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(keyRow, k);
                    return null;
                }
                Family2ExecutionHelpers.ClearProbe(keyRow, k);
            }

            if (disposition == TieDisposition.MemoPreserveAllEqualOrRefuse)
            {
                if (allEqualToFirst)
                {
                    host.SaveSortedColumnCache([.. Enumerable.Range(0, rows.Count)], sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                    sortRawKeyCache = null;
                    sortProjectedCache = null;
                    return new CursorSortResult(plan, [.. rows], topAlreadyCut: false, allOrderKeysEqual: true);
                }
                tieOpen = "the order of tied rows under a Memo ORDER BY key is not recorded";
            }
            else if (disposition == TieDisposition.AceQuicksortOrRefuse)
            {
                if (allEqualToFirst)
                {
                    int[] order = new int[rows.Count];
                    for (int i = 0; i < order.Length; i++)
                    {
                        order[i] = i;
                    }
                    bool unusedRefused = false;
                    ApplyAceQuicksort(order, static (int _, int _, ref bool _) => 0, ref unusedRefused);
                    host.SaveSortedColumnCache(order, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                    sortRawKeyCache = null;
                    sortProjectedCache = null;
                    return new CursorSortResult(plan, ReorderRows(rows, order), topAlreadyCut: false, allOrderKeysEqual: true);
                }
                tieOpen ??= "a spilled external merge sort of >= 16 rows with distinct ORDER BY keys uses an unrecorded tie permutation";
            }

            int spilledRunsBeforeFinish = sorter.SpilledRunCount;
            if (!sorter.TryFinish(out SortMergeCursor? cursor, out failure))
            {
                return null;
            }

            int observedRuns = preFallbackSpilledRuns + Math.Max(spilledRunsBeforeFinish, sorter.SpilledRunCount);
            int observedMergePasses = preFallbackMergePasses + sorter.MergePassCount;
            long spillWriteBytes = preFallbackSpillWriteBytes + sorter.TotalSpillWriteBytes;

            if (host.LivePlanTracker is { } sortTracker)
            {
                int sortOp = host.ExecutionOptions?.PlanTracker is not null
                    ? host.ExecutionOptions.SortOperatorId
                    : host.ResolveOperatorId(PlanOperatorKind.Sort);
                sortTracker.MarkOperatorExecuted(sortOp);
                if (sortTracker.TryGetCounters(sortOp, out PlanOperatorExecutionCounters? sortCounters))
                {
                    sortCounters!.RecordPeakOwnerBytes(host.GetSpillBudget().PeakOrdinaryUsedBytes);
                    if (spillWriteBytes > 0)
                    {
                        sortCounters.AddTempWriteBytes(spillWriteBytes);
                    }
                    if (observedRuns > 0 || observedMergePasses > 0)
                    {
                        sortCounters.AddRunPartitionCount(Math.Max(1, observedRuns));
                    }
                }
                if (observedRuns > 0 || observedMergePasses > 0)
                {
                    sortTracker.RecordContinuation(
                        PlanContinuationEventKind.RunSpilled,
                        sortOp,
                        oldSegmentId: "sort-resident",
                        newSegmentId: $"sort-spilled-runs:{Math.Max(observedRuns, 1)}",
                        cause: "ordinary memory budget triggered external merge-sort run spill",
                        acceptedSemanticFrontier: rows.Count,
                        retainedInputReceipt: $"runs={Math.Max(observedRuns, 1)},rows={rows.Count},writeBytes={spillWriteBytes}");
                }
                if (observedMergePasses > 0)
                {
                    int maxFanIn = host.ExecutionOptions?.MaxMergeFanIn ?? 16;
                    sortTracker.RecordContinuation(
                        PlanContinuationEventKind.MergeFanInSelected,
                        sortOp,
                        oldSegmentId: $"sort-spilled-runs:{Math.Max(observedRuns, 1)}",
                        newSegmentId: $"sort-merge-fanin:{maxFanIn}",
                        cause: $"selected bounded merge fan-in across {observedMergePasses} pass(es)",
                        acceptedSemanticFrontier: rows.Count,
                        retainedInputReceipt: $"passes={observedMergePasses},maxFanIn={maxFanIn}");
                }
            }

            using SortMergeCursor activeCursor = cursor!;
            List<SortSpillRecord> drained;
            bool spilledTopAlreadyCut = false;
            if (plan.Top is { } top && Family2ExecutionHelpers.ComputeTopCount(top, rows.Count) is long topCount && topCount < rows.Count)
            {
                if (!activeCursor.TryDrainTopWithTies(topCount, out drained, out failure))
                {
                    return null;
                }
                spilledTopAlreadyCut = true;
            }
            else
            {
                drained = new List<SortSpillRecord>(rows.Count);
                while (activeCursor.TryNext(out SortSpillRecord rec, out failure))
                {
                    drained.Add(rec);
                }
                if (failure is not null)
                {
                    for (int i = 0; i < drained.Count; i++)
                    {
                        SortSpillRecord d = drained[i];
                        d.Dispose();
                    }
                    return null;
                }
            }

            var sorted = new List<ResultRow>(drained.Count);
            int[]? drainedOrder = sortProjectedCache is not null ? new int[drained.Count] : null;
            NativeVariant[]? prevKeys = null;
            int runStart = 0;
            int runLen = 0;
            string? runReason = tieOpen is not null ? $"{tieOpen} (qualified.md R-SORT-3 tie order)" : null;

            try
            {
                for (int i = 0; i < drained.Count; i++)
                {
                    SortSpillRecord rec = drained[i];
                    if (drainedOrder is not null)
                    {
                        drainedOrder[i] = (int)rec.OrderToken;
                    }
                    sorted.Add(Family2ExecutionHelpers.UnpackResultRow(rec.PayloadCells, i));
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
                            if (!comparer.TryAreSqlKeysEqual(prevKeys, rec.KeyCells, out bool sameKey, out failure))
                            {
                                return null;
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
                                runStart = i;
                                runLen = 1;
                            }
                        }
                    }
                    rec.Dispose();
                    drained[i] = default;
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
                for (int i = 0; i < drained.Count; i++)
                {
                    SortSpillRecord rem = drained[i];
                    rem.Dispose();
                }
            }
            if (drainedOrder is not null)
            {
                host.SaveSortedColumnCache(drainedOrder, sortRawKeyCache, sortProjectedCache, sortProjectedValid);
                sortRawKeyCache = null;
                sortProjectedCache = null;
            }
            return new CursorSortResult(plan, sorted, topAlreadyCut: spilledTopAlreadyCut, allOrderKeysEqual: false);
        }
        finally
        {
            SelectProjectionCoercer.DisposeEvaluators(orderKeyEvals);
            HashAggregateOp.DisposeConditionalEvaluators(orderKeyCondEvals);
            Family2ExecutionHelpers.ClearSortCaches(sortRawKeyCache, sortProjectedCache);
            sorter.Dispose();
            if (firstKeyRow is not null)
            {
                Family2ExecutionHelpers.ClearProbe(firstKeyRow, k);
            }
        }
    }

    // =========================================================================
    // Standalone IPhysicalOperator Spill & Key Evaluation Helpers
    // =========================================================================

    private bool ExecuteStandaloneSpilled(
        PhysicalExecutionContext context,
        SqlKeyColumnSpec[] keySpecs,
        TextCollation? collation,
        int tieSign,
        List<PhysicalRow>? preloadedRows,
        List<NativeVariant>? preloadedKeys,
        PhysicalRow pendingRow,
        bool hasPendingRow,
        NativeVariant[]? pendingKey,
        out SqlFailure? failure)
    {
        failure = null;
        int k = _bound.Order.Count;
        int valWidth = _childMaterializesValues ? _materializedWidth : 0;
        if (valWidth == 0 && preloadedRows is { Count: > 0 } && preloadedRows[0].MaterializedValues is { Length: > 0 } firstVals)
        {
            valWidth = firstVals.Length;
        }
        else if (valWidth == 0 && hasPendingRow && pendingRow.MaterializedValues is { Length: > 0 } pendVals)
        {
            valWidth = pendVals.Length;
        }

        var comparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: collation is DatabaseCollation);
        bool compositeActive = comparer.UseCompositeIndexKeys;
        VarType[] seenTypes = new VarType[k];

        ExternalMergeSort? sorter = null;
        NativeVariant[]? payloadRow = null;
        var keyRow = new NativeVariant[k];
        int preFallbackRuns = 0;
        int preFallbackPasses = 0;
        long totalCount = 0;
        bool hasMatValues = valWidth > 0;

        ExternalMergeSort EnsureSorter(int payloadValWidth)
        {
            if (sorter is not null)
            {
                return sorter;
            }
            valWidth = payloadValWidth;
            hasMatValues = payloadValWidth > 0;
            payloadRow = new NativeVariant[Family2ExecutionHelpers.PhysicalRowPayloadHeaderCells + payloadValWidth];
            sorter = new ExternalMergeSort(
                comparer,
                keyCount: k,
                payloadCount: Family2ExecutionHelpers.PhysicalRowPayloadHeaderCells + payloadValWidth,
                context.Budget,
                context.TempStore,
                context.ExecutionOptions,
                tieSign: tieSign,
                cancellation: context.CancellationToken);
            return sorter;
        }

        bool AddOne(in PhysicalRow r, ReadOnlySpan<NativeVariant> keysSpan, long token, out SqlFailure? addFail)
        {
            addFail = null;
            int w = valWidth > 0 ? valWidth : (r.MaterializedValues?.Length ?? 0);
            ExternalMergeSort active = EnsureSorter(w);
            if (compositeActive && !CompositeSqlKeys.TryCheckUniformRowCompatibility(keysSpan, keySpecs, collation as DatabaseCollation, seenTypes))
            {
                compositeActive = false;
                if (active.SpilledRunCount > 0)
                {
                    preFallbackRuns += active.SpilledRunCount;
                    preFallbackPasses += active.MergePassCount;
                    var relComparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: false);
                    var relSorter = new ExternalMergeSort(
                        relComparer,
                        keyCount: k,
                        payloadCount: Family2ExecutionHelpers.PhysicalRowPayloadHeaderCells + valWidth,
                        context.Budget,
                        context.TempStore,
                        context.ExecutionOptions,
                        tieSign: tieSign,
                        cancellation: context.CancellationToken);
                    if (!active.TryFinish(out SortMergeCursor? oldCur, out addFail))
                    {
                        relSorter.Dispose();
                        return false;
                    }
                    using (SortMergeCursor oldActive = oldCur!)
                    {
                        while (oldActive.TryNext(out SortSpillRecord rec, out addFail))
                        {
                            using (rec)
                            {
                                if (!relSorter.TryAdd(rec.KeyCells, rec.PayloadCells, rec.OrderToken, rec.ProvenanceHandle, out addFail))
                                {
                                    relSorter.Dispose();
                                    return false;
                                }
                            }
                        }
                        if (addFail is not null)
                        {
                            relSorter.Dispose();
                            return false;
                        }
                    }
                    active.Dispose();
                    sorter = relSorter;
                    active = relSorter;
                    comparer = relComparer;
                }
                else
                {
                    comparer.UseCompositeIndexKeys = false;
                }
            }

            Family2ExecutionHelpers.PackPhysicalRowPayload(r, valWidth, payloadRow!, out _);
            bool ok = active.TryAdd(keysSpan, payloadRow!, token, (uint)token, out addFail);
            Family2ExecutionHelpers.ClearProbe(payloadRow!, payloadRow!.Length);
            totalCount++;
            return ok;
        }

        try
        {
            if (preloadedRows is not null && preloadedKeys is not null)
            {
                ReadOnlySpan<NativeVariant> pkSpan = CollectionsMarshal.AsSpan(preloadedKeys);
                for (int i = 0; i < preloadedRows.Count; i++)
                {
                    if (!AddOne(preloadedRows[i], pkSpan.Slice(i * k, k), i, out failure))
                    {
                        sorter?.Dispose();
                        return false;
                    }
                }
            }
            if (hasPendingRow && pendingKey is not null)
            {
                if (!AddOne(pendingRow, pendingKey, totalCount, out failure))
                {
                    sorter?.Dispose();
                    return false;
                }
            }

            while (true)
            {
                PullStatus st = _child.PullNext(context, out PhysicalRow row, out failure);
                if (st == PullStatus.Failure)
                {
                    sorter?.Dispose();
                    return false;
                }
                if (st == PullStatus.End)
                {
                    break;
                }

                bool evalOk = EvaluateStandaloneOrderKeys(row, keyRow, out failure);
                if (!evalOk)
                {
                    ReleasePhysicalRowValues(ref row);
                    Family2ExecutionHelpers.ClearProbe(keyRow, k);
                    sorter?.Dispose();
                    return false;
                }
                bool added = AddOne(row, keyRow, totalCount, out failure);
                Family2ExecutionHelpers.ClearProbe(keyRow, k);
                ReleasePhysicalRowValues(ref row);
                if (!added)
                {
                    sorter?.Dispose();
                    return false;
                }
            }

            if (sorter is null)
            {
                SortedRowCount = 0;
                return true;
            }

            int preFinishRuns = sorter.SpilledRunCount;
            if (!sorter.TryFinish(out SortMergeCursor? cursor, out failure))
            {
                sorter.Dispose();
                return false;
            }

            int observedRuns = preFallbackRuns + Math.Max(preFinishRuns, sorter.SpilledRunCount);
            int observedPasses = preFallbackPasses + sorter.MergePassCount;
            SpilledRunCount = observedRuns;
            MergePassCount = observedPasses;
            DidSpill = observedRuns > 0 || observedPasses > 0;
            SortedRowCount = totalCount;
            _spillSorter = sorter;
            _spillCursor = cursor;
            _spilledHasValues = hasMatValues;
            _spilledValueWidth = valWidth;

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
                        oldSegmentId: "sort-resident",
                        newSegmentId: $"sort-spilled-runs:{Math.Max(observedRuns, 1)}",
                        cause: "ordinary memory budget triggered external merge-sort run spill",
                        acceptedSemanticFrontier: totalCount,
                        retainedInputReceipt: $"runs={Math.Max(observedRuns, 1)},rows={totalCount}");
                }
                if (observedPasses > 0)
                {
                    tracker.RecordContinuation(
                        PlanContinuationEventKind.MergeFanInSelected,
                        Metadata.OperatorId,
                        oldSegmentId: $"sort-spilled-runs:{Math.Max(observedRuns, 1)}",
                        newSegmentId: $"sort-merge-fanin:{context.ExecutionOptions?.MaxMergeFanIn ?? 16}",
                        cause: $"selected bounded merge fan-in across {observedPasses} pass(es)",
                        acceptedSemanticFrontier: totalCount,
                        retainedInputReceipt: $"passes={observedPasses}");
                }
            }
            return true;
        }
        catch
        {
            sorter?.Dispose();
            throw;
        }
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

    private static long EstimateResidentRowBytes(in PhysicalRow row, ReadOnlySpan<NativeVariant> keyCells)
    {
        long bytes = ResidentRowOverheadBytes + TempRecordCodec.EstimateOwnedBytes(keyCells);
        if (row.MaterializedValues is { Length: > 0 } vals)
        {
            bytes += TempRecordCodec.EstimateOwnedBytes(vals);
        }
        return bytes;
    }

    private void ReleaseResidentLeases()
    {
        if (_residentLeases is not null && _activeBudget is not null)
        {
            for (int i = 0; i < _residentLeases.Count; i++)
            {
                BudgetLease l = _residentLeases[i];
                _activeBudget.Release(ref l);
            }
            _residentLeases.Clear();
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
        ReleaseResidentLeases();
        _residentLeases = null;

        ClearPhysicalRowList(_residentRows);
        _residentRows = null;

        if (_residentKeys is not null)
        {
            Family2ExecutionHelpers.ClearSlots(_residentKeys);
            _residentKeys = null;
        }

        _residentOrder = null;
        _residentPos = 0;
        _compositeSlab = null;
        _compositeOffsets = null;

        _spillCursor?.Dispose();
        _spillCursor = null;
        _spillSorter?.Dispose();
        _spillSorter = null;
        _spilledHasValues = false;
        _spilledValueWidth = 0;

        _ownedReader?.Dispose();
        _ownedReader = null;
        _activeReader = null;
        _coveringCursor = null;
        _evalRow = null;
        _activeBudget = null;

        DidSpill = false;
        SpilledRunCount = 0;
        MergePassCount = 0;
        SortedRowCount = 0;
        _opened = false;
    }

    // =========================================================================
    // Shared ACE-Exact Quicksort, Composite Keys, Tie Rules & Dynaset Tie Sign
    // =========================================================================

    /// <summary>
    /// ACE 16 in-memory sort algorithm for Snapshot/ForwardOnly ORDER BY and DISTINCT/UNION deduplication:
    /// recursively partitions ranges of length &gt;= 16 in descending key order (sorting <c>(mid - 1, mid, mid + 1)</c>
    /// with a 3-compare bubble step, parking sentinels at <c>lo</c> and <c>hi</c>, Hoare-partitioning around
    /// <c>order[mid]</c>, and recursing on <c>[lo..j]</c> and <c>[j + 1..hi]</c> with tail-call elimination on the
    /// larger half), followed by one final stable insertion-sort pass in descending key order and reversing the
    /// result to ascending order.
    /// Verified verbatim across <c>evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb</c>,
    /// <c>evidence/r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb</c>,
    /// <c>evidence/r-q66-ready-gate/roworder-distinct-qsort-discriminator-accdb</c>,
    /// <c>evidence/r-q68-ready-gate/roworder-n16-qsort-pivot-discriminator-accdb</c>,
    /// <c>evidence/r-par-1/order-ties-order-by-k</c>, <c>evidence/r-par-1/order-top-n-ties-asc</c>,
    /// <c>evidence/r-par-1/order-union-ties-and-top</c>,
    /// <c>evidence/r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold</c>, and
    /// <c>evidence/r-def-expr-sql/str-group-distinct-order-union</c>.
    /// </summary>
    internal static void ApplyAceQuicksort(int[] order, AceSortCompare ascCompare, ref bool refused)
    {
        int n = order.Length;
        if (n <= 1)
        {
            return;
        }

        static int DescCompare(AceSortCompare cmp, int x, int y, ref bool r)
        {
            int c = cmp(x, y, ref r);
            return c > 0 ? -1 : c < 0 ? 1 : 0;
        }

        void SortRange(int lo, int hi, ref bool r)
        {
            while (hi - lo + 1 > 15 && !r)
            {
                int mid = lo + ((hi - lo) / 2);
                if (DescCompare(ascCompare, order[mid - 1], order[mid], ref r) > 0)
                {
                    (order[mid - 1], order[mid]) = (order[mid], order[mid - 1]);
                }
                if (DescCompare(ascCompare, order[mid], order[mid + 1], ref r) > 0)
                {
                    (order[mid], order[mid + 1]) = (order[mid + 1], order[mid]);
                }
                if (DescCompare(ascCompare, order[mid - 1], order[mid], ref r) > 0)
                {
                    (order[mid - 1], order[mid]) = (order[mid], order[mid - 1]);
                }
                if (r)
                {
                    return;
                }
                (order[lo], order[mid - 1]) = (order[mid - 1], order[lo]);
                (order[mid + 1], order[hi]) = (order[hi], order[mid + 1]);

                int pivot = order[mid];
                int i = lo;
                int j = hi;
                for (; ; )
                {
                    do
                    {
                        i++;
                    }
                    while (i < hi && !r && DescCompare(ascCompare, order[i], pivot, ref r) < 0);

                    do
                    {
                        j--;
                    }
                    while (j > lo && !r && DescCompare(ascCompare, order[j], pivot, ref r) > 0);

                    if (r || i >= j)
                    {
                        break;
                    }
                    (order[i], order[j]) = (order[j], order[i]);
                }

                if (r)
                {
                    return;
                }

                int leftLen = j - lo + 1;
                int rightLen = hi - j;
                if (leftLen <= rightLen)
                {
                    if (leftLen > 15)
                    {
                        SortRange(lo, j, ref r);
                    }
                    lo = j + 1;
                }
                else
                {
                    if (rightLen > 15)
                    {
                        SortRange(j + 1, hi, ref r);
                    }
                    hi = j;
                }
            }
        }

        SortRange(0, n - 1, ref refused);
        if (refused)
        {
            return;
        }

        for (int i = 1; i < n; i++)
        {
            int x = order[i];
            int j = i - 1;
            while (j >= 0 && !refused && DescCompare(ascCompare, order[j], x, ref refused) > 0)
            {
                order[j + 1] = order[j];
                j--;
            }
            if (refused)
            {
                return;
            }
            order[j + 1] = x;
        }

        Array.Reverse(order);
    }

    internal static List<ResultRow> ReorderRows(List<ResultRow> rows, int[] order)
    {
        var sorted = new List<ResultRow>(order.Length);
        for (int i = 0; i < order.Length; i++)
        {
            sorted.Add(rows[order[i]]);
        }
        return sorted;
    }

    /// <summary>
    /// Sorts containing variable-length keys (Text/Memo/Binary/ExtendedDateTime) or untyped expressions can exceed
    /// 510 bytes and trigger R-SORT-3 <c>Length510</c> CRC16 composite-key ordering (including single-column long-text
    /// ORDER BYs in <c>evidence/r-q2-fmt-sort/collide-*</c>); keep those on <see cref="ExternalMergeSort"/> /
    /// <see cref="ExecuteCursorResident"/> with composite index keys while fixed-width keys take the
    /// <c>O(N log k)</c> <see cref="TopNHeapOperator"/> fast path (Gate 4 B-4 / B-5).
    /// </summary>
    internal static bool MayNeedCompositeLength510Key(SqlKeyColumnSpec[] keySpecs)
    {
        for (int i = 0; i < keySpecs.Length; i++)
        {
            SqlKeyColumnSpec s = keySpecs[i];
            if (s.UseIndexedPrefix
                || s.BareNativeType is null or NativeTypes.Text or NativeTypes.Memo or NativeTypes.Binary or NativeTypes.ExtendedDateTime)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasVolatileOrderKey(IFamily2ExecutionHost host)
    {
        BoundSelect plan = host.Plan;
        for (int j = 0; j < plan.Order.Count; j++)
        {
            int oc = plan.Order[j].OutputColumnIndex;
            if (oc >= 0
                && oc < plan.ColumnList.Count
                && host.Constants[oc].Vt == (ushort)VarType.Empty
                && host.Reads[oc] is null
                && Family2ExecutionHelpers.IsVolatileOrExternalColumn(plan.ColumnList[oc]))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Build ACE's 510-byte composite sort key (<see cref="IndexKeys"/> + <see cref="IndexKeys.FinishComposite"/>)
    /// for every row when each ORDER BY key has a uniform <see cref="IndexKeys"/> type, so multi-key and long-text
    /// ORDER BYs share ACE's exact digest order (<c>evidence/r-sort-3/keys-order-sql-accdb</c>,
    /// <c>evidence/r-q2-fmt-sort/collide-*</c>). Falls back to per-key <see cref="RelationalOrder"/> otherwise.
    /// </summary>
    internal static void TryBuildCompositeOrderKeys(
        BoundSelect plan,
        List<NativeVariant> keys,
        int rowCount,
        int k,
        out byte[]? compositeSlab,
        out int[]? compositeOffsets)
    {
        compositeSlab = null;
        compositeOffsets = null;
        if (rowCount <= 1)
        {
            return;
        }
        DatabaseCollation? collation = plan.Context.DatabaseOrder as DatabaseCollation;
        var codecs = new (byte NativeType, TextKeyExtent Extent, int MaxBytes)[k];
        int maxRowBytes = 0;
        for (int j = 0; j < k; j++)
        {
            VarType common = VarType.Empty;
            int maxUnits = 0;
            bool isGuidCol = plan.Order[j].IsGuid || plan.Order[j].Program.BareField?.Column.TypeCode == NativeTypes.Guid;
            byte? bareType = plan.Order[j].Program.BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
            TextKeyExtent textExtent = (plan.Order[j].MemoPrefix || bareType is NativeTypes.Text or NativeTypes.Memo)
                ? TextKeyExtent.IndexedPrefix
                : TextKeyExtent.WholeSeekArgument;

            for (int r = 0; r < rowCount; r++)
            {
                NativeVariant kv = keys[(r * k) + j];
                var vt = (VarType)kv.Vt;
                if (vt == VarType.Null)
                {
                    continue;
                }
                if (common == VarType.Empty)
                {
                    common = vt;
                }
                else if (common != vt)
                {
                    return;
                }
                if (vt == VarType.Bstr)
                {
                    ReadOnlySpan<char> chars = Bstrs.Chars(kv.Pointer);
                    if (isGuidCol)
                    {
                        if (chars.Length < 8 || !chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) || !chars.EndsWith("}") || !Guid.TryParse(chars[6..^1], out _))
                        {
                            return;
                        }
                    }
                    else
                    {
                        int u = textExtent == TextKeyExtent.IndexedPrefix ? Math.Min(chars.Length, 255) : chars.Length;
                        if (u > maxUnits)
                        {
                            maxUnits = u;
                        }
                    }
                }
                else if (vt == (VarType.Array | VarType.UI1))
                {
                    if (kv.Pointer == 0 || bareType is not (NativeTypes.Binary or NativeTypes.ExtendedDateTime))
                    {
                        return;
                    }
                    (int Lower, int Count)[] shape = SafeArrays.Shape(kv.Pointer);
                    if (shape.Length != 1
                        || (bareType == NativeTypes.Binary && shape[0].Count == 0)
                        || (bareType == NativeTypes.ExtendedDateTime && shape[0].Count != 42))
                    {
                        return;
                    }
                    if (shape[0].Count > maxUnits)
                    {
                        maxUnits = shape[0].Count;
                    }
                }
            }

            if (!CompositeSqlKeys.TryResolveFieldCodec(common, isGuidCol, bareType, collation, maxUnits, out byte nativeType, out int fieldMaxBytes))
            {
                return;
            }
            codecs[j] = (nativeType, textExtent, fieldMaxBytes);
            maxRowBytes += fieldMaxBytes;
        }

        byte[] scratch = ArrayPool<byte>.Shared.Rent(Math.Max(IndexKeys.MaxUnshortenedKey, maxRowBytes));
        char[]? textScratch = null;
        int initCap = (int)Math.Max(256L, Math.Min((long)rowCount * 64L, (long)rowCount * IndexKeys.MaxUnshortenedKey));
        byte[] slab = new byte[initCap];
        int[] offsets = new int[rowCount + 1];
        int slabPos = 0;
        byte[]? guidBuf = null;
        try
        {
            for (int r = 0; r < rowCount; r++)
            {
                int pos = 0;
                for (int j = 0; j < k; j++)
                {
                    bool asc = !plan.Order[j].Descending;
                    NativeVariant kv = keys[(r * k) + j];
                    (byte nt, TextKeyExtent ext, int mb) = codecs[j];
                    if (!CompositeSqlKeys.TryWriteField(scratch.AsSpan(pos), kv, nt, ext, mb, collation, asc, ref guidBuf, ref textScratch, out int written))
                    {
                        return;
                    }
                    pos += written;
                }
                int finalLen = IndexKeys.FinishComposite(scratch, pos);
                if (slabPos + finalLen > slab.Length)
                {
                    Array.Resize(ref slab, Math.Max(slab.Length * 2, slabPos + finalLen));
                }
                scratch.AsSpan(0, finalLen).CopyTo(slab.AsSpan(slabPos));
                slabPos += finalLen;
                offsets[r + 1] = slabPos;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
            if (textScratch is not null)
            {
                ArrayPool<char>.Shared.Return(textScratch);
            }
        }
        compositeSlab = slab;
        compositeOffsets = offsets;
    }

    internal static int CompareResidentKeys(
        BoundSelect plan,
        List<NativeVariant> keys,
        byte[]? compositeSlab,
        int[]? compositeOffsets,
        int x,
        int y,
        int k,
        ref bool refused)
    {
        if (compositeSlab is not null && compositeOffsets is not null)
        {
            ReadOnlySpan<byte> kx = compositeSlab.AsSpan(compositeOffsets[x], compositeOffsets[x + 1] - compositeOffsets[x]);
            ReadOnlySpan<byte> ky = compositeSlab.AsSpan(compositeOffsets[y], compositeOffsets[y + 1] - compositeOffsets[y]);
            return kx.SequenceCompareTo(ky);
        }
        TextCollation? collation = plan.Context.DatabaseOrder;
        for (int j = 0; j < k; j++)
        {
            OrderKey ord = plan.Order[j];
            bool isGuid = ord.IsGuid || ord.Program.BareField?.Column.TypeCode == NativeTypes.Guid;
            bool ok = isGuid
                ? RelationalOrder.TryCompareGuid(keys[(x * k) + j], keys[(y * k) + j], out int c)
                : ord.MemoPrefix
                    ? RelationalOrder.TryComparePrefix(keys[(x * k) + j], keys[(y * k) + j], collation, 255, out c)
                    : RelationalOrder.TryCompare(keys[(x * k) + j], keys[(y * k) + j], collation, out c);
            if (!ok)
            {
                refused = true;
                return 0;
            }
            if (c != 0)
            {
                return ord.Descending ? -c : c;
            }
        }
        return 0;
    }

    private static bool AreAllOrderKeysEqual(
        BoundSelect plan,
        List<NativeVariant> keys,
        byte[]? compositeSlab,
        int[]? compositeOffsets,
        int rowCount,
        int k,
        ref bool refused)
    {
        for (int i = 1; i < rowCount; i++)
        {
            if (CompareResidentKeys(plan, keys, compositeSlab, compositeOffsets, 0, i, k, ref refused) != 0 || refused)
            {
                return false;
            }
        }
        return !refused;
    }

    private static void RecordUndecidedTieRuns(
        IFamily2ExecutionHost host,
        BoundSelect plan,
        List<NativeVariant> keys,
        byte[]? compositeSlab,
        int[]? compositeOffsets,
        int[] order,
        int k,
        string reason)
    {
        bool refused = false;
        for (int start = 0; start < order.Length;)
        {
            int end = start + 1;
            while (end < order.Length && CompareResidentKeys(plan, keys, compositeSlab, compositeOffsets, order[start], order[end], k, ref refused) == 0)
            {
                end++;
            }
            if (end - start > 1)
            {
                host.AddUndecidedRun(start, end - start, reason);
            }
            start = end;
        }
    }

    /// <summary>
    /// The order of tied rows over <paramref name="count"/> rows in storage order: 1 storage order, -1 its reverse, with
    /// null; or the reason no rule decides it (the sort then keeps storage order and records the tied runs).
    /// </summary>
    internal static (int Ties, TieDisposition Disposition, string? Open) TieRule(IFamily2ExecutionHost host, int count)
    {
        BoundSelect plan = host.Plan;
        ResultKind kind = host.Kind;
        bool derived = host.Derived;

        if (plan.IsUnion)
        {
            return (1, TieDisposition.OpenRefusal, "the order of tied joined or union rows is not recorded");
        }
        if (plan.Tree is not null)
        {
            if (host.RecordedOrderedTwoTableInnerLongJoin && count >= 16)
            {
                // evidence/r-par-1/order-join-ties-top-and-group-ties (061eb7d967.a1 calls g1..g10):
                // single-page Snapshot two-table LONG INNER equality join (count0 < count1, both unindexed via
                // ApplyAceQuicksort temp index or both indexed via ascending index) feeds ApplyAceQuicksort for ORDER BY / TOP.
                return (1, TieDisposition.AceQuicksortOrRefuse, null);
            }
            if (host.RecordedOrderedTwoTableInnerJoin)
            {
                // evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb (r-q115-tbo-recordcount-roworder-v3.a1):
                // two-table INNER equality join (indexed inner or unindexed single-page, or grouped single-table derived
                // table INNER JOIN base table) ... ORDER BY on Dynaset (2) and Snapshot (4) across ACCDB and Jet 4 MDB
                // reverses ties (-1) for <= 15 rows and uses ACE 16's ApplyAceQuicksort for >= 16 rows.
                return count <= 15
                    ? (-1, TieDisposition.StorageOrder, null)
                    : (1, TieDisposition.AceQuicksortOrRefuse, null);
            }
            return (1, TieDisposition.OpenRefusal, "the order of tied joined or union rows is not recorded");
        }
        if (host.DerivedTableUnordered)
        {
            return (1, TieDisposition.OpenRefusal, "the order of tied rows from an unordered derived table is not recorded");
        }
        if (plan.Predicate != SelectPredicate.All)
        {
            // evidence/r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb (8c2c193330.a1 calls 36, 125):
            // SELECT DISTINCT M FROM (SELECT M FROM TDist) AS sub ORDER BY M on Snapshot preserves storage order (+1) for ties.
            if (plan.IsRecordedDerivedMemoDistinct
                && kind == ResultKind.Snapshot
                && plan.Order.Count == 1
                && !plan.Order[0].Descending)
            {
                return (1, TieDisposition.StorageOrder, null);
            }
            // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 calls 151-156):
            // SELECT DISTINCT */T.* ... ORDER BY V on Snapshot preserves ascending DISTINCT output order (+1).
            if (plan.Predicate == SelectPredicate.Distinct
                && !plan.Grouped
                && !derived
                && kind == ResultKind.Snapshot
                && plan.Top is null
                && !plan.Order.Any(o => o.MemoPrefix)
                && count <= 15)
            {
                return (1, TieDisposition.StorageOrder, null);
            }
            return (1, TieDisposition.OpenRefusal, "the order of tied DISTINCT rows is not recorded");
        }
        if (plan.Order.Any(o => o.MemoPrefix))
        {
            // r-sql-13b/memo-order-scope (ddb04d905d.a1 qs5 #45: 15 rows ASC),
            // r-sort-3b/memo-order-sql (b21d54e6b3.a1 #10/#14: 17 rows distinct-key ties, ASC & DESC),
            // r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb (0a884ddbeb.a1 #61-#62: 18 rows, Snapshot ASC & ForwardOnly DESC),
            // r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 #59/#154: indexed Memo ASC, ACCDB & MDB):
            // single-key Snapshot ORDER BY over a plain base-table Memo column (non-derived, non-grouped, no TOP, no complex
            // expansion) preserves storage order (+1) for ties in both ASC and DESC directions.
            if (!plan.Grouped
                && !derived
                && !host.IsDerivedTable
                && !host.IsSubquery
                && plan.Top is null
                && kind == ResultKind.Snapshot
                && plan.Sources.Count == 1
                && plan.Sources[0].Subquery is null
                && plan.ComplexExpansionList.Count == 0
                && plan.Order.Count == 1
                && plan.Order[0].Program.BareField is { Column: { } memoCol }
                && memoCol.TypeCode == NativeTypes.Memo
                && memoCol.CalculatedResultType is null)
            {
                return (1, TieDisposition.StorageOrder, null);
            }
            // r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb (0a884ddbeb.a1) TMemo18:
            // all-equal Memo prefix ties preserve insertion/PK order (+1) on Snapshot and ForwardOnly.
            if (!plan.Grouped && kind is ResultKind.Snapshot or ResultKind.ForwardOnly)
            {
                return (1, TieDisposition.MemoPreserveAllEqualOrRefuse, null);
            }
            return (1, TieDisposition.OpenRefusal, "the order of tied rows under a Memo ORDER BY key is not recorded");
        }
        bool descending = plan.Order[0].Descending;
        bool mixed = plan.Order.Any(o => o.Descending != descending);
        if (plan.Grouped)
        {
            // r-sql-13b/memo-distinct-scope (0fdf906886.a1 qs3 #25..#29: SELECT p, Count(*) AS n FROM MMP GROUP BY p, m ORDER BY p):
            // an ascending Snapshot ORDER BY (no TOP/HAVING) that is a prefix of the GROUP BY keys preserves the GROUP BY ascending key order (+1).
            if (kind == ResultKind.Snapshot && plan.Top is null && plan.Having is null && IsAscendingGroupKeyPrefix(plan))
            {
                return (1, TieDisposition.StorageOrder, null);
            }
            // evidence/r-par-1/order-join-ties-top-and-group-ties (061eb7d967.a1) calls g11..g14 (TOP + GROUP BY <= 15)
            // and evidence/r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb (0a884ddbeb.a1) TGrp (18 tied groups):
            // TOP-sliced <= 15 groups reverse (-1); >= 16 all-equal Snapshot/ForwardOnly groups use ACE 16 quicksort.
            if (plan.Top is not null && !mixed && count <= 15)
            {
                return (-1, TieDisposition.StorageOrder, null);
            }
            // r-sql-13b/group-aggregate-placement (call 115: GROUP BY g ORDER BY Sum(v)) and
            // r-fix-expr-sql/agg-occur-convertible (calls 7, 25, 61: GROUP BY t HAVING Sum(CLng(t)) > 0 ORDER BY Sum(CLng(t)) [DESC]):
            // non-derived Snapshot single-key GROUP BY of <= 15 groups (with or without HAVING) ordered by a single bare
            // aggregate lists tied groups in reverse group-key order (-1) for both ASC and DESC.
            if (kind == ResultKind.Snapshot
                && !derived
                && plan.Top is null
                && plan.Keys.Count == 1
                && count <= 15
                && plan.Order.Count == 1
                && plan.Order[0].Program.BareSlot is int aggSlot
                && aggSlot >= plan.Keys.Count
                && aggSlot < plan.Keys.Count + plan.Aggregates.Count)
            {
                return (-1, TieDisposition.StorageOrder, null);
            }
            if (count >= 16 && (kind == ResultKind.Snapshot || (kind == ResultKind.ForwardOnly && !mixed)))
            {
                return (1, TieDisposition.AceQuicksortOrRefuse, "the order of tied groups is not recorded");
            }
            return (1, TieDisposition.OpenRefusal, "the order of tied groups is not recorded");
        }
        // evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb (3366f553c4.a1),
        // evidence/r-q66-ready-gate/roworder-distinct-qsort-discriminator-accdb (14192f9d6a.a1),
        // evidence/r-q68-ready-gate/roworder-n16-qsort-pivot-discriminator-accdb (d120e1943d.a1),
        // and evidence/r-par-1/order-recordset-types (e232632274.a1):
        // non-derived Snapshot, ForwardOnly, and TOP+Dynaset sorts reverse ties for <= 15 rows and use
        // ACE 16's in-memory Hoare quicksort + final insertion sort for >= 16 rows.
        if (!derived && (kind == ResultKind.Snapshot || kind == ResultKind.ForwardOnly || (plan.Top is not null && kind == ResultKind.Dynaset)))
        {
            return count <= 15
                ? (-1, TieDisposition.StorageOrder, null)
                : (1, TieDisposition.AceQuicksortOrRefuse, null);
        }
        if (!derived && kind == ResultKind.Dynaset && IsUnindexedSingleColumnOrder(plan))
        {
            // evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb (3366f553c4.a1 T16U)
            // and evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb (r-q115-tbo-recordcount-roworder-v3.a1
            // calls 153..262 ACCDB & 654..763 MDB: NicePK 20, NiceHeap 20, Nice16 ASC & DESC):
            // non-TOP unindexed single-column Dynaset <= 15 reverses ties (-1) and >= 16 (both all-equal and distinct keys,
            // PK-on-other-column and heap, ACCDB and Jet 4 MDB) uses ACE 16's in-memory Hoare quicksort + final insertion sort.
            return count <= 15
                ? (-1, TieDisposition.StorageOrder, null)
                : (1, TieDisposition.AceQuicksortOrRefuse, null);
        }
        if (derived && kind is ResultKind.Snapshot or ResultKind.ForwardOnly)
        {
            return count <= 15
                ? (-1, TieDisposition.StorageOrder, null)
                : (1, TieDisposition.AceQuicksortOrRefuse, "a derived snapshot or forward-only sort of >= 16 rows with distinct ORDER BY keys is not recorded");
        }
        return kind switch
        {
            // evidence/r-cursor-1b/sort-expression-forms calls 24, 50, 180 and filter-expression-forms call 219:
            // a derived Filter/Sort dynaset of <= 9 rows lists ORDER BY ties in reverse storage order (-1) for ASC, DESC, and mixed directions.
            ResultKind.Dynaset when derived && count <= 9 => (-1, TieDisposition.StorageOrder, null),
            ResultKind.Dynaset when derived => (1, TieDisposition.OpenRefusal, "a derived dynaset of more than 9 rows' tie order is not recorded"),
            ResultKind.Dynaset when mixed => HasExactCompoundDynasetOrderIndex(plan, derived)
                ? (1, TieDisposition.StorageOrder, null)
                : (1, TieDisposition.OpenRefusal, "a dynaset's tie order under keys of mixed directions is not recorded"),
            ResultKind.Dynaset => (DynasetTieSign(host, descending), TieDisposition.StorageOrder, null),
            _ => (1, TieDisposition.OpenRefusal, "a forward-only result's tie order is not recorded"),
        };
    }

    private static bool IsAscendingGroupKeyPrefix(BoundSelect plan)
    {
        if (plan.Order.Count == 0 || plan.Order.Count > plan.Keys.Count)
        {
            return false;
        }
        for (int i = 0; i < plan.Order.Count; i++)
        {
            OrderKey o = plan.Order[i];
            if (o.Descending || o.Program.BareSlot != i)
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasExactCompoundDynasetOrderIndex(BoundSelect plan, bool derived)
    {
        if (derived || plan.Order.Count <= 1 || plan.Sources.Count != 1 || plan.Sources[0].Subquery is not null || plan.Where is not null)
        {
            return false;
        }
        TableDefinition table = plan.Sources[0].Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        var cols = new List<ColumnDescriptor>(plan.Order.Count);
        foreach (OrderKey ord in plan.Order)
        {
            if (ord.Program.BareField is not { Column: var orderCol })
            {
                return false;
            }
            cols.Add(orderCol);
        }
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
            {
                continue;
            }
            PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
            if (pi.Columns.Count != cols.Count || pi.Unique(idxRules) || pi.IgnoreNulls(idxRules))
            {
                continue;
            }
            bool matches = true;
            for (int j = 0; j < cols.Count; j++)
            {
                if (pi.Columns[j].PhysicalNumber != cols[j].PhysicalNumber
                    || pi.Columns[j].Ascending == plan.Order[j].Descending)
                {
                    matches = false;
                    break;
                }
            }
            if (matches)
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsUnindexedSingleColumnOrder(BoundSelect plan)
    {
        if (plan.Order.Count != 1
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.Where is not null
            || plan.Order[0].Program.BareField is not { Column: var orderCol })
        {
            return false;
        }
        TableDefinition table = plan.Sources[0].Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
            {
                continue;
            }
            PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
            if (pi.Columns.Count == 1
                && pi.Columns[0].PhysicalNumber == orderCol.PhysicalNumber
                && !pi.IgnoreNulls(idxRules))
            {
                return false;
            }
        }
        return true;
    }

    private static int DynasetTieSign(IFamily2ExecutionHost host, bool descending)
    {
        BoundSelect plan = host.Plan;
        ISqlDatabase database = host.Database;
        NativeVariant[] parameters = host.Parameters;

        if (plan.Order.Count != 1
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.Order[0].Program.BareField is not { Column: var orderCol })
        {
            return descending ? -1 : 1;
        }
        if (plan.Where is not null)
        {
            // evidence/r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb (0e3ee585a8.a1 calls 260, 530):
            // WHERE Tag = 'alpha' AND ObsDay >= #2025-01-02# ORDER BY ObsDay ASC over IX_Tag_Day (Tag ASC, ObsDay DESC)
            // (no single-column ascending index on ObsDay) reverses ties (-1) on Dynaset as well as Snapshot/ForwardOnly.
            if (!descending)
            {
                TableDefinition whereTable = plan.Sources[0].Table;
                IndexDescriptorRules whereIdxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                bool hasSingleAsc = false;
                bool hasCompoundDescOnOrderCol = false;
                foreach (LogicalIndex li in whereTable.LogicalIndexes)
                {
                    if (li.PhysicalNumber < 0 || li.PhysicalNumber >= whereTable.PhysicalIndexes.Count)
                    {
                        continue;
                    }
                    PhysicalIndex pi = whereTable.PhysicalIndexes[li.PhysicalNumber];
                    if (pi.IgnoreNulls(whereIdxRules))
                    {
                        continue;
                    }
                    if (pi.Columns.Count == 1
                        && pi.Columns[0].PhysicalNumber == orderCol.PhysicalNumber
                        && pi.Columns[0].Ascending)
                    {
                        hasSingleAsc = true;
                        break;
                    }
                    if (pi.Columns.Count >= 2
                        && !pi.Unique(whereIdxRules)
                        && pi.Columns[^1].PhysicalNumber == orderCol.PhysicalNumber
                        && !pi.Columns[^1].Ascending
                        && CompositeIndexSeek.MatchesCompoundPrefixForOrderColumn(plan, database, parameters, pi))
                    {
                        hasCompoundDescOnOrderCol = true;
                    }
                }
                if (!hasSingleAsc && hasCompoundDescOnOrderCol)
                {
                    return -1;
                }
            }
            // ColumnRange uses an ascending index (or storage scan); any other WHERE uses storage order.
            return descending ? -1 : 1;
        }
        TableDefinition table = plan.Sources[0].Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        var candidates = new List<(LogicalIndex Logical, PhysicalIndex Physical)>();
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
            {
                continue;
            }
            PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
            if (pi.Columns.Count == 1
                && pi.Columns[0].PhysicalNumber == orderCol.PhysicalNumber
                && !pi.IgnoreNulls(idxRules))
            {
                candidates.Add((li, pi));
            }
        }
        if (candidates.Count == 0)
        {
            return descending ? -1 : 1;
        }
        var unique = candidates.Where(c => c.Physical.Unique(idxRules)).ToList();
        if (unique.Count > 0)
        {
            return descending ? -1 : 1;
        }
        (LogicalIndex _, PhysicalIndex chosen) = SelectCursor.PickBestIndex(candidates, static _ => 1L, database.Context.DatabaseOrder, out bool collationDisagrees);
        if (collationDisagrees)
        {
            return descending ? -1 : 1;
        }
        bool indexAscending = chosen.Columns[0].Ascending;
        bool walkForward = indexAscending != descending;
        return walkForward ? 1 : -1;
    }
}
