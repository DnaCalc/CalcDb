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
/// Internal execution bridge allowing <see cref="SelectCursorPreparer"/> to delegate Family 4
/// (<c>UNION</c>/<c>UNION ALL</c>, <c>TRANSFORM ... PIVOT</c>, and subquery evaluation) to live
/// <see cref="IPhysicalOperator"/>s under <c>src/CalcDb.Sql/Execution/</c> (Master Plan §§5.3–5.4, Wave R8).
/// </summary>
internal interface IFamily4ExecutionHost : IFamily3ExecutionHost
{
    bool[]? ObservableColumns { get; }
    int? DerivedRowLimit { get; }
    Dictionary<int, SqlFailure>? UnionRowMoveFailures { get; set; }

    IReadOnlyList<ResultColumn> RuntimeColumns { get; set; }
    NativeVariant[]? PivotCells { get; set; }
    int RowHeadingCount { get; set; }
    int PivotWidth { get; set; }

    new NativeVariant[] Constants { get; set; }
    bool[] ConstantIsGuid { get; set; }
    new int?[] Types { get; set; }
    string?[] TypeOpen { get; set; }
    new SqlFailure?[] Reads { get; set; }

    List<ResultRow>? Qualifying(out SqlFailure? failure);
    SubqueryExecutionCache GetOrCreateSubqueryCache();
    void RecordSpillDetails(PlanOperatorKind opKind, long tempWriteBytes, long tempReadBytes, long runPartitionCount, long peakOwnerBytes);
}

/// <summary>
/// Live Family 4 <see cref="IPhysicalOperator"/> executing <c>UNION</c> / <c>UNION ALL</c> queries
/// (Book v1.3 II-11 §§4, 15, 32–33; qualified.md SQL-UNION-01..04, PAR-ORDER, SQL-EQ representative; Wave R8).
/// <para>
/// Preserves exact ACE union column type unification, decimal rescaling, Memo 255-unit truncation on distinct
/// <c>UNION</c>, deferred <c>Null -> False</c> coercion on ordered Yes/No unions, raw-bytes text conversion on
/// Null-first distinct unions, <c>UnionRowMoveFailures</c> (ACE 3071 on <c>MoveNext</c>), <c>derivedRowLimit</c>
/// early stop on <c>UNION ALL</c>, and spillable <c>UNION</c> deduplication via <see cref="SpillableHashDistinct"/>.
/// </para>
/// </summary>
public sealed unsafe class SetOp : IPhysicalOperator
{
    private readonly BoundSelect _bound;
    private readonly int? _derivedRowLimit;
    private readonly bool _isDerivedTable;

    private List<NativeVariant[]>? _rows;
    private int _pos;
    private bool _eof;
    private bool _disposed;

    public SetOp(
        PhysicalPlanNode metadata,
        BoundSelect bound,
        int? derivedRowLimit = null,
        bool isDerivedTable = false)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(bound);
        Metadata = metadata;
        _bound = bound;
        _derivedRowLimit = derivedRowLimit;
        _isDerivedTable = isDerivedTable;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool DidSpill { get; private set; }

    public long SpillTempWriteBytes { get; private set; }

    public long SpillRunPartitionCount { get; private set; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        failure = null;
        ClearOwnedRows();
        _pos = 0;
        _eof = false;
        DidSpill = false;
        SpillTempWriteBytes = 0;
        SpillRunPartitionCount = 0;

        if (!_bound.IsUnion || _bound.Arms is not { Count: > 0 })
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionType", "SetOp requires a bound UNION / UNION ALL plan");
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
            elideOrderBy: false,
            isDerivedTable: _isDerivedTable,
            derivedRowLimit: _derivedRowLimit,
            skipDeletedRows: context.SkipDeletedRows,
            cancellationToken: context.CancellationToken);
        if (cursor is null)
        {
            return false;
        }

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

        if (cursor.HasLivePlanTracker)
        {
            SqlPlanCounterExport exp = cursor.CaptureInstalledPlanDiagnostic().ExportSqlPlanCounters();
            SpillTempWriteBytes = exp.SpillBytes;
            SpillRunPartitionCount = exp.SpillFiles;
            DidSpill = exp.SpillBytes > 0 || exp.SpillFiles > 0;
        }

