using System.Buffers;
using System.Collections.Immutable;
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
/// Internal execution bridge allowing <see cref="SelectCursor"/>'s <c>Preparer</c> to drive Family 2
/// <see cref="IPhysicalOperator"/>s (<see cref="SortOp"/>, <see cref="TopNHeapOperator"/>,
/// <see cref="HashDistinctOp"/>, <see cref="StreamDistinctOp"/>, <see cref="HashAggregateOp"/>,
/// <see cref="StreamAggregateOp"/>) directly without duplicating sorting, deduplication, or aggregation logic
/// (Master Plan §§5.3–5.4, Wave R6).
/// </summary>
internal interface IFamily2ExecutionHost : IExpressionRow
{
    BoundSelect Plan { get; }
    ISqlDatabase Database { get; }
    ResultKind Kind { get; }
    NativeVariant[] Parameters { get; }
    SqlExecutionOptions? ExecutionOptions { get; }
    CancellationToken CancellationToken { get; }

    bool Derived { get; }
    bool IsDerivedTable { get; }
    bool IsSubquery { get; }
    bool DerivedTableUnordered { get; }
    bool RecordedOrderedTwoTableInnerLongJoin { get; }
    bool RecordedOrderedTwoTableInnerJoin { get; }

    NativeVariant[] Constants { get; }
    int?[] Types { get; }
    SqlFailure?[] Reads { get; }

    List<NativeVariant> Slots { get; }
    int SlotWidth { get; set; }
    int CurrentGroup { get; set; }
    List<RowId?> Tuples { get; }
    RowReader?[] Readers { get; }
    bool[] NullExtended { get; }

    bool JoinOrderIdentified { get; set; }
    bool TopExpandedTies { get; set; }

    bool UseSpill { get; }
    bool ShouldSpillForEstimatedBytes(long estimatedBytes);
    SqlExecutionBudget GetSpillBudget();

    void Stand(ResultRow row);
    SqlFailure At(ExpressionFailure failure);
    bool EvaluateProjected(int column, SqlPhase phase, out NativeVariant owned, out SqlFailure? failure);
    bool TryProjectSortedColumnValue(ResultColumn col, int column, in NativeVariant raw, bool valueIsExtendedDateTime, bool valueIsGuid, out NativeVariant owned);
    void SaveSortedColumnCache(
        int[] order,
        Dictionary<int, NativeVariant[]>? rawCache,
        Dictionary<int, NativeVariant[]>? projectedCache,
        Dictionary<int, bool[]>? projectedValid);
    void ClearSortedColumnCache();

    void AddUndecidedRun(int start, int count, string reason);
    void ClearUndecidedRuns();
    void ClampUndecidedRuns(int limit);
    void RemoveUndecidedRunsFrom(int start);
    void RecordSpill(PlanOperatorKind kind, long runPartitionCount, long peakOwnerBytes);
    PlanExecutionTracker? LivePlanTracker { get; }
    int ResolveOperatorId(PlanOperatorKind kind);

    List<RowId>? ScanAll(int sourceSlot, out SqlFailure? failure);
    bool? WhereCurrent(out SqlFailure? failure);
}

/// <summary>
/// Zero-per-row-allocation <see cref="IPhysicalOperator"/> adapter streaming an existing
/// <see cref="List{T}"/> of <see cref="ResultRow"/> into Family 2 physical operators.
/// Encodes each row's input index in <see cref="PhysicalRow.OrderToken"/> and its root <see cref="RowId"/> in
/// <see cref="PhysicalRow.PrimaryRowId"/>.
/// </summary>
internal sealed class ResultRowListOp(List<ResultRow> rows, PhysicalPlanNode metadata) : IPhysicalOperator
{
    private int _pos;

    public PhysicalPlanNode Metadata { get; } = metadata;

