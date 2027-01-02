using System.Buffers.Binary;
using System.Globalization;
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
internal sealed class UnionRowFailureDetail(SqlFailure underlying, NativeVariant[] survivingValues, bool[] columnFailed) : IDisposable
{
    public SqlFailure Underlying { get; } = underlying;
    public NativeVariant[] SurvivingValues { get; } = survivingValues;
    public bool[] ColumnFailed { get; } = columnFailed;

    public void Dispose()
    {
        for (int i = 0; i < SurvivingValues.Length; i++)
        {
            SelectValues.Clear(ref SurvivingValues[i]);
        }
    }
}

internal interface IFamily4ExecutionHost : IFamily3ExecutionHost
{
    bool[]? ObservableColumns { get; }
    int? DerivedRowLimit { get; }
    Dictionary<int, SqlFailure>? UnionRowMoveFailures { get; set; }
    Dictionary<int, UnionRowFailureDetail>? UnionRowFailureDetails { get; set; }
    Dictionary<(int Row, int Col), SqlFailure>? UnionCellReadFailures { get; set; }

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
            // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u44..u48):
            // ORDER BY on a Null-first distinct UNION over non-text types fails ACE 3464.
            failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
            return null;
        }
        List<BoundSelect> arms = plan.Arms!;
        int width = plan.ColumnList.Count;
        host.SlotWidth = width;
        // evidence/r-q83-ready-gate & evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u49..u52):
        // ordered distinct/mixed UNION over Yes/No + Null keeps Null distinct from False through dedup and ORDER BY
        // (ASC: Null < True < False; DESC: False > True > Null), then projects surviving Null cells as VT_BOOL 0 (False).
        bool hasNullToFalse = plan.ColumnList.Any(static c => c.Union.NullToFalse);
        bool deferNullToFalse = hasNullToFalse && plan.Order.Count > 0;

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
                    bool inDistinctSection = (a > 0 && !plan.ArmAll[a - 1])
                        || plan.ArmAll.Skip(a).Any(static all => !all);
                    for (int c = 0; c < width; c++)
                    {
                        if (!cursor.Read(c, out NativeVariant value, out SqlFailure? read, anyOrder: true, out bool rowUnordered))
                        {
                            if (host.SkipDeletedRows && read is { IsNotModelled: false, Number: 3167 })
                            {
                                rowDeleted = true;
                                break;
                            }
                            if (read!.IsNotModelled)
                            {
                                failure = read with { Phase = SqlPhase.Open };
                                return null;
                            }
                            // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f01..f39),
                            // r-sql-1/union-error-order, r-par-1/err-union-bad-late-arm:
                            // (1) Distinct UNION, mixed UNION prefix (f21, f23), or UNION ALL with ORDER BY (f18..f20)
                            //     materializes eagerly and fails Open with the underlying error (3464 / 11 / etc.).
                            if (inDistinctSection || plan.Order.Count > 0)
                            {
                                failure = read with { Phase = SqlPhase.Open };
                                return null;
                            }
                            // (2) ForwardOnly UNION ALL (f04, f08, f12, f17, f38, f39): Open succeeds even on row 0;
                            //     MoveNext succeeds without 3071; reading the failing column raises the exact cell error
                            //     while non-failing columns on the same row remain readable.
                            if (host.Kind == ResultKind.ForwardOnly && !host.IsSubquery)
                            {
                                host.UnionCellReadFailures ??= [];
                                host.UnionCellReadFailures[(current.Count, c)] = read with { Phase = SqlPhase.Read };
                                slots.Add(ScalarLiterals.Null);
                                continue;
                            }
                            // (3) Snapshot / Dynaset UNION ALL (top-level or derived, single or multi-column, trailing
                            //     UNION ALL after UNION): row 0 failure fails Open eagerly (f01..f03); any later row
                            //     (current.Count > 0) defers ACE 3071 to MoveNext/MoveLast/Move and nulls all columns of that row.
                            if (current.Count == 0 || host.IsSubquery)
                            {
                                failure = read with { Phase = SqlPhase.Open };
                                return null;
                            }
                            if (host.IsDerivedTable)
                            {
                                var surviving = new NativeVariant[width];
                                var colFailed = new bool[width];
                                for (int prev = 0; prev < c; prev++)
                                {
                                    surviving[prev] = slots[slotsBefore + prev];
                                }
                                slots.RemoveRange(slotsBefore, c);
                                colFailed[c] = true;
                                surviving[c] = ScalarLiterals.Null;
                                for (int rem = c + 1; rem < width; rem++)
                                {
                                    if (cursor.Read(rem, out NativeVariant remVal, out _, anyOrder: true, out _)
                                        && ToUnion(host, remVal, plan.ColumnList[rem].Union, out NativeVariant remConv, deferNullToFalse) is null)
                                    {
                                        surviving[rem] = remConv;
                                    }
                                    else
                                    {
                                        colFailed[rem] = true;
                                        surviving[rem] = ScalarLiterals.Null;
                                    }
                                }
                                host.UnionRowFailureDetails ??= [];
                                host.UnionRowFailureDetails[current.Count] = new UnionRowFailureDetail(read, surviving, colFailed);
                            }
                            else
                            {
                                while (slots.Count > slotsBefore)
                                {
                                    int at = slots.Count - 1;
                                    NativeVariant tmp = slots[at];
                                    SelectValues.Clear(ref tmp);
                                    slots.RemoveAt(at);
                                }
                            }
                            for (int fill = 0; fill < width; fill++)
                            {
                                slots.Add(ScalarLiterals.Null);
                            }
                            host.UnionRowMoveFailures ??= [];
                            host.UnionRowMoveFailures[current.Count] = SqlFailure.Ace(SqlPhase.Fetch, AceError.ExpressionTooComplex, AceError.Describe(AceError.ExpressionTooComplex));
                            break;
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
        // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u40..u42, u71) & union-types-decimal (d24),
        // r-q-expr-sql/union-null-first, r-sql-1/union-binding, r-sql-1/union-types:
        // rows were already deduplicated and ordered on the typed values; emit each non-Null value's raw LE bytes as UTF-16 code units.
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
                VarType.Bool or VarType.UI1 => Bstrs.FromUnits(0, 0, static (_, _) => { }),
                VarType.I2 => Bstrs.FromUnits(1, (ushort)(short)v.Int64, static (dest, bits) => dest[0] = (char)bits),
                VarType.I4 or VarType.R4 => Bstrs.FromUnits(2, (uint)(int)v.Int64, static (dest, bits) =>
                {
                    dest[0] = (char)(bits & 0xFFFF);
                    dest[1] = (char)((bits >> 16) & 0xFFFF);
                }),
                VarType.Currency or VarType.R8 or VarType.Date or VarType.I8 => Bstrs.FromUnits(4, (ulong)v.Int64, static (dest, bits) =>
                {
                    dest[0] = (char)(bits & 0xFFFF);
                    dest[1] = (char)((bits >> 16) & 0xFFFF);
                    dest[2] = (char)((bits >> 32) & 0xFFFF);
                    dest[3] = (char)((bits >> 48) & 0xFFFF);
                }),
                VarType.Decimal => FormatDecimalRawBytesBstr(OwnedVariant.ReadDecimal(v)),
                _ => 0,
            };
            SelectValues.Clear(ref v);
            slots[slotIdx] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
        }
        return null;

        static nint FormatDecimalRawBytesBstr(DecimalValue dv)
        {
            Span<byte> raw = stackalloc byte[16];
            raw[0] = 0;
            raw[1] = 0;
            raw[2] = dv.Scale;
            raw[3] = dv.Negative ? (byte)0x80 : (byte)0x00;
            BinaryPrimitives.WriteUInt32LittleEndian(raw[4..], dv.High32);
            BinaryPrimitives.WriteUInt64LittleEndian(raw[8..], dv.Low64);
            return Bstrs.FromBytes(raw);
        }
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
            // r-fix-expr-sql/union-types-decimal & r-q126-order-agg-union/union-types-decimal-accdb (d01..d29):
            // Convert Decimal/Currency/Bool/Byte/Int/Long/BigInt to 96-bit Decimal and rescale to target scale;
            // precision/scale overflow fails ACE 3761.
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
            else if (RelationalOrder.Integral(value, out long intVal))
            {
                bool neg = intVal < 0;
                ulong absVal = neg ? unchecked((ulong)(-intVal)) : (ulong)intVal;
                dv = new DecimalValue(Scale: 0, Negative: neg, High32: 0, Low64: absVal);
            }
            else
            {
                return SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", $"a {vt} value to the union column's Decimal");
            }
            byte? targetScale = !host.Derived && !host.IsDerivedTable && !host.IsSubquery && plan.ArmAll.All(static all => all)
                ? to.TopLevelUnionAllDecimalScale ?? to.DecimalScale
                : to.DecimalScale;
            if (to.DecimalScale is byte logicalScale)
            {
                // evidence/r-q126-order-agg-union/union-types-decimal-accdb (d13):
                // Currency carries 4 fractional digits (e.g. 1.2345); do not force exact down-scaling to a smaller
                // logical Decimal scale (such as scale 2) when converting a Currency arm into Decimal(p, s) UNION ALL.
                byte checkScale = vt == VarType.Currency ? Math.Max(logicalScale, (byte)4) : logicalScale;
                DecimalValue logicalDv = dv;
                if (logicalDv.Scale != checkScale)
                {
                    if (!TryRescaleDecimalExact(logicalDv, checkScale, out logicalDv))
                    {
                        return SqlFailure.Ace(SqlPhase.Open, 3761, SqlMessages.DecimalPrecisionTooSmall);
                    }
                }
                if (to.DecimalPrecision is byte maxPrec)
                {
                    byte checkPrec = vt == VarType.Currency && checkScale > logicalScale
                        ? (byte)Math.Min(28, maxPrec + (checkScale - logicalScale))
                        : maxPrec;
                    if (ExceedsDecimalDigits(logicalDv, checkPrec))
                    {
                        return SqlFailure.Ace(SqlPhase.Open, 3761, SqlMessages.DecimalPrecisionTooSmall);
                    }
                }
            }
            if (targetScale is byte ts)
            {
                byte effectiveTargetScale = vt == VarType.Currency && ts < 4 ? (byte)4 : ts;
                if (dv.Scale != effectiveTargetScale && !TryRescaleDecimalExact(dv, effectiveTargetScale, out dv))
                {
                    return SqlFailure.Ace(SqlPhase.Open, 3761, SqlMessages.DecimalPrecisionTooSmall);
                }
            }
            result = OwnedVariant.DecimalCell(dv);
            return null;
        }
        if (to.Target == (VarType.Array | VarType.UI1))
        {
            // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u13..u25, u69..u70) & union-types-decimal (d20..d21):
            // Convert non-Binary values to raw bytes for Binary (9) / LongBinary (11) union columns.
            if (vt == (VarType.Array | VarType.UI1))
            {
                result = SelectValues.Copy(value);
                return null;
            }
            if (TryConvertToUnionBinaryBytes(value, plan.Context, to.BinaryMaxBytes, out result))
            {
                return null;
            }
            return SqlFailure.Open(SqlPhase.Open, "NotModelled.UnionConversion", $"a {vt} value to the union column's Binary");
        }
        if (vt == to.Target)
        {
            result = SelectValues.Copy(value);
            return null;
        }
        if (to.Target == VarType.I8 && RelationalOrder.Integral(value, out long asBigInt))
        {
            // evidence/r-q126-order-agg-union/union-types-core-accdb (u60..u62, u65): Bool/Byte/Int/Long -> BigInt (VT_I8).
            result = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = asBigInt };
            return null;
        }
        if (to.Target == VarType.R4 && RelationalOrder.Integral(value, out long asSingleInt))
        {
            // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u01..u03): Bool/Byte/Int -> Single (VT_R4).
            result = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = (uint)BitConverter.SingleToInt32Bits(asSingleInt) };
            return null;
        }
        if (vt == VarType.I8 && to.Target == VarType.R8)
        {
            // r-fix-expr-sql/eq-decimal-bigint-groups (#112, #130) & r-q126 (u63..u64): BigInt -> Double (VT_R8).
            result = new NativeVariant { Vt = (ushort)VarType.R8, Double = (double)value.Int64 };
            return null;
        }
        if (vt == VarType.I8 && to.Target == VarType.Bstr)
        {
            // evidence/r-q126-order-agg-union/union-types-core-accdb (u66..u68): BigInt -> Text/Memo.
            string text = value.Int64.ToString(CultureInfo.InvariantCulture);
            nint bstr = Bstrs.FromUnits(text.Length, text, static (dest, s) => s.AsSpan().CopyTo(dest));
            result = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
            return null;
        }
        if (vt == VarType.Decimal && to.Target == VarType.R8)
        {
            // evidence/r-q126-order-agg-union/union-types-decimal-{accdb,mdb} (d10..d12): Decimal -> Double (VT_R8).
            result = new NativeVariant { Vt = (ushort)VarType.R8, Double = (double)OwnedVariant.ReadDecimal(value).ToDecimal() };
            return null;
        }
        if (vt == VarType.Decimal && to.Target == VarType.Currency)
        {
            // evidence/r-q126-order-agg-union/union-types-decimal-{accdb,mdb} (d14): Currency first + Decimal -> Currency (VT_CY).
            try
            {
                long cy = decimal.ToOACurrency(OwnedVariant.ReadDecimal(value).ToDecimal());
                result = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = cy };
                return null;
            }
            catch (OverflowException)
            {
                return SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
            }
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

    private static bool ExceedsDecimalDigits(DecimalValue dv, byte maxDigits)
    {
        if (maxDigits >= 29)
        {
            return false;
        }
        UInt128 mag = ((UInt128)dv.High32 << 64) | dv.Low64;
        UInt128 limit = 1;
        for (int i = 0; i < maxDigits; i++)
        {
            limit *= 10;
        }
        return mag >= limit;
    }

    private static bool TryConvertToUnionBinaryBytes(
        in NativeVariant value,
        ExpressionContext context,
        int? binaryMaxBytes,
        out NativeVariant result)
    {
        result = default;
        Span<byte> stackBuf = stackalloc byte[16];
        ReadOnlySpan<byte> bytes = stackBuf;
        NativeVariant ownedBstr = default;
        bool allowTruncate = true;
        try
        {
            switch ((VarType)value.Vt)
            {
                case VarType.UI1:
                    stackBuf[0] = (byte)value.Int64;
                    bytes = stackBuf[..1];
                    break;
                case VarType.Bool or VarType.I2:
                    BinaryPrimitives.WriteInt16LittleEndian(stackBuf, (short)value.Int64);
                    bytes = stackBuf[..2];
                    break;
                case VarType.I4 or VarType.R4:
                    BinaryPrimitives.WriteInt32LittleEndian(stackBuf, (int)value.Int64);
                    bytes = stackBuf[..4];
                    break;
                case VarType.Currency or VarType.R8 or VarType.Date:
                    BinaryPrimitives.WriteInt64LittleEndian(stackBuf, value.Int64);
                    bytes = stackBuf[..8];
                    break;
                case VarType.I8:
                    {
                        // u69, u70: BigInt -> UTF-16LE bytes of CStr(BigInt).
                        string s = value.Int64.ToString(CultureInfo.InvariantCulture);
                        nint ptr = Bstrs.FromUnits(s.Length, s, static (dest, str) => str.AsSpan().CopyTo(dest));
                        ownedBstr = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = ptr };
                        bytes = Bstrs.Bytes(ptr);
                        break;
                    }
                case VarType.Decimal:
                    {
                        // d20, d21: Decimal -> UTF-16LE bytes of CStr(Decimal) (truncated to Binary arm width if present).
                        ScalarOutcome asStr = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CStr, 0, OperandContract.Expression), value, context);
                        if (!asStr.Succeeded || asStr.Value.Vt != (ushort)VarType.Bstr)
                        {
                            return false;
                        }
                        ownedBstr = asStr.Value;
                        bytes = Bstrs.Bytes(ownedBstr.Pointer);
                        break;
                    }
                case VarType.Bstr:
                    {
                        ReadOnlySpan<char> chars = Bstrs.Chars(value.Pointer);
                        if (RelationalOrder.TryParseGuidBstr(chars, out Guid g))
                        {
                            // u14, u21, u23..u25, u70, d21: GUID -> 16 raw GUID bytes (truncated to Binary arm width if present, e.g. u21).
                            _ = g.TryWriteBytes(stackBuf);
                            bytes = stackBuf[..16];
                        }
                        else
                        {
                            // u19, u20, u24, u25: Text/Memo -> full UTF-16LE bytes without truncation.
                            bytes = Bstrs.Bytes(value.Pointer);
                            allowTruncate = false;
                        }
                        break;
                    }
                default:
                    return false;
            }
            if (allowTruncate && binaryMaxBytes is int maxLen && maxLen > 0 && bytes.Length > maxLen)
            {
                bytes = bytes[..maxLen];
            }
            nint arr = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
            if (bytes.Length > 0)
            {
                bytes.CopyTo(new Span<byte>((byte*)SafeArrays.ElementPointer(arr, 0), bytes.Length));
            }
            result = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };
            return true;
        }
        finally
        {
            SelectValues.Clear(ref ownedBstr);
        }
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