        _rows = rows;
        context.MarkOperatorExecuted(Metadata.OperatorId);
        if (context.TryCounters(Metadata.OperatorId) is { } counters)
        {
            counters.AddOutputOccurrences(rows.Count);
            if (context.Tracker is not null && context.ExecutionOptions?.PlanTracker is null && DidSpill)
            {
                if (SpillTempWriteBytes > 0)
                {
                    counters.AddTempWriteBytes(SpillTempWriteBytes);
                }
                if (SpillRunPartitionCount > 0)
                {
                    counters.AddRunPartitionCount(SpillRunPartitionCount);
                }
            }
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
    // Cursor-Host Live Cutover (Retires SelectCursor.Preparer.Union & Helpers)
    // -------------------------------------------------------------------------

    /// <summary>
    /// A union (II-11 §15; qualified.md SQL-UNION-01..04, PAR-ORDER, SQL-EQ representative): each arm is opened as a
    /// snapshot with the statement's parameter values and read in its own order, each value converted to its output
    /// column's type into a union row. The operators apply left to right: UNION ALL appends the arm's rows, UNION then
    /// keeps one of each set of rows equal under the relational order in every column, the first in that order, and
    /// lists them ascending (r-sql-1/union-mixed-tokens: A UNION B UNION ALL C keeps C's duplicate). A value an arm
    /// fails to read fails the open of a statement whose operators are all UNION (r-sql-1/union-error-order, 3464); with
    /// UNION ALL the row raises at MoveNext and then reads Null, which is named here. The order of an arm whose own
    /// order is not identified reaches the output only through UNION ALL, as a run.
    /// </summary>
    internal static List<ResultRow>? ExecuteForCursor(IFamily4ExecutionHost host, out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        if (plan.Order.Count > 0 && plan.ColumnList.Any(static c => c.Union.RawBytesSource != VarType.Empty))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionType", "ORDER BY on a Null-first distinct UNION over a non-text type is not recorded");
            return null;
        }
        List<BoundSelect> arms = plan.Arms!;
        int width = plan.ColumnList.Count;
        host.SlotWidth = width;
        // evidence/r-q83-ready-gate/sql-union-dup-name-null-text-and-yesno-null-accdb (7fd8c95899.a1 calls 38-42):
        // single-column ordered (ASC) distinct UNION over Yes/No + Null keeps Null distinct from False through
        // dedup and ORDER BY (Null < True (-1) < False (0)), then projects surviving Null cells as VT_BOOL 0 (False).
        // Unrecorded ordered Yes/No + Null shapes (multi-column, DESC, expression ORDER BY, TOP) stay refused;
        // unordered distinct UNION (r-q-expr-sql/union-null-first rs17 calls 262-270) keeps eager Null->False.
        bool hasNullToFalse = plan.ColumnList.Any(static c => c.Union.NullToFalse);
        bool deferNullToFalse = false;
        if (hasNullToFalse && plan.Order.Count > 0)
        {
            bool recordedOrderedShape = width == 1
                && plan.Order.Count == 1
                && !plan.Order[0].Descending
                && plan.Order[0].Program.BareSlot == 0
                && plan.Top is null;
            if (!recordedOrderedShape)
            {
                failure = SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.UnionType",
                    "ordered distinct UNION over Yes/No + Null other than single-column ascending ORDER BY is not recorded (only single-column ORDER BY 1 ASC is recorded in evidence/r-q83-ready-gate/sql-union-dup-name-null-text-and-yesno-null-accdb)");
                return null;
            }
            deferNullToFalse = true;
        }

        IReadOnlyList<NativeVariant?>? values = host.CopyNullableParameters();
        List<NativeVariant> slots = host.Slots;
        var current = new List<int>();
        var unordered = new List<(int Start, int Count)>();
        int? derivedRowLimit = host.DerivedRowLimit;