    public List<ResultRow> Rows => rows;

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        _pos = 0;
        failure = null;
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        if (_pos >= rows.Count)
        {
            row = default;
            return PullStatus.End;
        }
        int idx = _pos++;
        row = PhysicalRow.FromRowId(rows[idx].Root, idx);
        return PullStatus.Row;
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Shared key-spec, provenance-packing, collation, and helper utilities for Family 2 execution operators
/// (Master Plan §§5.3–5.4, Wave R6).
/// </summary>
internal static unsafe class Family2ExecutionHelpers
{
    /// <summary>Header cells before materialized column values in a packed <see cref="PhysicalRow"/> payload (Page, Row, SemanticFlags).</summary>
    public const int PhysicalRowPayloadHeaderCells = 3;
    public static PhysicalPlanNode CreateSyntheticNode(
        int operatorId,
        PhysicalOperatorKind kind,
        string segmentId,
        string sourceName,
        SemanticContract contract,
        PhysicalOrderProperty? deliveredOrder = null,
        int topCount = 0,
        bool topPercent = false,
        bool topWithTies = false,
        bool sortEliminated = false) =>
        new(
            OperatorId: operatorId,
            Kind: kind,
            SegmentId: segmentId,
            SourceName: sourceName,
            Detail: segmentId,
            Contract: contract,
            DeliveredOrder: deliveredOrder ?? PhysicalOrderProperty.Unordered,
            EstimatedRows: 0,
            EstimatedCounts: new EstimatedOperationCounts(0, 0, 0, 0, 0, 0, 0, 0),
            Cost: new SqlCostBreakdown(WorkloadFamily.BulkSqlResidentOrSpilled, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            Children: ImmutableArray<PhysicalPlanNode>.Empty,
            SortEliminated: sortEliminated,
            TopCount: topCount,
            TopPercent: topPercent,
            TopWithTies: topWithTies);

    public static void PackResultRow(ResultRow row, NativeVariant[] dest)
    {
        dest[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = row.Root.Page };
        dest[1] = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = row.Root.Row };
        dest[2] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = unchecked((uint)row.Group) };
        dest[3] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = unchecked((uint)row.Tuple) };
    }

    public static ResultRow UnpackResultRow(NativeVariant[] payload, int index) =>
        new(
            new RowId((uint)(int)payload[0].Int64, (byte)payload[1].Int64),
            (int)payload[2].Int64,
            index,
            (int)payload[3].Int64);

    public static void PackPhysicalRowPayload(
        in PhysicalRow row,
        int valueWidth,
        NativeVariant[] dest,
        out bool copiedValues)
    {
        dest[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = row.PrimaryRowId.Page };
        dest[1] = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = row.PrimaryRowId.Row };
        if (valueWidth > 0 && row.MaterializedFlags is { } flags)
        {
            if (valueWidth <= 8)
            {
                ulong packed = 0;
                int fn = Math.Min(valueWidth, flags.Length);
                for (int i = 0; i < fn; i++)
                {
                    packed |= (ulong)(byte)flags[i] << (i * 8);
                }
                dest[2] = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = unchecked((long)packed) };
            }
            else
            {
                nint psa = SafeArrays.Create(VarType.UI1, (0, valueWidth));
                var byteSpan = new Span<byte>(SafeArrays.ElementPointer(psa, 0), valueWidth);
                byteSpan.Clear();
                int fn = Math.Min(valueWidth, flags.Length);
                for (int i = 0; i < fn; i++)
                {
                    byteSpan[i] = (byte)flags[i];
                }
                dest[2] = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = psa };
            }
        }
        else
        {
            dest[2] = default;
        }

        if (valueWidth > 0 && row.MaterializedValues is { } vals)
        {
            int n = Math.Min(valueWidth, vals.Length);
            for (int i = 0; i < n; i++)
            {
                dest[PhysicalRowPayloadHeaderCells + i] = SelectValues.Copy(vals[i]);
            }
            for (int i = n; i < valueWidth; i++)
            {
                dest[PhysicalRowPayloadHeaderCells + i] = default;
            }
            copiedValues = true;
        }
        else
        {
            for (int i = 0; i < valueWidth; i++)
            {
                dest[PhysicalRowPayloadHeaderCells + i] = default;
            }
            copiedValues = false;
        }
    }

    public static PhysicalRow UnpackPhysicalRowPayload(
        NativeVariant[] payload,
        int valueWidth,
        long orderToken,
        bool hasValues)
    {
        var rowId = new RowId((uint)(int)payload[0].Int64, (byte)payload[1].Int64);
        if (!hasValues || valueWidth <= 0)
        {
            return PhysicalRow.FromRowId(rowId, orderToken);
        }
        ColumnSemanticFlags[]? flags = null;
        NativeVariant flagCell = payload[2];
        if (flagCell.Vt == (ushort)VarType.I8)
        {
            flags = new ColumnSemanticFlags[valueWidth];
            ulong packed = unchecked((ulong)flagCell.Int64);
            int fn = Math.Min(valueWidth, 8);
            for (int i = 0; i < fn; i++)
            {
                flags[i] = (ColumnSemanticFlags)(byte)(packed >> (i * 8));
            }
        }
        else if (flagCell.Vt == (ushort)(VarType.Array | VarType.UI1) && flagCell.Pointer != 0)
        {
            (int lower, int count)[] shape = SafeArrays.Shape(flagCell.Pointer);
            if (shape.Length == 1 && shape[0].count > 0)
            {
                flags = new ColumnSemanticFlags[valueWidth];
                var byteSpan = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(flagCell.Pointer, shape[0].lower), shape[0].count);
                int fn = Math.Min(valueWidth, byteSpan.Length);
                for (int i = 0; i < fn; i++)
                {
                    flags[i] = (ColumnSemanticFlags)byteSpan[i];
                }
            }
        }

        var vals = new NativeVariant[valueWidth];
        for (int i = 0; i < valueWidth; i++)
        {
            vals[i] = SelectValues.Copy(payload[PhysicalRowPayloadHeaderCells + i]);
        }
        return PhysicalRow.FromValues(vals, orderToken, rowId, flags);
    }

    public static void ClearProbe(NativeVariant[] probe, int count)
    {
        for (int k = 0; k < count; k++)
        {
            SelectValues.Clear(ref probe[k]);
        }
    }

    public static void ClearSlots(List<NativeVariant> slots)
    {
        Span<NativeVariant> span = CollectionsMarshal.AsSpan(slots);
        for (int i = 0; i < span.Length; i++)
        {
            SelectValues.Clear(ref span[i]);
        }
        slots.Clear();
    }

    public static void ClearSortCaches(
        Dictionary<int, NativeVariant[]>? rawCache,
        Dictionary<int, NativeVariant[]>? projectedCache)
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
        if (projectedCache is not null)
        {
            foreach (NativeVariant[] vals in projectedCache.Values)
            {
                for (int i = 0; i < vals.Length; i++)
                {
                    SelectValues.Clear(ref vals[i]);
                }
            }
        }
    }

    public static bool IsGeneralCollation(TextCollation? collation) =>
        collation is DatabaseCollation { Order: { Reserved: 0, Identifier: 1033 } };

    public static bool IsGuidResultColumn(BoundSelect plan, int columnIndex)
    {
        ResultColumn col = plan.ColumnList[columnIndex];
        return col.FieldType == 15
            || col.Union.DaoType == 15
            || col.SourceColumn?.Column.TypeCode == NativeTypes.Guid
            || col.Program.BareField?.Column.TypeCode == NativeTypes.Guid;
    }

    public static bool IsGuidGroupKey(BoundSelect plan, int keyIndex)
    {
        ExpressionProgram key = plan.Keys[keyIndex];
        if (key.BareField?.Column.TypeCode == NativeTypes.Guid)
        {
            return true;
        }
        if (key.BareSlot is int ds
            && ds >= BoundSelect.DerivedSlot0
            && ds < BoundSelect.ComplexSlot0
            && BoundSelect.DecodeDerivedSlot(ds) is (int src, int col)
            && src < plan.Sources.Count
            && plan.Sources[src].Subquery is { } sub
            && col < sub.Columns.Count)
        {
            ResultColumn inner = sub.Columns[col];
            return inner.FieldType == 15
                || inner.Union.DaoType == 15
                || inner.SourceColumn?.Column.TypeCode == NativeTypes.Guid
                || inner.Program.BareField?.Column.TypeCode == NativeTypes.Guid;
        }
        return false;
    }

    public static SqlKeyColumnSpec[] BuildResultColumnKeySpecs(BoundSelect plan, int width)
    {
        var specs = new SqlKeyColumnSpec[width];
        for (int c = 0; c < width; c++)
        {
            ResultColumn col = plan.ColumnList[c];
            byte? bareType = col.Program.BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
            bool isGuid = IsGuidResultColumn(plan, c);
            // Resident CompareTuple applies full RelationalOrder.TryCompare (and TryCompareGuid for GUID columns);
            // UNION Memo columns are already pre-truncated to 255 units by TruncateUnionMemoColumn before Distinct,
            // and SELECT DISTINCT Memo > 255 already fails ACE 3163 before insertion (Gate 4 m-1).
            specs[c] = new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: isGuid, BareNativeType: bareType, UseIndexedPrefix: false);
        }
        return specs;
    }

    public static SqlKeyColumnSpec[] BuildOrderKeySpecs(BoundSelect plan)
    {
        int k = plan.Order.Count;
        var keySpecs = new SqlKeyColumnSpec[k];
        for (int j = 0; j < k; j++)
        {
            OrderKey ord = plan.Order[j];
            byte? bareType = ord.Program.BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
            bool isGuid = ord.IsGuid || bareType == NativeTypes.Guid;
            bool useIndexedPrefix = ord.MemoPrefix || bareType is NativeTypes.Text or NativeTypes.Memo;
            keySpecs[j] = new SqlKeyColumnSpec(ord.Descending, ord.MemoPrefix, isGuid, bareType, useIndexedPrefix);
        }
        return keySpecs;
    }

    public static SqlKeyColumnSpec[] BuildGroupKeySpecs(BoundSelect plan)
    {
        int keys = plan.Keys.Count;
        var keySpecs = new SqlKeyColumnSpec[keys];
        for (int k = 0; k < keys; k++)
        {
            byte? bareType = plan.Keys[k].BareField?.Column is { } bc ? BoundSelect.EffectiveType(bc) : null;
            bool isGuid = IsGuidGroupKey(plan, k);
            bool memoPrefix = plan.KeyMemoPrefix[k];
            bool useIndexedPrefix = memoPrefix || bareType is NativeTypes.Text or NativeTypes.Memo;
            keySpecs[k] = new SqlKeyColumnSpec(Descending: false, MemoPrefix: memoPrefix, IsGuid: isGuid, BareNativeType: bareType, UseIndexedPrefix: useIndexedPrefix);
        }
        return keySpecs;
    }

    public static nint AllocBstrPrefix(nint sourceBstr, int length) =>
        Bstrs.FromUnits(length, sourceBstr, static (dest, src) => Bstrs.Chars(src)[..dest.Length].CopyTo(dest));

    public static long ComputeTopCount(TopClause top, int rows) =>
        top.Percent ? (long)Math.Ceiling(rows * top.Count / 100.0) : (long)Math.Floor(top.Count);

    public static bool IsVolatileOrExternalColumn(ResultColumn col) =>
        col.Program.UsesSubqueries
        || col.Program.BoundHostFunctions.Count > 0
        || col.Program.UsesDomainFunctions
        || (col.Root is not null && CallsVolatileFunction(col.Root));

    private static bool CallsVolatileFunction(SyntaxNode root) =>
        BoundSelect.Walk(root).Any(static n =>
            n.Kind == SyntaxKind.Call
            && n.Text is not null
            && n.Text.Equals("Rnd", StringComparison.OrdinalIgnoreCase));

    public static bool ShouldSpillForEstimatedBytes(SqlExecutionOptions? options, long estimatedBytes)
    {
        if (options is null)
        {
            return false;
        }
        if (!options.OnDemandSpillOnly && (options.Budget is not null || options.TempStore is not null))
        {
            return true;
        }
        return options is { OnDemandSpillOnly: true, Budget: { } budget } && estimatedBytes > budget.OrdinaryLimitBytes;
    }

    public static bool EvaluateStandaloneProjectedColumn(
        BoundSelect plan,
        int columnIndex,
        int?[]? effectiveTypes,
        IExpressionRow row,
        SelectProjectionCoercer.ColumnEvaluatorSet columnEvaluators,
        SqlPhase phase,
        out NativeVariant owned,
        out SqlFailure? failure)
    {
        owned = default;
        failure = null;
        ResultColumn col = plan.ColumnList[columnIndex];
        int? fieldType = effectiveTypes is not null && columnIndex < effectiveTypes.Length
            ? effectiveTypes[columnIndex]
            : col.FieldType;
        if (!columnEvaluators.TryEvaluate(columnIndex, row, plan.Context, phase, plan.Source, out NativeVariant rawValue, out ColumnSemanticFlags flags, out failure))
        {
            return false;
        }
        if (SelectProjectionCoercer.IsBarePrecision38DecimalRead(col, rawValue))
        {
            failure = SelectProjectionCoercer.CreateBarePrecision38DecimalFailure(col, phase);
            return false;
        }
        bool rawIsExtDt = (flags & ColumnSemanticFlags.ExtendedDateTime) != 0;
        if (col.Origin == ColumnOrigin.Expression)
        {
            if (SelectProjectionCoercer.TryProjectValue(rawValue, fieldType, plan.Context, phase, out NativeVariant projected, out failure, rawIsExtDt, col.IsExtendedDateTimeIIf))
            {
                owned = projected;
                return true;
            }
            if (failure is not null)
            {
                return false;
            }
        }
        else if (col.Origin == ColumnOrigin.Parameter
            && SelectProjectionCoercer.TryProjectParameterValue(rawValue, fieldType, out NativeVariant paramProjected))
        {
            owned = paramProjected;
            return true;
        }
        owned = SelectValues.Copy(rawValue);
        return true;
    }
}

