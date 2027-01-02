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
/// Live Family 4 <see cref="IPhysicalOperator"/> executing <c>TRANSFORM ... PIVOT ... [IN (...)]</c> crosstab
/// queries (Book v1.3 II-11 §§4, 16, 32–33; Wave R8).
/// <para>
/// Preserves dynamic and fixed <c>IN (...)</c> pivots, row headings, pivot width, ACE <c>3205</c> (>255 headers),
/// duplicate numeric fixed pivot empty results, heading-collision disambiguation, mixed Long+Text dynamic heading
/// promotion, and exact ACE pivot ordering and types.
/// </para>
/// </summary>
public sealed unsafe class CrosstabOp : IPhysicalOperator
{
    private readonly BoundSelect _bound;

    private List<NativeVariant[]>? _rows;
    private IReadOnlyList<ResultColumn>? _runtimeColumns;
    private int _rowHeadingCount;
    private int _pivotWidth;
    private int _pos;
    private bool _eof;
    private bool _disposed;

    public CrosstabOp(PhysicalPlanNode metadata, BoundSelect bound)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(bound);
        Metadata = metadata;
        _bound = bound;
    }

    public PhysicalPlanNode Metadata { get; }

    public IReadOnlyList<ResultColumn>? RuntimeColumns => _runtimeColumns;

    public int RowHeadingCount => _rowHeadingCount;

    public int PivotWidth => _pivotWidth;

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        failure = null;
        ClearOwnedRows();
        _pos = 0;
        _eof = false;
        _runtimeColumns = null;
        _rowHeadingCount = 0;
        _pivotWidth = 0;

        if (!_bound.IsCrosstab || _bound.Crosstab is null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Crosstab", "CrosstabOp requires a bound TRANSFORM ... PIVOT plan");
            return false;
        }

        IReadOnlyList<NativeVariant?>? nullableParams = null;
        if (context.Parameters.Length > 0)
        {
            var p = new NativeVariant?[context.Parameters.Length];
            for (int i = 0; i < p.Length; i++)
            {
                p[i] = context.Parameters[i];
            }
            nullableParams = p;
        }

        using SelectCursor? cursor = SelectCursor.OpenCore(
            _bound,
            context.Database,
            context.CursorKind,
            nullableParams,
            observableColumns: null,
            out failure,
            derived: false,
            queryTextRoundTrip: context.QueryTextRoundTrip,
            executionOptions: context.ExecutionOptions,
            skipDeletedRows: context.SkipDeletedRows,
            cancellationToken: context.CancellationToken);
        if (cursor is null)
        {
            return false;
        }

        _runtimeColumns = cursor.Columns;
        _rowHeadingCount = _bound.Crosstab.RowHeadingCount;
        _pivotWidth = Math.Max(0, cursor.Columns.Count - _rowHeadingCount);

        int width = cursor.Columns.Count;
        var rows = new List<NativeVariant[]>();
        try
        {
            cursor.MoveFirst();
            while (!cursor.Eof)
            {
                if (cursor.FetchFailure is { } ff)
                {
                    failure = ff;
                    DisposeRows(rows);
                    return false;
                }
                var cells = new NativeVariant[width];
                for (int c = 0; c < width; c++)
                {
                    if (!cursor.Read(c, out NativeVariant v, out SqlFailure? rf, anyOrder: true, out _))
                    {
                        for (int k = 0; k < c; k++)
                        {
                            SelectValues.Clear(ref cells[k]);
                        }
                        failure = rf;
                        DisposeRows(rows);
                        return false;
                    }
                    cells[c] = SelectValues.Copy(v);
                }
                rows.Add(cells);
                cursor.MoveNext();
            }
            if (cursor.FetchFailure is { } endFail)
            {
                failure = endFail;
                DisposeRows(rows);
                return false;
            }
        }
        catch
        {
            DisposeRows(rows);
            throw;
        }

        _rows = rows;
        context.MarkOperatorExecuted(Metadata.OperatorId);
        if (context.TryCounters(Metadata.OperatorId) is { } counters)
        {
            counters.AddOutputOccurrences(rows.Count);
        }
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        if (_eof || _rows is null || _pos >= _rows.Count)
        {
            _eof = true;
            row = default;
            return PullStatus.End;
        }
        int idx = _pos++;
        NativeVariant[] vals = _rows[idx];
        _rows[idx] = [];
        row = PhysicalRow.FromValues(vals, idx);
        return PullStatus.Row;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ClearOwnedRows();
    }

    private void ClearOwnedRows()
    {
        if (_rows is not null)
        {
            DisposeRows(_rows);
            _rows = null;
        }
    }

    private static void DisposeRows(List<NativeVariant[]> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            NativeVariant[] cells = rows[i];
            for (int c = 0; c < cells.Length; c++)
            {
                SelectValues.Clear(ref cells[c]);
            }
        }
        rows.Clear();
    }

    // -------------------------------------------------------------------------
    // Cursor-Host Live Cutover (Retires SelectCursor.Preparer.CrosstabMaterialize)
    // -------------------------------------------------------------------------

    internal static List<ResultRow>? ExecuteForCursor(IFamily4ExecutionHost host, out SqlFailure? failure)
    {
        List<ResultRow>? roots = host.Qualifying(out failure);
        if (roots is null)
        {
            return null;
        }
        BoundSelect plan = host.Plan;
        BoundCrosstab xtab = plan.Crosstab!;
        int keys = plan.Keys.Count;
        List<AggregateSpec> aggregates = plan.Aggregates;
        int rowAggCount = xtab.RowAggregateCount;
        int xtabAggCount = aggregates.Count - rowAggCount;
        int slotWidth = keys + aggregates.Count;
        host.SlotWidth = slotWidth;
        List<NativeVariant> slots = host.Slots;
        TextCollation? collation = plan.Context.DatabaseOrder;

        HashSet<ColumnDescriptor>? mixedBigIntSumColumns = AggregateEvaluator.FindMixedBigIntSumColumns(aggregates);

        DatabaseCollation? groupCollation = collation as DatabaseCollation;
        bool useGroupComposite = keys > 0 && groupCollation is not null;
        var groupCommons = new VarType[keys];
        var groupGuid = new bool[keys];
        var groupBareType = new byte?[keys];
        var groupExtent = new TextKeyExtent[keys];
        for (int k = 0; k < keys; k++)
        {
            byte? bareType = plan.Keys[k].BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
            groupGuid[k] = Family2ExecutionHelpers.IsGuidGroupKey(plan, k);
            groupBareType[k] = bareType;
            groupExtent[k] = (plan.KeyMemoPrefix[k] || bareType is NativeTypes.Text or NativeTypes.Memo)
                ? TextKeyExtent.IndexedPrefix
                : TextKeyExtent.WholeSeekArgument;
        }
        var groupCompositeKeys = new GroupCompositeKeyStore();
        NativeVariant[] probe = new NativeVariant[Math.Max(keys, 1)];

        var sortedGroups = new List<int>();
        var rowStates = new List<AggregateState>();
        var cellStates = new Dictionary<(int Group, int Bucket), AggregateState[]>();
        var dynBuckets = new List<(NativeVariant Key, string Heading, int BucketIndex)>();
        bool dynHeadingTextMode = false;
        NativeVariant[]? fixedTextVariants = null;
        if (xtab.PivotIn is { } fixedIn)
        {
            fixedTextVariants = new NativeVariant[fixedIn.Count];
            for (int i = 0; i < fixedIn.Count; i++)
            {
                if (fixedIn[i].Kind is PivotInMatchKind.Text or PivotInMatchKind.NumberOrText && fixedIn[i].TextValue is { } txt)
                {
                    nint bstr = Bstrs.FromUnits(txt.Length, txt, static (dest, s) => s.AsSpan().CopyTo(dest));
                    fixedTextVariants[i] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
                }
            }
        }

        SqlFailure? unprobedMixedBigInt = null;
        var keyEvaluators = new ExpressionEvaluator[keys];
        var aggArgEvaluators = new ExpressionEvaluator?[aggregates.Count];
        SelectProjectionCoercer.ConditionalEvaluators?[]? aggCondEvaluators = HashAggregateOp.CreateAggConditionalEvaluators(plan);
        using ExpressionEvaluator pivotEval = xtab.Pivot.CreateEvaluator();
        using ExpressionEvaluator transformEval = xtab.Transform.CreateEvaluator();
        try
        {
            for (int k = 0; k < keys; k++)
            {
                keyEvaluators[k] = plan.Keys[k].CreateEvaluator();
            }
            for (int a = 0; a < aggregates.Count; a++)
            {
                aggArgEvaluators[a] = aggregates[a].Argument?.CreateEvaluator();
            }
            foreach (ResultRow root in roots)
            {
                host.Stand(root);
                for (int k = 0; k < keys; k++)
                {
                    ExpressionProgram key = plan.Keys[k];
                    ExpressionEvaluator keyEval = keyEvaluators[k];
                    if (!keyEval.Evaluate(host))
                    {
                        Family2ExecutionHelpers.ClearProbe(probe, k);
                        failure = host.At(keyEval.LastFailure!);
                        return null;
                    }
                    if (keyEval.ValueIsExtendedDateTime && key.UsesDomainFunctions)
                    {
                        Family2ExecutionHelpers.ClearProbe(probe, k);
                        failure = SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.ExtendedDateTimeProjection",
                            "GROUP BY over a DATETIME2 domain-function expression is not recorded");
                        return null;
                    }
                    if (plan.KeyCoerceToText[k] && keyEval.Value.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty && (keyEval.ValueIsExtendedDateTime || keyEval.Value.Vt != (ushort)VarType.Bstr))
                    {
                        if (!SelectProjectionCoercer.TryProjectValue(keyEval.Value, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, keyEval.ValueIsExtendedDateTime))
                        {
                            Family2ExecutionHelpers.ClearProbe(probe, k);
                            failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY text coercion failed");
                            return null;
                        }
                        probe[k] = asText;
                        continue;
                    }
                    if (plan.KeyMemoPrefix[k] && plan.KeyReferenced[k] && keyEval.Value.Vt == (ushort)VarType.Bstr && Bstrs.Chars(keyEval.Value.Pointer).Length > 255)
                    {
                        Family2ExecutionHelpers.ClearProbe(probe, k);
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.GroupByLongValue", "projected GROUP BY Memo longer than 255 units (qualified.md R-SORT-3 Length510)");
                        return null;
                    }
                    probe[k] = SelectValues.Copy(keyEval.Value);
                }

                int probeKeyLen = 0;
                if (useGroupComposite
                    && !AggregateEvaluator.TryEncodeGroupCompositeKey(probe, keys, groupCollation, groupCommons, groupGuid, groupBareType, groupExtent, ref groupCompositeKeys, out probeKeyLen))
                {
                    useGroupComposite = false;
                    if (sortedGroups.Count > 1)
                    {
                        var relCmp = new SqlKeyComparer(collation, Family2ExecutionHelpers.BuildGroupKeySpecs(plan), useCompositeIndexKeys: false);
                        if (!GroupRelationalHashStore.TrySortGroupIdsRelational(sortedGroups, slots, slotWidth, keys, relCmp, out failure))
                        {
                            Family2ExecutionHelpers.ClearProbe(probe, keys);
                            return null;
                        }
                    }
                }

                ReadOnlySpan<byte> probeKeySpan = useGroupComposite ? groupCompositeKeys.ProbeSpan(probeKeyLen) : default;
                int lo = 0, hi = sortedGroups.Count;
                int group = -1;
                while (lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    int cmp = 0;
                    if (useGroupComposite)
                    {
                        cmp = IndexKeys.Compare(probeKeySpan, groupCompositeKeys.KeyOf(sortedGroups[mid]));
                    }
                    else
                    {
                        for (int k = 0; k < keys && cmp == 0; k++)
                        {
                            bool ok = groupGuid[k]
                                ? RelationalOrder.TryCompareGuid(probe[k], slots[(sortedGroups[mid] * slotWidth) + k], out cmp)
                                : plan.KeyMemoPrefix[k]
                                    ? RelationalOrder.TryComparePrefix(probe[k], slots[(sortedGroups[mid] * slotWidth) + k], collation, 255, out cmp)
                                    : RelationalOrder.TryCompare(probe[k], slots[(sortedGroups[mid] * slotWidth) + k], collation, out cmp);
                            if (!ok)
                            {
                                Family2ExecutionHelpers.ClearProbe(probe, keys);
                                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY over values the relational order does not rank");
                                return null;
                            }
                        }
                    }
                    if (cmp == 0)
                    {
                        group = sortedGroups[mid];
                        break;
                    }
                    if (cmp < 0)
                    {
                        hi = mid;
                    }
                    else
                    {
                        lo = mid + 1;
                    }
                }
                if (group < 0)
                {
                    group = slots.Count / Math.Max(1, slotWidth);
                    for (int i = 0; i < slotWidth; i++)
                    {
                        slots.Add(default);
                    }
                    for (int a = 0; a < rowAggCount; a++)
                    {
                        rowStates.Add(default);
                    }
                    for (int k = 0; k < keys; k++)
                    {
                        slots[(group * slotWidth) + k] = probe[k];
                        probe[k] = default;
                    }
                    if (useGroupComposite)
                    {
                        groupCompositeKeys.AddKey(probeKeySpan);
                    }
                    sortedGroups.Insert(lo, group);
                }
                Family2ExecutionHelpers.ClearProbe(probe, keys);

                if (!pivotEval.Evaluate(host))
                {
                    failure = host.At(pivotEval.LastFailure!);
                    return null;
                }
                NativeVariant pivotVal = pivotEval.Value;
                int bucketIndex;
                if (xtab.PivotIn is { } fixedEntries)
                {
                    bool isDt2Pivot = xtab.PivotDaoType == 26 || pivotEval.ValueIsExtendedDateTime;
                    bucketIndex = MatchFixedPivotBucket(pivotVal, fixedEntries, fixedTextVariants!, collation, isDt2Pivot, out failure);
                    if (failure is not null)
                    {
                        return null;
                    }
                }
                else
                {
                    bool isGuidPivot = xtab.PivotDaoType == 15 || xtab.Pivot.BareField?.Column.TypeCode == NativeTypes.Guid;
                    if (!FindOrInsertDynamicPivotBucket(plan, collation, pivotVal, dynBuckets, ref dynHeadingTextMode, isGuidPivot, out bucketIndex, out failure))
                    {
                        return null;
                    }
                }

                for (int a = 0; a < rowAggCount; a++)
                {
                    if (!AggregateEvaluator.Step(plan, host, aggregates[a], aggArgEvaluators[a], ref CollectionsMarshal.AsSpan(rowStates)[(group * rowAggCount) + a], mixedBigIntSumColumns, ref unprobedMixedBigInt, host.At, out failure, aggCondEvaluators?[a]))
                    {
                        return null;
                    }
                }

                if (bucketIndex >= 0)
                {
                    if (!cellStates.TryGetValue((group, bucketIndex), out AggregateState[]? cell))
                    {
                        cell = new AggregateState[xtabAggCount];
                        cellStates[(group, bucketIndex)] = cell;
                    }
                    for (int a = 0; a < xtabAggCount; a++)
                    {
                        if (!AggregateEvaluator.Step(plan, host, aggregates[rowAggCount + a], aggArgEvaluators[rowAggCount + a], ref cell[a], mixedBigIntSumColumns, ref unprobedMixedBigInt, host.At, out failure, aggCondEvaluators?[rowAggCount + a]))
                        {
                            return null;
                        }
                    }
                }
            }

            if (unprobedMixedBigInt is not null)
            {
                failure = unprobedMixedBigInt;
                return null;
            }

            List<(NativeVariant Key, string Heading, int BucketIndex)> uniqueDynBuckets = dynBuckets;
            if (xtab.PivotIn is null && dynBuckets.Count > 1)
            {
                // r-q-expr-sql/pivot-typed-collisions (rs0 seq 19-74, qualified.md:2643):
                // Distinct keys whose sanitized headings collide (e.g. ' 1' and '1') keep separate
                // aggregate buckets and collapse to the first sorted bucket rather than summing.
                uniqueDynBuckets = new List<(NativeVariant Key, string Heading, int BucketIndex)>(dynBuckets.Count);
                var seenHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach ((NativeVariant Key, string Heading, int BucketIndex) entry in dynBuckets)
                {
                    if (seenHeadings.Add(entry.Heading))
                    {
                        uniqueDynBuckets.Add(entry);
                    }
                }
            }

            int pivotCount = xtab.PivotIn?.Count ?? uniqueDynBuckets.Count;
            int totalCols = xtab.RowHeadingCount + pivotCount;
            if (totalCols > 255)
            {
                failure = SqlFailure.Ace(SqlPhase.Open, 3205, $"Too many crosstab column headers ({totalCols}).");
                return null;
            }

            bool emptyFixedCollision = xtab.PivotIn is { Count: > 1 } fixedPivotList && HasDuplicateNumericFixedPivot(fixedPivotList, xtab.PivotDaoType);
            List<ResultRow> rows;
            if (emptyFixedCollision)
            {
                // r-sql-13b/pivot-in-list-forms (qs14 seq 1117-1138):
                // Distinct fixed IN headings whose coerced numeric values collide (e.g. IN (1.0, 1)) emit headers with 0 rows.
                rows = [];
            }
            else
            {
                int groupCount = slots.Count / Math.Max(1, slotWidth);
                for (int g = 0; g < groupCount; g++)
                {
                    for (int a = 0; a < rowAggCount; a++)
                    {
                        slots[(g * slotWidth) + keys + a] = AggregateEvaluator.Finish(plan, aggregates[a], ref CollectionsMarshal.AsSpan(rowStates)[(g * rowAggCount) + a], out failure);
                        if (failure is not null)
                        {
                            return null;
                        }
                    }
                }

                rows = new List<ResultRow>(sortedGroups.Count);
                foreach (int g in sortedGroups)
                {
                    rows.Add(new ResultRow(default, g, rows.Count));
                }
                if (plan.Order.Count > 0)
                {
                    using SortOp.CursorSortResult? xtabSort = SortOp.ExecuteForCursor(host, rows, out failure);
                    if (xtabSort is null)
                    {
                        return null;
                    }
                    rows = xtabSort.Rows;
                }
            }

            int rowHeadingCount = xtab.RowHeadingCount;
            host.RowHeadingCount = rowHeadingCount;
            host.PivotWidth = pivotCount;
            var runtimeCols = new ResultColumn[totalCols];
            HashSet<string>? pivotInHeadings = null;
            if (xtab.PivotIn is { } pivotInList)
            {
                pivotInHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (BoundPivotInEntry entry in pivotInList)
                {
                    pivotInHeadings.Add(entry.Heading);
                }
            }
            for (int i = 0; i < rowHeadingCount; i++)
            {
                ResultColumn col = plan.ColumnList[i];
                if (pivotInHeadings is not null
                    && !col.HasExplicitAlias
                    && col.SourceColumn is { SourceIndex: int src }
                    && !string.IsNullOrEmpty(col.SourceTable)
                    && string.Equals(plan.Sources[src].ScopeName, plan.Sources[src].TableName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(col.Name, col.SourceField, StringComparison.OrdinalIgnoreCase)
                    && pivotInHeadings.Contains(col.Name))
                {
                    // r-sql-13b/pivot-in-list-forms (calls 65, 67[0].0): an unaliased row-heading column from an
                    // unaliased table whose name collides case-insensitively with a PIVOT IN(...) heading is
                    // qualified as "Table.Column".
                    col = col.WithName($"{col.SourceTable}.{col.Name}");
                }
                runtimeCols[i] = col;
            }
            for (int p = 0; p < pivotCount; p++)
            {
                string heading = xtab.PivotIn is { } f ? f[p].Heading : uniqueDynBuckets[p].Heading;
                runtimeCols[rowHeadingCount + p] = xtab.TransformTemplate.WithName(heading);
            }
            host.RuntimeColumns = runtimeCols;

            NativeVariant[] oldConstants = host.Constants;
            bool[] oldConstantIsGuid = host.ConstantIsGuid;
            int?[] oldTypes = host.Types;
            string?[] oldOpen = host.TypeOpen;
            SqlFailure?[] oldReads = host.Reads;
            var newConstants = new NativeVariant[totalCols];
            var newConstantIsGuid = new bool[totalCols];
            var newTypes = new int?[totalCols];
            var newOpen = new string?[totalCols];
            var newReads = new SqlFailure?[totalCols];
            Array.Copy(oldConstants, newConstants, rowHeadingCount);
            Array.Copy(oldConstantIsGuid, newConstantIsGuid, rowHeadingCount);
            Array.Copy(oldTypes, newTypes, rowHeadingCount);
            Array.Copy(oldOpen, newOpen, rowHeadingCount);
            Array.Copy(oldReads, newReads, rowHeadingCount);
            for (int p = 0; p < pivotCount; p++)
            {
                newTypes[rowHeadingCount + p] = xtab.TransformTemplate.FieldType;
                newOpen[rowHeadingCount + p] = xtab.TransformTemplate.TypeOpen;
            }
            host.Constants = newConstants;
            host.ConstantIsGuid = newConstantIsGuid;
            host.Types = newTypes;
            host.TypeOpen = newOpen;
            host.Reads = newReads;

            var pivotCells = new NativeVariant[rows.Count * pivotCount];
            Array.Fill(pivotCells, new NativeVariant { Vt = (ushort)VarType.Null });
            host.PivotCells = pivotCells;

            for (int r = 0; r < rows.Count; r++)
            {
                int g = rows[r].Group;
                host.CurrentGroup = g;
                for (int p = 0; p < pivotCount; p++)
                {
                    int bucketIdx = xtab.PivotIn is not null ? p : uniqueDynBuckets[p].BucketIndex;
                    if (!cellStates.TryGetValue((g, bucketIdx), out AggregateState[]? cell))
                    {
                        continue;
                    }
                    for (int a = 0; a < xtabAggCount; a++)
                    {
                        slots[(g * slotWidth) + keys + rowAggCount + a] = AggregateEvaluator.Finish(plan, aggregates[rowAggCount + a], ref cell[a], out failure);
                        if (failure is not null)
                        {
                            return null;
                        }
                    }
                    if (!transformEval.Evaluate(host))
                    {
                        failure = host.At(transformEval.LastFailure!);
                        return null;
                    }
                    NativeVariant cellVal;
                    SqlFailure? projFailure = null;
                    if (xtab.TransformTemplate.Origin == ColumnOrigin.Expression
                        && SelectProjectionCoercer.TryProjectValue(transformEval.Value, xtab.TransformTemplate.FieldType, plan.Context, SqlPhase.Open, out NativeVariant projected, out projFailure, transformEval.ValueIsExtendedDateTime))
                    {
                        cellVal = projected;
                    }
                    else if (projFailure is not null)
                    {
                        failure = projFailure;
                        return null;
                    }
                    else
                    {
                        cellVal = SelectValues.Copy(transformEval.Value);
                    }
                    pivotCells[(r * pivotCount) + p] = cellVal;
                    for (int a = 0; a < xtabAggCount; a++)
                    {
                        SelectValues.Clear(ref CollectionsMarshal.AsSpan(slots)[(g * slotWidth) + keys + rowAggCount + a]);
                    }
                }
            }
            if (host.LivePlanTracker is { } xtabTracker)
            {
                int opId = host.ResolveOperatorId(PlanOperatorKind.Crosstab);
                xtabTracker.MarkOperatorExecuted(opId);
                if (xtabTracker.TryGetCounters(opId, out PlanOperatorExecutionCounters? counters))
                {
                    counters!.AddInputOccurrences(roots.Count);
                    counters.AddOutputOccurrences(rows.Count);
                }
            }
            return rows;
        }
        finally
        {
            SelectProjectionCoercer.DisposeEvaluators(keyEvaluators);
            SelectProjectionCoercer.DisposeEvaluators(aggArgEvaluators);
            HashAggregateOp.DisposeConditionalEvaluators(aggCondEvaluators);
            Family2ExecutionHelpers.ClearProbe(probe, keys);
            groupCompositeKeys.Dispose();
            if (fixedTextVariants is not null)
            {
                for (int i = 0; i < fixedTextVariants.Length; i++)
                {
                    SelectValues.Clear(ref fixedTextVariants[i]);
                }
            }
            for (int i = 0; i < dynBuckets.Count; i++)
            {
                NativeVariant k = dynBuckets[i].Key;
                SelectValues.Clear(ref k);
            }
            for (int i = 0; i < rowStates.Count; i++)
            {
                SelectValues.Clear(ref CollectionsMarshal.AsSpan(rowStates)[i].Value);
            }
            foreach (AggregateState[] cell in cellStates.Values)
            {
                for (int a = 0; a < cell.Length; a++)
                {
                    SelectValues.Clear(ref cell[a].Value);
                }
            }
        }
    }

    internal static bool HasDuplicateNumericFixedPivot(IReadOnlyList<BoundPivotInEntry> entries, int? pivotDaoType)
    {
        bool useFloatEquality = pivotDaoType is 6 or 7;
        var seenDec = new HashSet<decimal>();
        var seenDouble = new HashSet<double>();
        foreach (BoundPivotInEntry entry in entries)
        {
            if (entry.Kind is PivotInMatchKind.Number or PivotInMatchKind.NumberOrText)
            {
                if (!useFloatEquality && entry.DecimalValue is decimal dv)
                {
                    if (!seenDec.Add(dv))
                    {
                        return true;
                    }
                }
                else if (!seenDouble.Add(entry.NumValue))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static nint AllocBstr(string text) =>
        Bstrs.FromUnits(text.Length, text, static (dest, s) => s.AsSpan().CopyTo(dest));

    internal static bool FindOrInsertDynamicPivotBucket(
        BoundSelect plan,
        TextCollation? collation,
        in NativeVariant pivotVal,
        List<(NativeVariant Key, string Heading, int BucketIndex)> dynBuckets,
        ref bool headingTextMode,
        bool isGuidPivot,
        out int bucketIndex,
        out SqlFailure? failure)
    {
        failure = null;
        NativeVariant probe = pivotVal;
        NativeVariant ownedText = default;
        // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m34..m38):
        // PIVOT over mixed Double/Currency/Date/Boolean/Decimal/BigInt/Int/Byte + Text coerces all non-text
        // pivot values to their formatted heading text and merges/orders by heading text collation.
        static bool IsDynamicPivotNumericMixVarType(ushort vt) => vt is (ushort)VarType.Bool
            or (ushort)VarType.UI1 or (ushort)VarType.I2 or (ushort)VarType.I4 or (ushort)VarType.I8
            or (ushort)VarType.R4 or (ushort)VarType.R8
            or (ushort)VarType.Currency or (ushort)VarType.Date or (ushort)VarType.Decimal;
        try
        {
            if (headingTextMode && pivotVal.Vt is not ((ushort)VarType.Null or (ushort)VarType.Empty or (ushort)VarType.Bstr))
            {
                if (!IsDynamicPivotNumericMixVarType(pivotVal.Vt))
                {
                    bucketIndex = -1;
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "PIVOT over mixed heading types beyond numeric/date/bool and text");
                    return false;
                }
                string h = CrosstabHeading.FormatRuntimeValue(pivotVal, plan.Context, out _);
                ownedText = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = AllocBstr(h) };
                probe = ownedText;
            }
            int lo = 0, hi = dynBuckets.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                bool compared = isGuidPivot
                    ? RelationalOrder.TryCompareGuid(probe, dynBuckets[mid].Key, out int cmp)
                    : RelationalOrder.TryCompare(probe, dynBuckets[mid].Key, collation, out cmp);
                if (!compared)
                {
                    // r-fix-expr-sql/pivot-headings-clean call 61: PIVOT IIf(ID Mod 2 = 0, PN, CStr(PN)) mixes Long (VT_I4)
                    // and BSTR values; promote dynamic pivot keys to heading text and merge/order by heading text.
                    bool mixedLongAndText = !isGuidPivot
                        && !headingTextMode
                        && ((pivotVal.Vt == (ushort)VarType.Bstr && IsDynamicPivotNumericMixVarType(dynBuckets[mid].Key.Vt))
                            || (dynBuckets[mid].Key.Vt == (ushort)VarType.Bstr && IsDynamicPivotNumericMixVarType(pivotVal.Vt)))
                        && dynBuckets.All(static b => b.Key.Vt is (ushort)VarType.Null or (ushort)VarType.Empty or (ushort)VarType.Bstr || IsDynamicPivotNumericMixVarType(b.Key.Vt));
                    if (mixedLongAndText)
                    {
                        headingTextMode = true;
                        for (int i = 0; i < dynBuckets.Count; i++)
                        {
                            (NativeVariant oldKey, string oldHeading, int oldIdx) = dynBuckets[i];
                            if (oldKey.Vt is not ((ushort)VarType.Null or (ushort)VarType.Empty or (ushort)VarType.Bstr))
                            {
                                SelectValues.Clear(ref oldKey);
                                NativeVariant textKey = new() { Vt = (ushort)VarType.Bstr, Pointer = AllocBstr(oldHeading) };
                                dynBuckets[i] = (textKey, oldHeading, oldIdx);
                            }
                        }
                        dynBuckets.Sort((a, b) => RelationalOrder.TryCompare(a.Key, b.Key, collation, out int c) ? c : 0);
                        return FindOrInsertDynamicPivotBucket(plan, collation, pivotVal, dynBuckets, ref headingTextMode, isGuidPivot, out bucketIndex, out failure);
                    }
                    bucketIndex = -1;
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "PIVOT over values the relational order does not rank");
                    return false;
                }
                if (cmp == 0)
                {
                    bucketIndex = dynBuckets[mid].BucketIndex;
                    return true;
                }
                if (cmp < 0)
                {
                    hi = mid;
                }
                else
                {
                    lo = mid + 1;
                }
            }
            string heading = CrosstabHeading.FormatRuntimeValue(pivotVal, plan.Context, out _);
            bucketIndex = dynBuckets.Count;
            dynBuckets.Insert(lo, (SelectValues.Copy(probe), heading, bucketIndex));
            return true;
        }
        finally
        {
            SelectValues.Clear(ref ownedText);
        }
    }

    internal static int MatchFixedPivotBucket(
        in NativeVariant pivotVal,
        IReadOnlyList<BoundPivotInEntry> entries,
        NativeVariant[] textVariants,
        TextCollation? collation,
        bool isExtendedDateTimePivot,
        out SqlFailure? failure)
    {
        failure = null;
        bool isNull = pivotVal.Vt is (ushort)VarType.Null or (ushort)VarType.Empty;
        bool hasDecodedDt2 = false;
        ExtendedDateTimeValue decodedDt2 = default;
        if (!isNull && isExtendedDateTimePivot && pivotVal.Vt == (ushort)(VarType.Array | VarType.UI1) && pivotVal.Pointer != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(pivotVal.Pointer);
            if (shape.Length == 1 && shape[0].Count == ExtendedDateTimeCodec.PayloadBytes)
            {
                byte* ptr = (byte*)SafeArrays.ElementPointer(pivotVal.Pointer, shape[0].Lower);
                hasDecodedDt2 = ExtendedDateTimeCodec.TryDecode(new ReadOnlySpan<byte>(ptr, ExtendedDateTimeCodec.PayloadBytes), out decodedDt2);
            }
        }
        for (int i = 0; i < entries.Count; i++)
        {
            BoundPivotInEntry e = entries[i];
            switch (e.Kind)
            {
                case PivotInMatchKind.Null:
                    if (isNull)
                    {
                        return i;
                    }
                    break;
                case PivotInMatchKind.Boolean when !isNull:
                    if (pivotVal.Vt == (ushort)VarType.Bool)
                    {
                        if (((short)pivotVal.Int64 != 0) == e.BoolValue)
                        {
                            return i;
                        }
                    }
                    else if (pivotVal.Vt == (ushort)VarType.Decimal)
                    {
                        if ((OwnedVariant.ReadDecimal(pivotVal).ToDecimal() != 0m) == e.BoolValue)
                        {
                            return i;
                        }
                    }
                    else if (RelationalOrder.Number(pivotVal, out double bd) && (bd != 0) == e.BoolValue)
                    {
                        return i;
                    }
                    break;
                case PivotInMatchKind.Date when !isNull:
                    if (pivotVal.Vt == (ushort)VarType.Date && pivotVal.Double == e.DateOaValue)
                    {
                        return i;
                    }
                    if (hasDecodedDt2
                        && ExtendedDateTimeCodec.TryFromOleDate(e.DateOaValue, out ExtendedDateTimeValue targetDt)
                        && decodedDt2.CompareTo(targetDt) == 0)
                    {
                        return i;
                    }
                    break;
                case PivotInMatchKind.Number when !isNull:
                    if (MatchesFixedNumericPivot(pivotVal, e))
                    {
                        return i;
                    }
                    break;
                case PivotInMatchKind.Text when !isNull:
                    if (pivotVal.Vt == (ushort)VarType.Bstr
                        && RelationalOrder.TryCompare(pivotVal, textVariants[i], collation, out int tc)
                        && tc == 0)
                    {
                        return i;
                    }
                    break;
                case PivotInMatchKind.NumberOrText when !isNull:
                    if (pivotVal.Vt == (ushort)VarType.Bstr)
                    {
                        if (RelationalOrder.TryCompare(pivotVal, textVariants[i], collation, out int ntc) && ntc == 0)
                        {
                            return i;
                        }
                    }
                    else if (MatchesFixedNumericPivot(pivotVal, e))
                    {
                        return i;
                    }
                    break;
            }
        }
        return -1;
    }

    internal static bool MatchesFixedNumericPivot(in NativeVariant pivotVal, BoundPivotInEntry entry)
    {
        if (pivotVal.Vt == (ushort)VarType.Decimal)
        {
            decimal pv = OwnedVariant.ReadDecimal(pivotVal).ToDecimal();
            return entry.DecimalValue is decimal dv ? pv == dv : (double)pv == entry.NumValue;
        }
        if (pivotVal.Vt == (ushort)VarType.I8 && entry.DecimalValue is decimal dvI8)
        {
            return (decimal)pivotVal.Int64 == dvI8;
        }
        return RelationalOrder.Number(pivotVal, out double nd) && nd == entry.NumValue;
    }
}