        for (int a = 0; a < arms.Count; a++)
        {
            if (derivedRowLimit is int armLimit && current.Count >= armLimit)
            {
                break;
            }
            SelectCursor? cursor = SelectCursor.OpenCore(
                arms[a],
                host.Database,
                ResultKind.Snapshot,
                values,
                observableColumns: null,
                out failure,
                executionOptions: host.ExecutionOptions,
                isDerivedTable: host.IsDerivedTable,
                skipDeletedRows: host.SkipDeletedRows,
                trackUnordered: true,
                isUnionArm: true,
                cancellationToken: host.CancellationToken);
            if (cursor is null)
            {
                return null;
            }
            int start = current.Count;
            bool armUnordered = false;
            using (cursor)
            {
                cursor.MoveFirst();
                while (!cursor.Eof)
                {
                    if (derivedRowLimit is int rowLimit && current.Count >= rowLimit)
                    {
                        break;
                    }
                    if (cursor.FetchFailure is { } fetch)
                    {
                        failure = fetch;
                        return null;
                    }
                    int row = slots.Count / width;
                    int slotsBefore = slots.Count;
                    bool rowDeleted = false;
                    for (int c = 0; c < width; c++)
                    {
                        if (!cursor.Read(c, out NativeVariant value, out SqlFailure? read, anyOrder: true, out bool rowUnordered))
                        {
                            if (host.SkipDeletedRows && read is { IsNotModelled: false, Number: 3167 })
                            {
                                rowDeleted = true;
                                break;
                            }
                            if (!read!.IsNotModelled
                                && read.Number == AceError.TypeMismatch
                                && host.Kind == ResultKind.Snapshot
                                && host.ObservableColumns is null
                                && !host.IsDerivedTable
                                && !host.IsSubquery
                                && plan.ArmAll.All(static all => all)
                                && plan.Order.Count == 0
                                && width == 1
                                && current.Count > 0)
                            {
                                // r-sql-1/union-error-order (706a77244a.a1 ue2 #16..#24, ue3 #26..#34):
                                // a top-level pure UNION ALL (no ORDER BY) opens when a non-first row fails evaluation;
                                // MoveNext into that row raises ACE 3071 (DAO.Recordset), then Value reads Null.
                                // Derived-table / subquery UNION ALL keeps NotModelled.UnionAllRowFailure when a failing
                                // row is actually reached (outer non-percent TOP N stops before unreached late arms via derivedRowLimit).
                                host.UnionRowMoveFailures ??= [];
                                host.UnionRowMoveFailures[current.Count] = SqlFailure.Ace(SqlPhase.Fetch, AceError.ExpressionTooComplex, AceError.Describe(AceError.ExpressionTooComplex));
                                slots.Add(new NativeVariant { Vt = (ushort)VarType.Null });
                                continue;
                            }
                            if (!read.IsNotModelled
                                && read.Number == AceError.TypeMismatch
                                && host.Kind == ResultKind.Snapshot
                                && host.ObservableColumns is null
                                && !host.IsDerivedTable
                                && !host.IsSubquery
                                && plan.ArmAll.All(static all => all)
                                && plan.Order.Count > 0
                                && width == 1)
                            {
                                // r-par-1/err-union-bad-late-arm (#71): top-level UNION ALL with ORDER BY materializes
                                // all arms eagerly at OpenRecordset and surfaces ACE 3464 ("Data type mismatch in criteria expression.").
                                failure = read with { Phase = SqlPhase.Open };
                                return null;
                            }
                            // Mixed UNION / UNION ALL failing arms have no retained oracle record (evidence/r-sql-1/union-error-order
                            // and evidence/r-par-1/err-union-bad-late-arm cover pure UNION and pure UNION ALL only), so any
                            // statement containing UNION ALL outside those recorded shapes stays refused as NotModelled.UnionAllRowFailure.
                            failure = read.IsNotModelled ? read with { Phase = SqlPhase.Open }
                                : plan.ArmAll.Any(all => all) ? SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionAllRowFailure", $"a failing value in a UNION ALL arm ({read}): ACE raises 3071 at MoveNext and reads Null")
                                : read with { Phase = SqlPhase.Open };
                            return null;
                        }
                        armUnordered |= rowUnordered;
                        if (ToUnion(host, value, plan.ColumnList[c].Union, out NativeVariant converted, deferNullToFalse) is { } conversion)
                        {
                            failure = conversion;
                            return null;
                        }
                        slots.Add(converted);
                    }
                    if (rowDeleted)
                    {
                        while (slots.Count > slotsBefore)
                        {
                            int at = slots.Count - 1;
                            NativeVariant tmp = slots[at];
                            SelectValues.Clear(ref tmp);
                            slots.RemoveAt(at);
                        }
                        cursor.MoveNext();
                        continue;
                    }
                    current.Add(row);
                    if (derivedRowLimit is int postLimit && current.Count >= postLimit)
                    {
                        break;
                    }
                    cursor.MoveNext();
                }
                if (cursor.FetchFailure is { } last)
                {
                    failure = last;
                    return null;
                }
            }
            if (armUnordered && current.Count - start > 1)
            {
                unordered.Add((start, current.Count - start));
            }
            if (a > 0 && !plan.ArmAll[a - 1])
            {
                for (int c = 0; c < width; c++)
                {
                    if (plan.ColumnList[c].Union.DaoType == 12)
                    {
                        // r-sql-1/union-types & union-types-mdb (319d8d2279.a1 & 63df53cfcd.a1 ut6 #56-60, row 11 = 255 'p's):
                        // distinct UNION over a Memo column truncates values to their first 255 UTF-16 code units before deduplicating.
                        TruncateUnionMemoColumn(slots, current, width, c);
                    }
                }
                current = Distinct(host, current, width, out failure);
                if (failure is not null)
                {
                    return null;
                }
                unordered.Clear();
            }
        }
        for (int c = 0; c < width; c++)
        {
            VarType rawSrc = plan.ColumnList[c].Union.RawBytesSource;
            if (rawSrc != VarType.Empty)
            {
                if (ConvertUnionColumnToRawBytesText(slots, current, width, c, rawSrc) is { } rawFail)
                {
                    failure = rawFail;
                    return null;
                }
            }
        }
        foreach ((int start, int count) in unordered)
        {
            host.AddUndecidedRun(start, count, "the row order of a union arm is not identified");
        }
        if (host.LivePlanTracker is { } unionTracker)
        {
            int opId = host.ResolveOperatorId(PlanOperatorKind.Union);
            unionTracker.MarkOperatorExecuted(opId);
            if (unionTracker.TryGetCounters(opId, out PlanOperatorExecutionCounters? counters))
            {
                counters!.AddOutputOccurrences(current.Count);
            }
        }
        List<ResultRow> rows = [.. current.Select((g, i) => new ResultRow(default, g, i))];
        if (plan.Order.Count > 0)
        {
            host.ClearUndecidedRuns();
            using SortOp.CursorSortResult? unionSort = SortOp.ExecuteForCursor(host, rows, out failure);
            if (unionSort is null)
            {
                return null;
            }
            CoerceDeferredUnionNullToFalse(plan, slots, unionSort.Rows, width);
            return unionSort.Rows;
        }
        return rows;
    }

    internal static void TruncateUnionMemoColumn(List<NativeVariant> slots, List<int> rows, int width, int column)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            int slotIdx = (rows[i] * width) + column;
            NativeVariant v = slots[slotIdx];
            if (v.Vt == (ushort)VarType.Bstr && Bstrs.Chars(v.Pointer).Length > 255)
            {
                nint truncated = Bstrs.FromUnits(255, v.Pointer, static (dest, src) => Bstrs.Chars(src)[..255].CopyTo(dest));
                SelectValues.Clear(ref v);
                slots[slotIdx] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = truncated };
            }
        }
    }

    internal static SqlFailure? ConvertUnionColumnToRawBytesText(List<NativeVariant> slots, List<int> rows, int width, int column, VarType rawSource)
    {
        int nonNullCount = 0;
        bool hasNegative = false;
        for (int i = 0; i < rows.Count; i++)
        {
            NativeVariant v = slots[(rows[i] * width) + column];
            if (v.Vt == (ushort)VarType.Null)
            {
                continue;
            }
            nonNullCount++;
            if ((rawSource == VarType.I4 && (int)v.Int64 < 0)
                || (rawSource == VarType.Currency && v.Int64 < 0))
            {
                hasNegative = true;
            }
        }
        if (nonNullCount >= 2 && (hasNegative || rawSource is VarType.R8 or VarType.Date || (rawSource == VarType.Bool && width > 1)))
        {
            return SqlFailure.Open(
                SqlPhase.Open,
                "NotModelled.UnionType",
                $"a Null first arm of a distinct UNION over {rawSource} with multiple {(hasNegative ? "including negative " : "")}values: order is not recorded");
        }
        for (int i = 0; i < rows.Count; i++)
        {
            int slotIdx = (rows[i] * width) + column;
            NativeVariant v = slots[slotIdx];
            if (v.Vt == (ushort)VarType.Null)
            {
                continue;
            }
            nint bstr = rawSource switch
            {
                VarType.Bool => Bstrs.FromUnits(0, 0, static (_, _) => { }),
                VarType.I4 => Bstrs.FromUnits(2, (uint)(int)v.Int64, static (dest, bits) =>
                {
                    dest[0] = (char)(bits & 0xFFFF);
                    dest[1] = (char)((bits >> 16) & 0xFFFF);
                }),
                VarType.Currency or VarType.R8 or VarType.Date => Bstrs.FromUnits(4, (ulong)v.Int64, static (dest, bits) =>
                {
                    dest[0] = (char)(bits & 0xFFFF);
                    dest[1] = (char)((bits >> 16) & 0xFFFF);
                    dest[2] = (char)((bits >> 32) & 0xFFFF);
                    dest[3] = (char)((bits >> 48) & 0xFFFF);
                }),
                _ => 0,
            };
            SelectValues.Clear(ref v);
            slots[slotIdx] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
        }
        return null;
    }

    /// <summary>
    /// Union rows without duplicates, ascending, using ACE 16's in-memory quicksort (keeping the last row of each
    /// equal-key run in ascending order, which equals first-seen for &lt;= 15 input rows and ACE 16's exact quicksort
    /// representative for &gt;= 16 input rows; SQL-EQ,
    /// <c>evidence/r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold</c>,
    /// <c>evidence/r-def-expr-sql/str-group-distinct-order-union</c>, <c>evidence/r-sql-1/union-types</c>).
    /// </summary>
    private static List<int> Distinct(IFamily4ExecutionHost host, List<int> rows, int width, out SqlFailure? failure)
    {
        failure = null;
        if (width > 0 && host.ShouldSpillForEstimatedBytes((long)rows.Count * width * 32L))
        {
            return SpilledUnionDistinct(host, rows, width, out failure);
        }
        if (rows.Count == 0)
        {
            return rows;
        }
        BoundSelect plan = host.Plan;
        List<NativeVariant> slots = host.Slots;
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
                int c = HashDistinctOp.CompareTuple(plan, slots, rows[x] * width, rows[y] * width, width, out bool cr);
                r |= cr;
                return c;
            },
            ref refused);
        if (refused)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "UNION over values the relational order does not rank");
            return rows;
        }
        var kept = new List<int>();
        for (int start = 0; start < order.Length;)
        {
            int end = start + 1;
            int firstRow = rows[order[start]];
            while (end < order.Length && HashDistinctOp.CompareTuple(plan, slots, firstRow * width, rows[order[end]] * width, width, out _) == 0)
            {
                end++;
            }
            kept.Add(rows[order[end - 1]]);
            start = end;
        }
        return kept;
    }

    private static List<int> SpilledUnionDistinct(IFamily4ExecutionHost host, List<int> rows, int width, out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        List<NativeVariant> slots = host.Slots;
        SqlExecutionBudget budget = host.GetSpillBudget();
        var comparer = new SqlKeyComparer(plan.Context.DatabaseOrder, Family2ExecutionHelpers.BuildResultColumnKeySpecs(plan, width));
        using var distinct = new SpillableHashDistinct(
            comparer,
            keyCount: width,
            payloadCount: 1,
            budget,
            host.ExecutionOptions!.TempStore,
            host.ExecutionOptions,
            cancellation: host.CancellationToken);

        var keyRow = new NativeVariant[width];
        var payload = new NativeVariant[1];
        for (int i = 0; i < rows.Count; i++)
        {
            int rowIndex = rows[i];
            int slotBase = rowIndex * width;
            for (int c = 0; c < width; c++)
            {
                keyRow[c] = slots[slotBase + c];
            }
            payload[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)rowIndex };
            if (!distinct.TryInsert(keyRow, payload, orderToken: i, provenanceHandle: (uint)rowIndex, out _, out failure))
            {
                return rows;
            }
        }

        if (!distinct.TryDrainAscending(out HashDrainCursor? cursor, out failure))
        {
            return rows;
        }

        long writeBytes = distinct.TotalSpillWriteBytes;
        int runs = Math.Max(distinct.SpilledRunCount, distinct.SpilledToContinuation ? 1 : 0);
        if (distinct.SpilledToContinuation)
        {
            if (host.LivePlanTracker is { } tracker)
            {
                int opId = host.ResolveOperatorId(PlanOperatorKind.Union);
                tracker.MarkOperatorExecuted(opId);
                if (tracker.TryGetCounters(opId, out PlanOperatorExecutionCounters? counters))
                {
                    counters!.AddComparisonHashProbes(rows.Count + distinct.HashCollisionCount);
                    counters.RecordPeakOwnerBytes(budget.PeakOrdinaryUsedBytes);
                    if (writeBytes > 0)
                    {
                        counters.AddTempWriteBytes(writeBytes);
                    }
                    counters.AddRunPartitionCount(runs);
                }
                tracker.RecordContinuation(
                    PlanContinuationEventKind.HashStateTransferred,
                    opId,
                    oldSegmentId: "union-distinct-resident",
                    newSegmentId: "union-distinct-ordered-spill",
                    cause: "UNION distinct hash table exceeded ordinary budget and transferred to ordered spill continuation",
                    acceptedSemanticFrontier: rows.Count,
                    retainedInputReceipt: $"runs={runs},collisions={distinct.HashCollisionCount},writeBytes={writeBytes}");
            }
        }

        using (cursor!)
        {
            var kept = new List<int>();
            while (cursor.TryNext(out SortSpillRecord rec, out failure))
            {
                using (rec)
                {
                    kept.Add((int)rec.PayloadCells[0].Int64);
                }
            }
            if (failure is not null)
            {
                return rows;
            }
            return kept;
        }
    }

    /// <summary>
    /// Coerces deferred Null cells in ordered single-column Yes/No distinct UNION rows to False (VT_BOOL 0).
    /// </summary>
    internal static void CoerceDeferredUnionNullToFalse(BoundSelect plan, List<NativeVariant> slots, List<ResultRow> rows, int width)
    {
        for (int c = 0; c < width; c++)
        {
            if (!plan.ColumnList[c].Union.NullToFalse)
            {
                continue;
            }
            for (int i = 0; i < rows.Count; i++)
            {
                int slotIdx = (rows[i].Group * width) + c;
                if (slots[slotIdx].Vt == (ushort)VarType.Null)
                {
                    slots[slotIdx] = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0 };
                }
            }
        }
    }

    /// <summary>
    /// An arm's value converted to its union column's type (UnionTypes): Null stays Null; a value of the type is
    /// copied; Yes/No widens through Integer.
    /// </summary>
    internal static SqlFailure? ToUnion(IFamily4ExecutionHost host, in NativeVariant value, UnionConversion to, out NativeVariant result, bool deferNullToFalse = false)
    {
        result = default;
        BoundSelect plan = host.Plan;
        VarType vt = (VarType)value.Vt;
        if (vt == VarType.Null)
        {
            result = to.NullToFalse && !deferNullToFalse
                ? new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0 }
                : SelectValues.Copy(value);
            return null;
        }
        if (to.Target == VarType.Decimal)
        {
            // r-fix-expr-sql/union-types-decimal (#25, #61) & r-fix-expr-sql/eq-decimal-bigint-groups (#94):
            // DECIMAL(18,4) first + Currency converts Currency to VT_DECIMAL and rescales to scale 4 (distinct UNION
            // or derived UNION ALL) or scale 10 (top-level pure UNION ALL).
            DecimalValue dv;
            if (vt == VarType.Decimal)
            {
                dv = OwnedVariant.ReadDecimal(value);
            }
            else if (vt == VarType.Currency)
            {
                long rawCy = value.Int64;
                bool neg = rawCy < 0;
                ulong absCy = neg ? unchecked((ulong)(-rawCy)) : (ulong)rawCy;
                dv = new DecimalValue(Scale: 4, Negative: neg, High32: 0, Low64: absCy);
            }
            else
            {
                return SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", $"a {vt} value to the union column's Decimal");
            }
            byte? targetScale = !host.Derived && !host.IsDerivedTable && !host.IsSubquery && plan.ArmAll.All(static all => all)
                ? to.TopLevelUnionAllDecimalScale ?? to.DecimalScale
                : to.DecimalScale;
            if (targetScale is byte ts && dv.Scale != ts)
            {
                if (!TryRescaleDecimalExact(dv, ts, out dv))
                {
                    return SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", $"rescaling Decimal(scale={dv.Scale}) to scale {ts} in UNION");
                }
            }
            result = OwnedVariant.DecimalCell(dv);
            return null;
        }
        if (vt == to.Target)
        {
            result = SelectValues.Copy(value);
            return null;
        }
        if (vt == VarType.I8 && to.Target == VarType.R8)
        {
            // r-fix-expr-sql/eq-decimal-bigint-groups (#112, #130): BigInt UNION ALL Double converts VT_I8 to VT_R8.
            result = new NativeVariant { Vt = (ushort)VarType.R8, Double = (double)value.Int64 };
            return null;
        }
        NativeVariant source = value;
        NativeVariant widened = default;
        if (vt == VarType.Bool && to.Target != VarType.Bool)
        {
            if (!SqlParameters.Convert(value, ScalarOperation.CInt, plan.Context, out widened))
            {
                return SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", "a Yes/No value to Integer");
            }
            source = widened;
        }
        ScalarOperation op = to.Target switch
        {
            VarType.UI1 => ScalarOperation.CByte,
            VarType.I2 => ScalarOperation.CInt,
            VarType.I4 => ScalarOperation.CLng,
            VarType.Currency => ScalarOperation.CCur,
            VarType.R4 => ScalarOperation.CSng,
            VarType.R8 => ScalarOperation.CDbl,
            VarType.Date => ScalarOperation.CDate,
            _ => ScalarOperation.CStr,
        };
        bool ok = (VarType)source.Vt == to.Target ? (result = SelectValues.Copy(source)).Vt != 0 : SqlParameters.Convert(source, op, plan.Context, out result);
        SelectValues.Clear(ref widened);
        return ok ? null : SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", $"a {vt} value to the union column's {to.Target}");
    }

    internal static bool TryRescaleDecimalExact(DecimalValue dv, byte targetScale, out DecimalValue rescaled)
    {
        rescaled = dv;
        UInt128 mag = ((UInt128)dv.High32 << 64) | dv.Low64;
        UInt128 max96 = ((UInt128)uint.MaxValue << 64) | ulong.MaxValue;
        if (dv.Scale < targetScale)
        {
            for (int s = dv.Scale; s < targetScale; s++)
            {
                if (mag > max96 / 10)
                {
                    return false;
                }
                mag *= 10;
            }
        }
        else if (dv.Scale > targetScale)
        {
            for (int s = dv.Scale; s > targetScale; s--)
            {
                if (mag % 10 != 0)
                {
                    return false;
                }
                mag /= 10;
            }
        }
        rescaled = new DecimalValue(targetScale, dv.Negative, (uint)(mag >> 64), (ulong)mag);
        return true;
    }
}