/// <summary>
/// Per-group aggregate accumulator state (Book v1.3 II-11 §13, <c>SQL-AGG</c>, <c>PAR-FOLD</c>).
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal struct AggregateState
{
    public long Count;
    public double Sum;
    public double SumSquares;
    public long Money;
    public long MoneySquares;
    public decimal DecimalSum;
    public decimal DecimalSumSquares;
    public NativeVariant Value;
    public bool Seen;
    public bool SpellingAmbiguous;
}

internal readonly ref struct AggregateListScope(List<AggregateState> states)
{
    public void Dispose()
    {
        Span<AggregateState> span = CollectionsMarshal.AsSpan(states);
        for (int i = 0; i < span.Length; i++)
        {
            SelectValues.Clear(ref span[i].Value);
        }
    }
}

/// <summary>
/// Zero-per-row-allocation composite <see cref="IndexKeys"/> hash store for resident <c>GROUP BY</c> and
/// <c>TRANSFORM</c> (D-STRING-1, RQ-PERF-01, The Plan §3.2, perf-text-borrowed-consumers): eliminates per-row
/// string, <c>byte[16]</c>, and encoded key <c>byte[]</c> allocations on duplicate-key hits.
/// </summary>
internal struct GroupCompositeKeyStore : IDisposable
{
    private byte[]? _probeBuf;
    internal byte[]? GuidBuf;
    internal char[]? TextScratch;
    private byte[]? _slab;
    private int _slabLen;
    private int[]? _offsets;
    private int[]? _hashes;
    private int[]? _buckets;
    private int[]? _bucketNext;
    private int _groupCount;

    public Span<byte> EnsureProbe(int minBytes)
    {
        int need = Math.Max(IndexKeys.MaxUnshortenedKey, minBytes);
        if (_probeBuf is null || _probeBuf.Length < need)
        {
            if (_probeBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(_probeBuf);
                _probeBuf = null;
            }
            _probeBuf = ArrayPool<byte>.Shared.Rent(need);
        }
        return _probeBuf;
    }

    public readonly ReadOnlySpan<byte> ProbeSpan(int len) => _probeBuf.AsSpan(0, len);

    public readonly ReadOnlySpan<byte> KeyOf(int group)
    {
        int start = _offsets![group];
        int end = _offsets[group + 1];
        return _slab.AsSpan(start, end - start);
    }

    public readonly int FindGroup(ReadOnlySpan<byte> key)
    {
        if (_buckets is null)
        {
            return -1;
        }
        int hash = HashBytes32(key);
        int b = hash & (_buckets.Length - 1);
        for (int g = _buckets[b]; g != -1; g = _bucketNext![g])
        {
            if (_hashes![g] == hash && KeyOf(g).SequenceEqual(key))
            {
                return g;
            }
        }
        return -1;
    }

    public void AddKey(ReadOnlySpan<byte> key)
    {
        if (_buckets is null)
        {
            _buckets = new int[16];
            Array.Fill(_buckets, -1);
            _slab = new byte[Math.Max(256, key.Length)];
            _offsets = new int[16];
            _hashes = new int[16];
            _bucketNext = new int[16];
        }
        if (_slabLen + key.Length > _slab!.Length)
        {
            Array.Resize(ref _slab, Math.Max(_slab.Length * 2, _slabLen + key.Length));
        }
        if (_groupCount + 1 >= _offsets!.Length)
        {
            int newCap = _offsets.Length * 2;
            Array.Resize(ref _offsets, newCap);
            Array.Resize(ref _hashes, newCap);
            Array.Resize(ref _bucketNext, newCap);
        }
        int groupId = _groupCount++;
        key.CopyTo(_slab.AsSpan(_slabLen));
        _slabLen += key.Length;
        _offsets[_groupCount] = _slabLen;
        int hash = HashBytes32(key);
        _hashes![groupId] = hash;
        if (_groupCount * 4 > _buckets.Length * 3)
        {
            int newLen = _buckets.Length * 2;
            int[] nextBuckets = new int[newLen];
            Array.Fill(nextBuckets, -1);
            int mask = newLen - 1;
            for (int g = 0; g < _groupCount; g++)
            {
                int b = _hashes[g] & mask;
                _bucketNext![g] = nextBuckets[b];
                nextBuckets[b] = g;
            }
            _buckets = nextBuckets;
        }
        else
        {
            int b = hash & (_buckets.Length - 1);
            _bucketNext![groupId] = _buckets[b];
            _buckets[b] = groupId;
        }
    }

    public readonly void SortGroupIds(List<int> sorted)
    {
        byte[]? slab = _slab;
        int[]? offsets = _offsets;
        if (slab is null || offsets is null)
        {
            return;
        }
        CollectionsMarshal.AsSpan(sorted).Sort((a, b) =>
        {
            int aStart = offsets[a];
            int bStart = offsets[b];
            return IndexKeys.Compare(
                slab.AsSpan(aStart, offsets[a + 1] - aStart),
                slab.AsSpan(bStart, offsets[b + 1] - bStart));
        });
    }

    public void Dispose()
    {
        if (_probeBuf is not null)
        {
            ArrayPool<byte>.Shared.Return(_probeBuf);
            _probeBuf = null;
        }
        if (TextScratch is not null)
        {
            ArrayPool<char>.Shared.Return(TextScratch);
            TextScratch = null;
        }
    }

    private static int HashBytes32(ReadOnlySpan<byte> bytes)
    {
        uint h = 2166136261u;
        for (int i = 0; i < bytes.Length; i++)
        {
            h = (h ^ bytes[i]) * 16777619u;
        }
        return (int)h;
    }
}

/// <summary>
/// General <c>O(1)</c>-lookup relational hash index for resident <see cref="HashAggregateOp"/> groups whenever
/// composite <see cref="IndexKeys"/> encoding does not apply (e.g. <c>Decimal</c>, mixed numeric types,
/// non-uniform key domains, or non-DatabaseCollation). Eliminates the legacy <c>O(G^2)</c> sorted-list insertion
/// fallback completely (Master Plan §5.3, Wave R6).
/// </summary>
internal struct GroupRelationalHashStore
{
    private int[]? _buckets;
    private int[]? _bucketNext;
    private ulong[]? _hashes;
    private List<int>? _unhashable;
    private int _count;

    public readonly int FindGroup(
        ReadOnlySpan<NativeVariant> probe,
        List<NativeVariant> slots,
        int slotWidth,
        int keyCount,
        SqlKeyComparer comparer,
        ulong hashSeed,
        out ulong computedHash,
        out bool hasHash,
        out SqlFailure? failure)
    {
        failure = null;
        hasHash = RelationalHash.TryHashTuple(probe, comparer.Collation, hashSeed, out computedHash, comparer.Columns);
        if (_count == 0)
        {
            return -1;
        }

        ReadOnlySpan<NativeVariant> slotSpan = CollectionsMarshal.AsSpan(slots);
        if (hasHash && _buckets is not null)
        {
            int b = (int)(computedHash & (ulong)(_buckets.Length - 1));
            for (int g = _buckets[b]; g != -1; g = _bucketNext![g])
            {
                if (_hashes![g] != computedHash)
                {
                    continue;
                }
                if (!comparer.TryAreSqlKeysEqual(probe, slotSpan.Slice(g * slotWidth, keyCount), out bool eq, out failure))
                {
                    return -1;
                }
                if (eq)
                {
                    return g;
                }
            }
            if (_unhashable is not null)
            {
                for (int u = 0; u < _unhashable.Count; u++)
                {
                    int g = _unhashable[u];
                    if (!comparer.TryAreSqlKeysEqual(probe, slotSpan.Slice(g * slotWidth, keyCount), out bool eq, out failure))
                    {
                        return -1;
                    }
                    if (eq)
                    {
                        return g;
                    }
                }
            }
            return -1;
        }

        // Unhashable fallback: verify against all existing groups (only reached for exotic unhashable types).
        for (int g = 0; g < _count; g++)
        {
            if (!comparer.TryAreSqlKeysEqual(probe, slotSpan.Slice(g * slotWidth, keyCount), out bool eq, out failure))
            {
                return -1;
            }
            if (eq)
            {
                return g;
            }
        }
        return -1;
    }

    public void AddGroup(int groupId, ulong hash, bool hasHash)
    {
        if (groupId >= _count)
        {
            _count = groupId + 1;
        }
        if (!hasHash)
        {
            _unhashable ??= [];
            _unhashable.Add(groupId);
            return;
        }
        if (_buckets is null)
        {
            _buckets = new int[16];
            Array.Fill(_buckets, -1);
            _bucketNext = new int[16];
            _hashes = new ulong[16];
        }
        if (groupId >= _bucketNext!.Length)
        {
            int newCap = Math.Max(_bucketNext.Length * 2, groupId + 1);
            Array.Resize(ref _bucketNext, newCap);
            Array.Resize(ref _hashes, newCap);
        }
        _hashes![groupId] = hash;
        if (_count * 4 > _buckets.Length * 3)
        {
            int newLen = _buckets.Length * 2;
            int[] nextBuckets = new int[newLen];
            Array.Fill(nextBuckets, -1);
            ulong mask = (ulong)(newLen - 1);
            HashSet<int>? skip = _unhashable is { Count: > 0 } ? [.. _unhashable] : null;
            for (int g = 0; g < _count; g++)
            {
                if (skip is not null && skip.Contains(g))
                {
                    continue;
                }
                int b = (int)(_hashes[g] & mask);
                _bucketNext[g] = nextBuckets[b];
                nextBuckets[b] = g;
            }
            _buckets = nextBuckets;
        }
        else
        {
            int b = (int)(hash & (ulong)(_buckets.Length - 1));
            _bucketNext[groupId] = _buckets[b];
            _buckets[b] = groupId;
        }
    }

    public void BuildFromExistingGroups(
        int groupCount,
        List<NativeVariant> slots,
        int slotWidth,
        int keyCount,
        SqlKeyComparer comparer,
        ulong hashSeed)
    {
        _count = 0;
        _unhashable?.Clear();
        if (groupCount == 0)
        {
            return;
        }
        int bucketCap = 16;
        while (bucketCap * 3 < groupCount * 4)
        {
            bucketCap <<= 1;
        }
        _buckets = new int[bucketCap];
        Array.Fill(_buckets, -1);
        _bucketNext = new int[Math.Max(16, groupCount)];
        _hashes = new ulong[Math.Max(16, groupCount)];
        ReadOnlySpan<NativeVariant> slotSpan = CollectionsMarshal.AsSpan(slots);
        ulong mask = (ulong)(bucketCap - 1);
        for (int g = 0; g < groupCount; g++)
        {
            if (RelationalHash.TryHashTuple(slotSpan.Slice(g * slotWidth, keyCount), comparer.Collation, hashSeed, out ulong h, comparer.Columns))
            {
                _hashes[g] = h;
                int b = (int)(h & mask);
                _bucketNext[g] = _buckets[b];
                _buckets[b] = g;
            }
            else
            {
                _unhashable ??= [];
                _unhashable.Add(g);
            }
        }
        _count = groupCount;
    }

    /// <summary>
    /// Sorts group IDs once in <c>O(G log G)</c> using merge sort with clean <see cref="SqlFailure"/> propagation
    /// (never throws on <c>NotModelled.MixedOrderTypes</c>).
    /// </summary>
    public static bool TrySortGroupIdsRelational(
        List<int> sorted,
        List<NativeVariant> slots,
        int slotWidth,
        int keyCount,
        SqlKeyComparer comparer,
        out SqlFailure? failure)
    {
        failure = null;
        int n = sorted.Count;
        if (n <= 1)
        {
            return true;
        }
        int[] src = [.. sorted];
        int[] tmp = new int[n];
        if (!MergeSortIds(src, tmp, 0, n, slots, slotWidth, keyCount, comparer, out failure))
        {
            return false;
        }
        for (int i = 0; i < n; i++)
        {
            sorted[i] = src[i];
        }
        return true;
    }

    private static bool MergeSortIds(
        int[] arr,
        int[] tmp,
        int lo,
        int hi,
        List<NativeVariant> slots,
        int slotWidth,
        int keyCount,
        SqlKeyComparer comparer,
        out SqlFailure? failure)
    {
        failure = null;
        int len = hi - lo;
        if (len <= 1)
        {
            return true;
        }
        int mid = lo + (len / 2);
        if (!MergeSortIds(arr, tmp, lo, mid, slots, slotWidth, keyCount, comparer, out failure)
            || !MergeSortIds(arr, tmp, mid, hi, slots, slotWidth, keyCount, comparer, out failure))
        {
            return false;
        }
        ReadOnlySpan<NativeVariant> slotSpan = CollectionsMarshal.AsSpan(slots);
        int i = lo, j = mid, k = lo;
        while (i < mid && j < hi)
        {
            if (!comparer.TryCompare(
                    slotSpan.Slice(arr[i] * slotWidth, keyCount),
                    slotSpan.Slice(arr[j] * slotWidth, keyCount),
                    out int cmp,
                    out failure))
            {
                return false;
            }
            if (cmp <= 0)
            {
                tmp[k++] = arr[i++];
            }
            else
            {
                tmp[k++] = arr[j++];
            }
        }
        while (i < mid)
        {
            tmp[k++] = arr[i++];
        }
        while (j < hi)
        {
            tmp[k++] = arr[j++];
        }
        Array.Copy(tmp, lo, arr, lo, len);
        return true;
    }
}

/// <summary>
/// Shared ACE-exact aggregate <c>Step</c>, <c>Finish</c>, composite group-key encoder, and spelling-ambiguity
/// evaluator used by <see cref="HashAggregateOp"/>, <see cref="StreamAggregateOp"/>, and <c>CrosstabMaterialize</c>
/// (Book v1.3 II-11 §13, <c>SQL-AGG</c>, <c>PAR-FOLD</c>, <c>F-115</c>).
/// </summary>
internal static unsafe class AggregateEvaluator
{
    public static AggregateState ToAggregateState(in SqlAggregateAccumulator acc) => new()
    {
        Count = acc.Count,
        Sum = acc.Sum,
        SumSquares = acc.SumSquares,
        Money = acc.Money,
        MoneySquares = acc.MoneySquares,
        DecimalSum = acc.DecimalSum,
        DecimalSumSquares = acc.DecimalSumSquares,
        Value = acc.Value,
        Seen = acc.Seen,
        SpellingAmbiguous = acc.SpellingAmbiguous,
    };

    public static SqlAggregateAccumulator ToAccumulator(in AggregateState st) => new()
    {
        Count = st.Count,
        Sum = st.Sum,
        SumSquares = st.SumSquares,
        Money = st.Money,
        MoneySquares = st.MoneySquares,
        DecimalSum = st.DecimalSum,
        DecimalSumSquares = st.DecimalSumSquares,
        Value = st.Value,
        Seen = st.Seen,
        SpellingAmbiguous = st.SpellingAmbiguous,
    };

    public static HashSet<ColumnDescriptor>? FindMixedBigIntSumColumns(IReadOnlyList<AggregateSpec> aggregates)
    {
        HashSet<ColumnDescriptor>? mixedBigIntSumColumns = null;
        for (int i = 0; i < aggregates.Count; i++)
        {
            AggregateSpec a = aggregates[i];
            if (a.Kind == AggregateKind.Sum && a.SourceColumn is { TypeCode: NativeTypes.BigInt } col)
            {
                for (int j = 0; j < aggregates.Count; j++)
                {
                    AggregateSpec other = aggregates[j];
                    if (other.Kind is AggregateKind.Min or AggregateKind.Max && ReferenceEquals(other.SourceColumn, col))
                    {
                        mixedBigIntSumColumns ??= [];
                        mixedBigIntSumColumns.Add(col);
                        break;
                    }
                }
            }
        }
        return mixedBigIntSumColumns;
    }

    public static bool TryEncodeGroupCompositeKey(
        NativeVariant[] probe,
        int keys,
        DatabaseCollation? collation,
        VarType[] commonTypes,
        bool[] isGuidCols,
        byte?[] bareTypes,
        TextKeyExtent[] extents,
        ref GroupCompositeKeyStore keyStore,
        out int encodedLength)
    {
        encodedLength = 0;
        Span<(byte NativeType, TextKeyExtent Extent, int MaxBytes)> codecs = keys <= 16
            ? stackalloc (byte, TextKeyExtent, int)[keys]
            : new (byte, TextKeyExtent, int)[keys];
        int totalMaxBytes = 0;
        for (int k = 0; k < keys; k++)
        {
            NativeVariant kv = probe[k];
            var vt = (VarType)kv.Vt;
            VarType effective;
            if (vt == VarType.Null)
            {
                effective = commonTypes[k];
            }
            else if (commonTypes[k] == VarType.Empty)
            {
                commonTypes[k] = vt;
                effective = vt;
            }
            else if (commonTypes[k] != vt)
            {
                return false;
            }
            else
            {
                effective = vt;
            }

            int units = 0;
            if (vt == VarType.Bstr)
            {
                ReadOnlySpan<char> chars = Bstrs.Chars(kv.Pointer);
                if (isGuidCols[k])
                {
                    if (chars.Length < 8 || !chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) || !chars.EndsWith("}") || !Guid.TryParse(chars[6..^1], out _))
                    {
                        return false;
                    }
                }
                else
                {
                    units = extents[k] == TextKeyExtent.IndexedPrefix ? Math.Min(chars.Length, 255) : chars.Length;
                }
            }
            else if (vt == (VarType.Array | VarType.UI1))
            {
                if (kv.Pointer == 0 || bareTypes[k] is not (NativeTypes.Binary or NativeTypes.ExtendedDateTime))
                {
                    return false;
                }
                (int Lower, int Count)[] shape = SafeArrays.Shape(kv.Pointer);
                if (shape.Length != 1
                    || (bareTypes[k] == NativeTypes.Binary && shape[0].Count == 0)
                    || (bareTypes[k] == NativeTypes.ExtendedDateTime && shape[0].Count != 42))
                {
                    return false;
                }
                units = shape[0].Count;
            }

            if (!CompositeSqlKeys.TryResolveFieldCodec(effective, isGuidCols[k], bareTypes[k], collation, units, out byte nt, out int mb))
            {
                return false;
            }
            codecs[k] = (nt, extents[k], mb);
            totalMaxBytes += mb;
        }

        Span<byte> scratch = keyStore.EnsureProbe(totalMaxBytes);
        int pos = 0;
        for (int k = 0; k < keys; k++)
        {
            (byte nt, TextKeyExtent ext, int mb) = codecs[k];
            if (!CompositeSqlKeys.TryWriteField(scratch[pos..], probe[k], nt, ext, mb, collation, ascending: true, ref keyStore.GuidBuf, ref keyStore.TextScratch, out int written))
            {
                return false;
            }
            pos += written;
        }
        encodedLength = IndexKeys.FinishComposite(scratch, pos);
        return true;
    }

    /// <summary>
    /// Steps one aggregate specification for the current row in <paramref name="row"/>, preserving exact ACE 16
    /// numeric, currency, decimal, BigInt, Single, Double, Min/Max spelling, and First/Last semantics.
    /// </summary>
    public static bool Step(
        BoundSelect plan,
        IExpressionRow row,
        AggregateSpec a,
        ExpressionEvaluator? argEvaluator,
        ref AggregateState s,
        HashSet<ColumnDescriptor>? mixedBigIntSumColumns,
        ref SqlFailure? unprobedMixedBigInt,
        Func<ExpressionFailure, SqlFailure> mapFailure,
        out SqlFailure? failure,
        SelectProjectionCoercer.ConditionalEvaluators? condEvaluator = null)
    {
        failure = null;
        if (a.Kind == AggregateKind.CountRows)
        {
            s.Count++;
            return true;
        }
        NativeVariant v;
        bool valIsDt2;
        bool valIsGuid;
        if (condEvaluator is not null)
        {
            if (!SelectProjectionCoercer.TryEvaluateWithEvaluator(null, condEvaluator, row, plan.Context, SqlPhase.Open, plan.Source, out v, out ColumnSemanticFlags rawFlags, out failure))
            {
                return false;
            }
            valIsDt2 = (rawFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
            valIsGuid = (rawFlags & ColumnSemanticFlags.Guid) != 0;
        }
        else
        {
            ExpressionEvaluator argument = argEvaluator!;
            if (!argument.Evaluate(row))
            {
                failure = mapFailure(argument.LastFailure!);
                return false;
            }
            v = argument.Value;
            valIsDt2 = argument.ValueIsExtendedDateTime;
            valIsGuid = argument.ValueIsGuid;
        }
        bool isNull = v.Vt == (ushort)VarType.Null;
        if (a.SourceColumn is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 }
            && a.Kind == AggregateKind.Sum
            && !isNull)
        {
            // r-dec-read/{accdb,mdb}-daofield-{dao-put,sql-literal} (calls 186, 97) & r-q126 (a42..a46):
            // SUM(N) over non-null Precision-38 Scale-0 Decimal fails 3464 at open; Null rows and MIN/MAX/FIRST/LAST proceed cleanly.
            failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
            return false;
        }
        TextCollation? collation = plan.Context.DatabaseOrder;
        switch (a.Kind)
        {
            case AggregateKind.Count:
                s.Count += isNull ? 0 : 1;
                break;
            case AggregateKind.Sum or AggregateKind.Avg when !isNull:
                if (a.Kind == AggregateKind.Sum && mixedBigIntSumColumns is not null && a.SourceColumn is { } col
                    && mixedBigIntSumColumns.Contains(col) && v.Vt == (ushort)VarType.I8)
                {
                    long raw = v.Int64;
                    if (raw is long.MinValue or (long.MinValue + 1))
                    {
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return false;
                    }
                    if (raw is < -50L or > 3000000000L)
                    {
                        unprobedMixedBigInt ??= SqlFailure.Open(
                            SqlPhase.Open,
                            "NotModelled.BigIntMixedAggregateThreshold",
                            $"SUM({col.Name}) co-occurring with MIN/MAX({col.Name}) over BIGINT value {raw} outside recorded passing range [-50, 3000000000] (r-q48-ado-batch-edits/bi-agg-g5-isolate-accdb, r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb)");
                    }
                }
                s.Seen = true;
                s.Count++;
                if (a.Result == VarType.Currency)
                {
                    // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a02, a03, a05, a33):
                    // Currency Sum/Avg coerces any runtime numeric/Date/Bool/Decimal/numeric-Text value to VT_CY;
                    // non-numeric text or Binary fails ACE 3464, range overflow fails ACE 6.
                    if (!TryCoerceToCurrency(v, plan.Context, out long moneyValue, out failure))
                    {
                        return false;
                    }
                    long next;
                    try
                    {
                        next = checked(s.Money + moneyValue);
                    }
                    catch (OverflowException)
                    {
                        // SQL-AGG: Sum(Currency) overflows at open (error 6) when a group exceeds the range; PAR-FOLD: so
                        // does Avg(Currency), whenever the running total leaves the range (r-par-1/fold-currency-avg-minmax
                        // g 1, 2, 4, 5, 6, 11, 12).
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return false;
                    }
                    s.Money = next;
                }
                else if (a.Result == VarType.Decimal || a.DecimalSumToDouble)
                {
                    // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a06..a08, a34, a35, a48, a51):
                    // Decimal Sum/Avg coerces any runtime numeric/Currency/Date/Bool/numeric-Text value to 96-bit decimal;
                    // non-numeric text or Binary fails ACE 3464, overflow fails ACE 6.
                    if (!TryCoerceToDecimal(v, plan.Context, out decimal d, out failure))
                    {
                        return false;
                    }
                    decimal next;
                    try
                    {
                        next = s.Count == 1 ? d : checked(s.DecimalSum + d);
                    }
                    catch (OverflowException)
                    {
                        if (a.DecimalSumToDouble)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DecimalSumOverflow", "overflow of DECIMAL(28,20) Sum(x * 1) or Avg(x) is not recorded");
                            return false;
                        }
                        // r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*, subq-grp-decagg-ado-*:
                        // Decimal Sum/Avg exceeding 96-bit Decimal range overflows (6 DAO / 0x80040E57 ADO) at open.
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return false;
                    }
                    s.DecimalSum = next;
                }
                else
                {
                    // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a01, a04..a20, a25..a32, a47..a50, a64, a67):
                    // Double Sum/Avg parses numeric Text (including bare Text columns) and coerces Decimal/BigInt/Date/Bool/Currency to Double;
                    // non-numeric Text, empty string "", or Binary fails ACE 3464.
                    double d;
                    if (v.Vt == (ushort)VarType.Bstr)
                    {
                        if (!SqlParameters.Convert(v, ScalarOperation.CDbl, plan.Context, out NativeVariant converted))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
                            return false;
                        }
                        d = converted.Double;
                    }
                    else if (v.Vt == (ushort)VarType.Decimal)
                    {
                        d = (double)OwnedVariant.ReadDecimal(v).ToDecimal();
                    }
                    else if (!RelationalOrder.Number(v, out d))
                    {
                        failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                    s.Sum += d; // PAR-FOLD: a strictly sequential sum in feed order
                    if (double.IsInfinity(s.Sum))
                    {
                        // r-sql-13b/agg-sum-boundary: a Double Sum or Avg beyond the range is error 6 at open (SQL-AGG: none below 1E308).
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return false;
                    }
                }
                break;
            case AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP when !isNull:
                s.Seen = true;
                s.Count++;
                if ((a.SourceColumn?.CalculatedResultType ?? a.SourceColumn?.TypeCode) == NativeTypes.Currency)
                {
                    if (!TryCoerceToCurrency(v, plan.Context, out long cyVal, out failure))
                    {
                        return false;
                    }
                    NativeVariant cyVar = new() { Vt = (ushort)VarType.Currency, Int64 = cyVal };
                    // r-par-1/fold-currency-var-stdev, r-fix-expr-sql/agg-stat-argument-types-renamed:
                    // Currency variance squares and sums in VT_CY (underflowing 0.0001^2 to 0, overflowing |x| > ~3.037e7 with error 6).
                    ScalarOutcome mul = ScalarKernel.Apply(
                        ScalarDescriptor.Binary(ScalarOperation.Multiply, 0, OperandContract.Expression, OperandContract.Expression),
                        cyVar,
                        cyVar,
                        plan.Context);
                    if (!mul.Succeeded || mul.Value.Vt != (ushort)VarType.Currency)
                    {
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return false;
                    }
                    try
                    {
                        s.Money = checked(s.Money + cyVal);
                        s.MoneySquares = checked(s.MoneySquares + mul.Value.Int64);
                    }
                    catch (OverflowException)
                    {
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return false;
                    }
                }
                else if (a.SourceColumn?.TypeCode == NativeTypes.Numeric)
                {
                    if (!TryCoerceToDecimal(v, plan.Context, out decimal d, out failure))
                    {
                        return false;
                    }
                    // r-par-1/fold-decimal-avg-var-forms, r-fix-expr-sql/fold-decimal-avg-var-forms:
                    // Decimal variance squares and sums in 96-bit Decimal (overflowing error 6 when x^2 or running sum leaves range).
                    try
                    {
                        decimal sq = checked(d * d);
                        s.DecimalSum = s.Count == 1 ? d : checked(s.DecimalSum + d);
                        s.DecimalSumSquares = s.Count == 1 ? sq : checked(s.DecimalSumSquares + sq);
                    }
                    catch (OverflowException)
                    {
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return false;
                    }
                }
                else
                {
                    double dx;
                    double sq;
                    if (v.Vt == (ushort)VarType.R4)
                    {
                        // r-par-1/fold-single-groups calls 65..115: Single squares in VT_R4 (underflowing 1e-45^2 to 0,
                        // rounding 0.1f^2 in float32), widening to VT_R8 when Single overflows (3.4e38^2), then sums in Double.
                        float fx = BitConverter.Int32BitsToSingle((int)v.Int64);
                        dx = fx;
                        float sqf = fx * fx;
                        sq = float.IsInfinity(sqf) ? dx * dx : sqf;
                    }
                    else if (v.Vt == (ushort)VarType.Bstr)
                    {
                        // r-sql-13b/agg-stat-argument-types calls 105, 115 & r-q126 (a15, a26): numeric text converts to Double; non-numeric fails 3464.
                        if (!SqlParameters.Convert(v, ScalarOperation.CDbl, plan.Context, out NativeVariant converted))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
                            return false;
                        }
                        dx = converted.Double;
                        sq = dx * dx;
                    }
                    else if (v.Vt == (ushort)VarType.Decimal)
                    {
                        // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a06..a08, a48, a51):
                        // Decimal expressions / derived columns accumulate into Double statistical recurrence.
                        dx = (double)OwnedVariant.ReadDecimal(v).ToDecimal();
                        sq = dx * dx;
                    }
                    else if (RelationalOrder.Number(v, out dx))
                    {
                        sq = dx * dx;
                    }
                    else
                    {
                        failure = SqlFailure.Ace(SqlPhase.Open, 3464, SqlMessages.DataTypeMismatch);
                        return false;
                    }
                    s.Sum += dx;
                    s.SumSquares += sq;
                    if (double.IsInfinity(s.Sum) || double.IsInfinity(s.SumSquares))
                    {
                        // r-q-expr-sql/agg-var-recurrence g7 (1e154): squares leaving Double range fail Overflow (6) at open.
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return false;
                    }
                }
                break;
            case AggregateKind.Min or AggregateKind.Max when !isNull:
                {
                    NativeVariant coerced = default;
                    NativeVariant eff = v;
                    if (a.SourceColumn is null
                        && a.FieldType is 3 or 4 or 5 or 6 or 7 or 8 or 10 or 16 or 20
                        && (v.Vt != (ushort)a.Result || valIsGuid || valIsDt2))
                    {
                        if (SelectProjectionCoercer.TryProjectValue(v, a.FieldType, plan.Context, SqlPhase.Open, out coerced, out SqlFailure? projFail, valIsDt2, allowDomainExtendedDateTimeText: true, valueIsGuid: valIsGuid))
                        {
                            eff = coerced;
                        }
                        else if (projFail is not null)
                        {
                            failure = projFail;
                            return false;
                        }
                    }
                    try
                    {
                        if (!s.Seen)
                        {
                            s.Value = SelectValues.Copy(eff);
                            s.Seen = true;
                            break;
                        }
                        bool compared = (a.FieldType == 15 || a.SourceColumn?.TypeCode == NativeTypes.Guid)
                            ? RelationalOrder.TryCompareGuid(eff, s.Value, out int c)
                            : (a.FieldType == 26 || a.SourceColumn?.TypeCode == NativeTypes.ExtendedDateTime)
                                ? RelationalOrder.TryCompareExtendedDateTime(eff, s.Value, out c)
                                : RelationalOrder.TryCompare(eff, s.Value, collation, out c);
                        if (!compared)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "Min or Max over values the relational order does not rank");
                            return false;
                        }
                        if (a.Kind == AggregateKind.Min ? c < 0 : c > 0)
                        {
                            Replace(ref s.Value, eff);
                            s.SpellingAmbiguous = false;
                        }
                        else if (c == 0 && !SelectCursor.AreVariantsSame(eff, s.Value))
                        {
                            // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a52..a63),
                            // r-sql-13b/agg-min-max-text, r-q-expr-sql/eq-repr-order, r-def-expr-sql/str-group-distinct-order-union:
                            // ACE keeps the first-seen spelling on collation ties (ASCII case, ß/ss, ae/æ, trailing spaces, Kana),
                            // except an empty string "" tied with a non-empty equal-weight string (e.g. " " / "  " / "\0") is replaced by the non-empty spelling.
                            if (a.FieldType != 12
                                && eff.Vt == (ushort)VarType.Bstr
                                && s.Value.Vt == (ushort)VarType.Bstr
                                && Bstrs.Chars(s.Value.Pointer).IsEmpty
                                && !Bstrs.Chars(eff.Pointer).IsEmpty)
                            {
                                Replace(ref s.Value, eff);
                            }
                        }
                    }
                    finally
                    {
                        SelectValues.Clear(ref coerced);
                    }
                    break;
                }
            case AggregateKind.First when !s.Seen:
                {
                    NativeVariant coerced = default;
                    NativeVariant eff = v;
                    if (!isNull
                        && a.SourceColumn is null
                        && a.FieldType is 3 or 4 or 5 or 6 or 7 or 8 or 10 or 16 or 20
                        && (v.Vt != (ushort)a.Result || valIsGuid || valIsDt2))
                    {
                        if (SelectProjectionCoercer.TryProjectValue(v, a.FieldType, plan.Context, SqlPhase.Open, out coerced, out SqlFailure? projFail, valIsDt2, allowDomainExtendedDateTimeText: true, valueIsGuid: valIsGuid))
                        {
                            eff = coerced;
                        }
                        else if (projFail is not null)
                        {
                            failure = projFail;
                            return false;
                        }
                    }
                    try
                    {
                        s.Value = SelectValues.Copy(eff);
                        s.Seen = true;
                    }
                    finally
                    {
                        SelectValues.Clear(ref coerced);
                    }
                    break;
                }
            case AggregateKind.Last:
                {
                    NativeVariant coerced = default;
                    NativeVariant eff = v;
                    if (!isNull
                        && a.SourceColumn is null
                        && a.FieldType is 3 or 4 or 5 or 6 or 7 or 8 or 10 or 16 or 20
                        && (v.Vt != (ushort)a.Result || valIsGuid || valIsDt2))
                    {
                        if (SelectProjectionCoercer.TryProjectValue(v, a.FieldType, plan.Context, SqlPhase.Open, out coerced, out SqlFailure? projFail, valIsDt2, allowDomainExtendedDateTimeText: true, valueIsGuid: valIsGuid))
                        {
                            eff = coerced;
                        }
                        else if (projFail is not null)
                        {
                            failure = projFail;
                            return false;
                        }
                    }
                    try
                    {
                        Replace(ref s.Value, eff);
                        s.Seen = true;
                    }
                    finally
                    {
                        SelectValues.Clear(ref coerced);
                    }
                    break;
                }
        }
        return true;
    }

    private static bool TryCoerceToCurrency(in NativeVariant v, ExpressionContext context, out long money, out SqlFailure? failure)
    {
        money = 0;
        failure = null;
        if (v.Vt == (ushort)VarType.Currency)
        {
            money = v.Int64;
            return true;
        }
        if (v.Vt == (ushort)VarType.Decimal)
        {
            try
            {
                money = decimal.ToOACurrency(OwnedVariant.ReadDecimal(v).ToDecimal());
                return true;
            }
            catch (OverflowException)
            {
                failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                return false;
            }
        }
        if (SqlParameters.Convert(v, ScalarOperation.CCur, context, out NativeVariant converted)
            && converted.Vt == (ushort)VarType.Currency)
        {
            money = converted.Int64;
            return true;
        }
        ScalarOutcome ccur = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CCur, 0, OperandContract.Expression), v, context);
        if (ccur.Succeeded && ccur.Value.Vt == (ushort)VarType.Currency)
        {
            money = ccur.Value.Int64;
            return true;
        }
        int errNum = !ccur.Succeeded && ccur.Failure.Number == AceError.Overflow ? AceError.Overflow : 3464;
        failure = SqlFailure.Ace(SqlPhase.Open, errNum, errNum == AceError.Overflow ? AceError.Describe(AceError.Overflow) : SqlMessages.DataTypeMismatch);
        return false;
    }

    private static bool TryCoerceToDecimal(in NativeVariant v, ExpressionContext context, out decimal dec, out SqlFailure? failure)
    {
        dec = 0m;
        failure = null;
        if (v.Vt == (ushort)VarType.Decimal)
        {
            dec = OwnedVariant.ReadDecimal(v).ToDecimal();
            return true;
        }
        if (v.Vt == (ushort)VarType.Currency)
        {
            dec = decimal.FromOACurrency(v.Int64);
            return true;
        }
        if (RelationalOrder.Integral(v, out long intVal))
        {
            dec = intVal;
            return true;
        }
        NativeVariant src = v;
        if (OwnedVariant.TryChangeScalar(&src, VarType.Decimal, context.Lcid, out NativeVariant converted, out int hr))
        {
            dec = OwnedVariant.ReadDecimal(converted).ToDecimal();
            return true;
        }
        const int DispEOverflow = unchecked((int)0x8002000A);
        int errNum = hr == DispEOverflow ? AceError.Overflow : 3464;
        failure = SqlFailure.Ace(SqlPhase.Open, errNum, errNum == AceError.Overflow ? AceError.Describe(AceError.Overflow) : SqlMessages.DataTypeMismatch);
        return false;
    }

    public static NativeVariant Finish(
        BoundSelect plan,
        AggregateSpec a,
        ref AggregateState s,
        out SqlFailure? failure)
    {
        failure = null;
        switch (a.Kind)
        {
            case AggregateKind.CountRows or AggregateKind.Count:
                // A-04 §§3.2, 6.5 (D-LARGE-6, N11): checked 64-bit count bounded to signed 32-bit int.MaxValue.
                if (s.Count > int.MaxValue)
                {
                    failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                    return ScalarLiterals.Null;
                }
                return new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)s.Count };
            case AggregateKind.Sum when s.Seen && a.Result == VarType.Decimal:
                if (Exceeds28Digits(s.DecimalSum))
                {
                    // r-fix-expr-sql/fold-decimal-28-digits: 29-digit sum within 96 bits fails 3761 at open.
                    failure = SqlFailure.Ace(SqlPhase.Open, 3761, SqlMessages.DecimalPrecisionTooSmall);
                    return ScalarLiterals.Null;
                }
                return OwnedVariant.DecimalCell(DecimalValue.FromDecimal(s.DecimalSum));
            case AggregateKind.Sum when s.Seen && a.DecimalSumToDouble:
                return new NativeVariant { Vt = (ushort)VarType.R8, Double = (double)s.DecimalSum };
            case AggregateKind.Sum when s.Seen:
                return a.Result == VarType.Currency ? new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = s.Money } : new NativeVariant { Vt = (ushort)VarType.R8, Double = s.Sum };
            case AggregateKind.Avg when s.Seen && a.DecimalSumToDouble:
                // r-fix-expr-sql/fold-decimal-avg-var-forms (04deca2ebd.a1 calls 306, 396, 486):
                // Avg(x) over DECIMAL(28, 20) computes the exact Decimal quotient and publishes VT_R8 (1, 0.2, 0.5).
                if (Exceeds28Digits(s.DecimalSum))
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.DecimalSumOverflow", "overflow of DECIMAL(28,20) Avg(x) beyond 28 digits is not recorded");
                    return ScalarLiterals.Null;
                }
                return new NativeVariant { Vt = (ushort)VarType.R8, Double = (double)(s.DecimalSum / s.Count) };
            case AggregateKind.Avg when s.Seen && a.Result == VarType.Decimal:
                {
                    if (Exceeds28Digits(s.DecimalSum))
                    {
                        // r-fix-expr-sql/fold-decimal-avg-var-forms call 97: AVG fails 3761 when the running sum before
                        // division exceeds 28 decimal digits (10^28), even though the value fits in 96 bits.
                        failure = SqlFailure.Ace(SqlPhase.Open, 3761, SqlMessages.DecimalPrecisionTooSmall);
                        return ScalarLiterals.Null;
                    }
                    // r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*, subq-grp-decagg-ado-*, r-fix-expr-sql/fold-decimal-avg-var-forms:
                    // full 96-bit oleaut32 VarDiv quotient with trailing-zero stripping (up to 29 significant digits, e.g.
                    // 1.5 scale 1, 25.571442857142857142857142857 scale 27, 1.3333333333333333333333333333 scale 28).
                    NativeVariant sumVar = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(s.DecimalSum));
                    NativeVariant countVar = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(s.Count));
                    ScalarOutcome div = ScalarKernel.Apply(
                        ScalarDescriptor.Binary(ScalarOperation.Divide, 0, OperandContract.Expression, OperandContract.Expression),
                        sumVar,
                        countVar,
                        plan.Context);
                    if (!div.Succeeded)
                    {
                        ScalarFailure df = div.Failure;
                        failure = df.Kind == ScalarFailureKind.NotModelled
                            ? SqlFailure.Open(SqlPhase.Open, $"NotModelled.{df.Case}", df.Describe())
                            : SqlFailure.Ace(SqlPhase.Open, df.Number, AceError.Describe(df.Number));
                        return ScalarLiterals.Null;
                    }
                    return div.Value;
                }
            case AggregateKind.Avg when s.Seen && a.Result == VarType.Currency:
                // PAR-FOLD (r-par-1/fold-currency-avg-minmax): the exact Currency total as a Double, divided by the count
                // in Double and rounded back to Currency. g 3 [-1, 1, 922337203685477.5807] gives 307445734561825.875
                // (the total's Double 922337203685477.625 / 3, call 25), not the exact 307445734561825.8602; g 9
                // [0.0001, 0.0002] gives 0.0001 (0.0003 / 2 in Double lies below the half, call 85), not the decimal
                // half-even 0.0002; g 7, 8, 10 give 0.0002, 0.3333, 100000000.0002 (calls 65, 75, 95).
                if (!SelectCursor.TryCurrencyOf((s.Money / 10000.0) / s.Count, out long money))
                {
                    // A quotient beyond the Currency range (possible only within a unit of the limits) is not recorded.
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AvgCurrencyRange", "Avg(Currency) whose Double quotient rounds outside the Currency range");
                    return ScalarLiterals.Null;
                }
                return new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = money };
            case AggregateKind.Avg when s.Seen:
                return new NativeVariant { Vt = (ushort)VarType.R8, Double = s.Sum / s.Count };
            case AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP when s.Seen:
                {
                    if (s.Count == 1)
                    {
                        // qualified.md SQL-AGG, r-sql-1/agg-single, r-sql-13b/agg-stat-argument-types call 5:
                        // for n = 1, Var and StDev are Null; VarP and StDevP are 0.
                        return a.Kind is AggregateKind.Var or AggregateKind.StDev
                            ? ScalarLiterals.Null
                            : new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 };
                    }
                    bool sample = a.Kind is AggregateKind.Var or AggregateKind.StDev;
                    double variance;
                    if ((a.SourceColumn?.CalculatedResultType ?? a.SourceColumn?.TypeCode) == NativeTypes.Currency)
                    {
                        // r-par-1/fold-currency-var-stdev, r-fix-expr-sql/agg-stat-argument-types-renamed
                        NativeVariant cySum = new() { Vt = (ushort)VarType.Currency, Int64 = s.Money };
                        ScalarOutcome sqSum = ScalarKernel.Apply(
                            ScalarDescriptor.Binary(ScalarOperation.Multiply, 0, OperandContract.Expression, OperandContract.Expression),
                            cySum,
                            cySum,
                            plan.Context);
                        if (!sqSum.Succeeded || sqSum.Value.Vt != (ushort)VarType.Currency)
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return ScalarLiterals.Null;
                        }
                        long diff;
                        try
                        {
                            diff = checked(checked(s.Count * s.MoneySquares) - sqSum.Value.Int64);
                        }
                        catch (OverflowException)
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return ScalarLiterals.Null;
                        }
                        double n = s.Count;
                        double num = Math.Abs(diff / 10000.0);
                        variance = sample ? num / (n * (n - 1.0)) : num / (n * n);
                    }
                    else if (a.SourceColumn?.TypeCode == NativeTypes.Numeric)
                    {
                        // r-par-1/fold-decimal-avg-var-forms (FD scale 4), r-fix-expr-sql/fold-decimal-avg-var-forms (FD0 scale 0, FD20 scale 20):
                        // Decimal variance squares and sums in 96-bit Decimal. For FD/FD0 (scale <= 14), sum stays exact Decimal;
                        // for FD20 (scale 20, where Avg also drops to VT_R8), sum rounds through Double/VarDecFromR8 (FD20 g1 -> 2E-20, g2 -> 0.01).
                        try
                        {
                            decimal n = s.Count;
                            decimal sumForSquare = s.DecimalSum;
                            if (a.SourceColumn.NumericScale == 20)
                            {
                                NativeVariant r8 = new() { Vt = (ushort)VarType.R8, Double = (double)s.DecimalSum };
                                if (!OwnedVariant.TryChangeScalar(&r8, VarType.Decimal, plan.Context.Lcid, out NativeVariant decFromR8, out _))
                                {
                                    failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                    return ScalarLiterals.Null;
                                }
                                sumForSquare = OwnedVariant.ReadDecimal(decFromR8).ToDecimal();
                            }
                            decimal num = Math.Abs(checked(checked(n * s.DecimalSumSquares) - checked(sumForSquare * sumForSquare)));
                            // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 82[6].3, 82[7].3),
                            // r-par-1/fold-decimal-avg-var-forms (FD), r-fix-expr-sql/fold-decimal-avg-var-forms (FD0, FD20):
                            // Decimal Var/StDev divides in 96-bit Decimal via OLEAUT32 VarDiv (which strips trailing zeros,
                            // e.g. FD20 g=1 -> 2E-20 scale 20 rather than scale 28) and converts to Double via VarR8FromDec
                            // (VariantChangeTypeEx VT_DECIMAL -> VT_R8), matching FD g=1..3 [9c59ed9e9b923b45], FD20 g=1 [2E-20],
                            // and r-q100 [aaaaaaaaaae06540 / 712120c986752a40] bit-for-bit.
                            decimal denom = sample ? checked(n * (n - 1m)) : checked(n * n);
                            NativeVariant numVar = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(num));
                            NativeVariant denomVar = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(denom));
                            ScalarOutcome div = ScalarKernel.Apply(
                                ScalarDescriptor.Binary(ScalarOperation.Divide, 0, OperandContract.Expression, OperandContract.Expression),
                                numVar,
                                denomVar,
                                plan.Context);
                            if (!div.Succeeded)
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                return ScalarLiterals.Null;
                            }
                            NativeVariant decQuotient = div.Value;
                            if (!OwnedVariant.TryChangeScalar(&decQuotient, VarType.R8, plan.Context.Lcid, out NativeVariant r8Var, out _))
                            {
                                failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                                return ScalarLiterals.Null;
                            }
                            variance = r8Var.Double;
                        }
                        catch (OverflowException)
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return ScalarLiterals.Null;
                        }
                    }
                    else
                    {
                        // qualified.md SQL-AGG-NUMERIC (r-q-expr-sql/agg-var-recurrence, r-fix-expr-sql/agg-numeric-per-group,
                        // r-par-1/fold-double-large-var, fold-double-routes-var-minmax, fold-single-groups):
                        // single-pass IEEE Double recurrence |n*sum(x^2) - (sum(x))^2| / (n*(n-1)) or / n^2.
                        double n = s.Count;
                        double raw = (n * s.SumSquares) - (s.Sum * s.Sum);
                        if (double.IsInfinity(raw) || double.IsNaN(raw))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return ScalarLiterals.Null;
                        }
                        double num = Math.Abs(raw);
                        variance = sample ? num / (n * (n - 1.0)) : num / (n * n);
                    }
                    if (double.IsInfinity(variance) || double.IsNaN(variance))
                    {
                        failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                        return ScalarLiterals.Null;
                    }
                    double result = a.Kind is AggregateKind.StDev or AggregateKind.StDevP ? Math.Sqrt(variance) : variance;
                    return new NativeVariant { Vt = (ushort)VarType.R8, Double = result };
                }
            case AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last when s.Seen:
                NativeVariant v = s.Value;
                s.Value = default;
                if (a.Kind is AggregateKind.Min or AggregateKind.Max
                    && a.FieldType == 10
                    && v.Vt == (ushort)VarType.Bstr
                    && Bstrs.Chars(v.Pointer).IsEmpty)
                {
                    // evidence/r-ado-1b/fields-meta-expressions & evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a53, a59..a63):
                    // Min/Max returning zero-length "" returns VT_NULL across ungrouped, grouped, expression, derived, and crosstab shapes.
                    SelectValues.Clear(ref v);
                    return ScalarLiterals.Null;
                }
                if (a.Result == VarType.I4 && v.Vt == (ushort)VarType.UI1)
                {
                    v = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (byte)v.Int64 };
                }
                else if (a.Result == VarType.I2 && v.Vt == (ushort)VarType.Bool)
                {
                    // r-sql-13b/agg-yesno-memo-guid, r-def-cursor-dao/query-field-metadata-aggregates:
                    // Min/Max/First/Last of Yes/No return VT_I2 (-1 for True, 0 for False).
                    v = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)(short)v.Int64 };
                }
                return v;
            default:
                return ScalarLiterals.Null;
        }
    }

    private static void Replace(ref NativeVariant slot, in NativeVariant value)
    {
        SelectValues.Clear(ref slot);
        slot = SelectValues.Copy(value);
    }

    private static bool Exceeds28Digits(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        uint hi = (uint)bits[2];
        uint mid = (uint)bits[1];
        uint lo = (uint)bits[0];
        // 10^28 = 0x204FCE5E_3E250261_10000000: 29 decimal digits in 96-bit Decimal exceeds ACE's 28-digit ceiling (3761).
        return hi > 0x204FCE5Eu
            || (hi == 0x204FCE5Eu && (mid > 0x3E250261u || (mid == 0x3E250261u && lo >= 0x10000000u)));
    }

    /// <summary>
    /// Non-Memo BSTR spelling equivalence for <c>Min</c>/<c>Max</c> first-row preservation
    /// (r-sql-13b/agg-min-max-text #5/#15/#25/#35 ASCII case; r-q-expr-sql/eq-repr-order #29/#84/#139 æ/ae ligature
    /// on General collation): admits ASCII case and (under General collation) <c>æ</c>/<c>ae</c> (<c>Æ</c>/<c>AE</c>)
    /// without trailing-space trimming.
    /// </summary>
    internal static bool EqualsMinMaxFirstRowSpelling(ReadOnlySpan<char> a, ReadOnlySpan<char> b, bool allowAeLigature)
    {
        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            char ca = a[ia], cb = b[ib];
            if (allowAeLigature && ca is '\u00E6' or '\u00C6')
            {
                if (cb is '\u00E6' or '\u00C6')
                {
                    ia++;
                    ib++;
                    continue;
                }
                if (ib + 1 < b.Length && ToAsciiLower(cb) == 'a' && ToAsciiLower(b[ib + 1]) == 'e')
                {
                    ia++;
                    ib += 2;
                    continue;
                }
                return false;
            }
            if (allowAeLigature && cb is '\u00E6' or '\u00C6')
            {
                if (ia + 1 < a.Length && ToAsciiLower(ca) == 'a' && ToAsciiLower(a[ia + 1]) == 'e')
                {
                    ia += 2;
                    ib++;
                    continue;
                }
                return false;
            }
            if (ca != cb && ToAsciiLower(ca) != ToAsciiLower(cb))
            {
                return false;
            }
            ia++;
            ib++;
        }
        return ia == a.Length && ib == b.Length;
    }

    private static char ToAsciiLower(char c) => (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c;

    private static bool IsKana(char c) => (c >= '\u3041' && c <= '\u3096') || (c >= '\u30A1' && c <= '\u30F6');
}
