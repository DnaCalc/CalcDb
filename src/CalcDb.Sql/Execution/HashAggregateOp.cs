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
    private const int BudgetLeaseBatchGroups = 256;

    /// <summary>
    /// Open-addressed primitive <see cref="long"/> hash table for single fixed-width scalar <c>GROUP BY</c> keys
    /// (<c>Long</c>, <c>Integer</c>, <c>Byte</c>, <c>Currency</c>, <c>DateTime</c>, <c>Boolean</c>) with a dedicated
    /// <c>NULL</c> group slot and primitive <see cref="Array.Sort{TKey,TValue}(TKey[],TValue[])"/> key-order drain
    /// (Wave W225). Bypasses per-row <see cref="GroupCompositeKeyStore"/> byte-array encoding and FNV hashing while
    /// falling back seamlessly to <see cref="GroupRelationalHashStore"/> on mixed runtime <see cref="VarType"/>s.
    /// </summary>
    private struct ScalarLongGroupHashTable
    {
        private long[] _keys;
        private int[] _groupIds;
        private int _mask;
        private int _count;
        private int _nullGroupId;
        private VarType _vt;

        public ScalarLongGroupHashTable(int initialCapacity = 64)
        {
            int cap = 64;
            while (cap < initialCapacity)
            {
                cap <<= 1;
            }
            _keys = new long[cap];
            _groupIds = new int[cap];
            Array.Fill(_groupIds, -1);
            _mask = cap - 1;
            _count = 0;
            _nullGroupId = -1;
            _vt = VarType.Empty;
        }

        public static bool CanAttemptForPlan(BoundSelect plan, SqlKeyColumnSpec[] keySpecs) =>
            plan.Keys.Count == 1
            && !plan.KeyCoerceToText[0]
            && (plan.KeyConditionalPlans.Count == 0 || plan.KeyConditionalPlans[0] is null)
            && !plan.KeyMemoPrefix[0]
            && !keySpecs[0].IsGuid
            && keySpecs[0].BareNativeType is null
                or NativeTypes.Long
                or NativeTypes.Integer
                or NativeTypes.Byte
                or NativeTypes.Currency
                or NativeTypes.DateTime
                or NativeTypes.Boolean;

        public bool TryExtractKey(in NativeVariant v, out bool isNull, out long key)
        {
            if (v.Vt == (ushort)VarType.Null)
            {
                isNull = true;
                key = 0;
                return true;
            }
            var vt = (VarType)v.Vt;
            if (vt is not (VarType.I4 or VarType.I2 or VarType.UI1 or VarType.Currency or VarType.Date or VarType.Bool))
            {
                isNull = false;
                key = 0;
                return false;
            }
            if (_vt == VarType.Empty)
            {
                _vt = vt;
            }
            else if (_vt != vt)
            {
                isNull = false;
                key = 0;
                return false;
            }

            isNull = false;
            switch (vt)
            {
                case VarType.I4:
                    key = (int)v.Int64;
                    return true;
                case VarType.I2:
                    key = (short)v.Int64;
                    return true;
                case VarType.UI1:
                    key = (byte)v.Int64;
                    return true;
                case VarType.Currency:
                    key = v.Int64;
                    return true;
                case VarType.Bool:
                    key = (short)v.Int64 != 0 ? -1L : 0L;
                    return true;
                case VarType.Date:
                    // Preserve exact IEEE-754 bits (including -0.0 distinct from +0.0 and NaN) so grouping and
                    // DoubleBitsToSortableInt64 ordering match RelationalOrder.Compare bit-for-bit (BUG-CRB-015).
                    key = v.Int64;
                    return true;
                default:
                    key = 0;
                    return false;
            }
        }

        public readonly int FindGroup(bool isNull, long key)
        {
            if (isNull)
            {
                return _nullGroupId;
            }
            ulong h = unchecked((ulong)key * 0x9E3779B97F4A7C15UL);
            int slot = (int)((h ^ (h >> 32)) & (uint)_mask);
            long[] keys = _keys;
            int[] ids = _groupIds;
            int mask = _mask;
            while (true)
            {
                int g = ids[slot];
                if (g < 0)
                {
                    return -1;
                }
                if (keys[slot] == key)
                {
                    return g;
                }
                slot = (slot + 1) & mask;
            }
        }

        public void AddGroup(bool isNull, long key, int groupId)
        {
            if (isNull)
            {
                _nullGroupId = groupId;
                return;
            }
            if ((_count + 1) * 10 >= _keys.Length * 7)
            {
                Grow();
            }
            ulong h = unchecked((ulong)key * 0x9E3779B97F4A7C15UL);
            int slot = (int)((h ^ (h >> 32)) & (uint)_mask);
            while (_groupIds[slot] >= 0)
            {
                slot = (slot + 1) & _mask;
            }
            _keys[slot] = key;
            _groupIds[slot] = groupId;
            _count++;
        }

        public void SetExpectedVarType(VarType vt) => _vt = vt;

        public readonly void WriteSortedGroupIds(List<int> target)
        {
            target.Clear();
            if (_nullGroupId >= 0)
            {
                target.Add(_nullGroupId);
            }
            if (_count == 0)
            {
                return;
            }
            long[] sortedKeys = new long[_count];
            int[] sortedIds = new int[_count];
            int pos = 0;
            bool isDate = _vt == VarType.Date;
            for (int i = 0; i < _groupIds.Length; i++)
            {
                int g = _groupIds[i];
                if (g >= 0)
                {
                    long k = _keys[i];
                    sortedKeys[pos] = isDate ? DoubleBitsToSortableInt64(k) : k;
                    sortedIds[pos] = g;
                    pos++;
                }
            }
            if (_count > 1)
            {
                Array.Sort(sortedKeys, sortedIds);
            }
            for (int i = 0; i < sortedIds.Length; i++)
            {
                target.Add(sortedIds[i]);
            }
        }

        private static long DoubleBitsToSortableInt64(long bits) =>
            bits >= 0 ? bits : unchecked((long)((ulong)bits ^ 0x7FFF_FFFF_FFFF_FFFFUL));

        private void Grow()
        {
            int newCap = _keys.Length << 1;
            int newMask = newCap - 1;
            long[] newKeys = new long[newCap];
            int[] newIds = new int[newCap];
            Array.Fill(newIds, -1);

            long[] oldKeys = _keys;
            int[] oldIds = _groupIds;
            for (int i = 0; i < oldIds.Length; i++)
            {
                int g = oldIds[i];
                if (g < 0)
                {
                    continue;
                }
                long k = oldKeys[i];
                ulong h = unchecked((ulong)k * 0x9E3779B97F4A7C15UL);
                int slot = (int)((h ^ (h >> 32)) & (uint)newMask);
                while (newIds[slot] >= 0)
                {
                    slot = (slot + 1) & newMask;
                }
                newKeys[slot] = k;
                newIds[slot] = g;
            }

            _keys = newKeys;
            _groupIds = newIds;
            _mask = newMask;
        }
    }

    /// <summary>
    /// Batched <see cref="BudgetLease"/> reserver avoiding 50k+ per-group atomic budget reservations while
    /// preserving exact tight-budget spill detection (Wave W225).
    /// </summary>
    private struct BatchedBudgetReserver
    {
        private readonly SqlExecutionBudget? _budget;
        private readonly List<BudgetLease>? _leases;
        private long _prepaidBytes;

        public BatchedBudgetReserver(SqlExecutionBudget? budget)
        {
            _budget = budget;
            _leases = budget is not null ? new List<BudgetLease>(16) : null;
            _prepaidBytes = 0;
        }

        public bool TryConsume(long bytes)
        {
            if (_budget is null)
            {
                return true;
            }
            if (_prepaidBytes >= bytes)
            {
                _prepaidBytes -= bytes;
                return true;
            }
            long needed = bytes - _prepaidBytes;
            long chunk = Math.Max(needed, Math.Min(bytes * BudgetLeaseBatchGroups, 64L * 1024L));
            long remaining = _budget.OrdinaryRemainingBytes;
            long request = remaining >= chunk ? chunk : needed;
            if (!_budget.TryReserve(BudgetAccount.OperatorState, request, out BudgetLease lease))
            {
                return false;
            }
            _leases!.Add(lease);
            _prepaidBytes += request - bytes;
            return true;
        }

        public void ReleaseAll()
        {
            if (_budget is null || _leases is null)
            {
                return;
            }
            for (int i = 0; i < _leases.Count; i++)
            {
                BudgetLease l = _leases[i];
                _budget.Release(ref l);
            }
            _leases.Clear();
            _prepaidBytes = 0;
        }
    }

    private readonly struct FastDirectAggSpec(byte kind, ColumnDescriptor? col)
    {
        // 0 = CountRows, 1 = Count(fixed), 2 = Sum(int->double), 3 = Sum(double->double), 4 = Sum(currency)
        public readonly byte Kind = kind;
        public readonly ColumnDescriptor? Column = col;
    }

    private static bool TryPrepareDirectBareSingleTableFastPath(
        BoundSelect plan,
        HashSet<ColumnDescriptor>? mixedBigIntSumColumns,
        out ColumnDescriptor? keyCol,
        out VarType keyVt,
        out FastDirectAggSpec[]? aggSpecs)
    {
        keyCol = null;
        keyVt = VarType.Empty;
        aggSpecs = null;
        if (plan.Keys.Count != 1
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.Tree is not null
            || plan.ComplexExpansionList.Count > 0
            || plan.KeyCoerceToText[0]
            || (plan.KeyConditionalPlans.Count > 0 && plan.KeyConditionalPlans[0] is not null)
            || plan.KeyMemoPrefix[0]
            || mixedBigIntSumColumns is not null
            || plan.Keys[0].BareField is not { Source: 0, Column: { CalculatedResultType: null } kc })
        {
            return false;
        }

        keyVt = kc.TypeCode switch
        {
            NativeTypes.Long => VarType.I4,
            NativeTypes.Integer => VarType.I2,
            NativeTypes.Byte => VarType.UI1,
            NativeTypes.Currency => VarType.Currency,
            NativeTypes.DateTime => VarType.Date,
            NativeTypes.Boolean => VarType.Bool,
            _ => VarType.Empty,
        };
        if (keyVt == VarType.Empty)
        {
            return false;
        }

        List<AggregateSpec> aggregates = plan.Aggregates;
        var specs = new FastDirectAggSpec[aggregates.Count];
        for (int a = 0; a < aggregates.Count; a++)
        {
            AggregateSpec agg = aggregates[a];
            if (agg.Kind == AggregateKind.CountRows)
            {
                specs[a] = new FastDirectAggSpec(0, null);
                continue;
            }
            if (agg.Argument?.BareField is not { Source: 0, Column: { CalculatedResultType: null } ac })
            {
                return false;
            }
            if (agg.Kind == AggregateKind.Count
                && ac.TypeCode is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer
                    or NativeTypes.Long or NativeTypes.BigInt or NativeTypes.Currency
                    or NativeTypes.Single or NativeTypes.Double or NativeTypes.DateTime)
            {
                specs[a] = new FastDirectAggSpec(1, ac);
                continue;
            }
            if (agg.Kind == AggregateKind.Sum)
            {
                if (ac.TypeCode is NativeTypes.Long or NativeTypes.Integer or NativeTypes.Byte
                    && agg.Result != VarType.Currency
                    && agg.Result != VarType.Decimal
                    && !agg.DecimalSumToDouble)
                {
                    specs[a] = new FastDirectAggSpec(2, ac);
                    continue;
                }
                if (ac.TypeCode == NativeTypes.Double
                    && agg.Result != VarType.Currency
                    && agg.Result != VarType.Decimal
                    && !agg.DecimalSumToDouble)
                {
                    specs[a] = new FastDirectAggSpec(3, ac);
                    continue;
                }
                if (ac.TypeCode == NativeTypes.Currency && agg.Result == VarType.Currency)
                {
                    specs[a] = new FastDirectAggSpec(4, ac);
                    continue;
                }
            }
            return false;
        }

        keyCol = kc;
        aggSpecs = specs;
        return true;
    }

    private static bool TryReadDirectKeyField(
        RowReader reader,
        ColumnDescriptor keyCol,
        VarType keyVt,
        out bool isNull,
        out long key,
        out NativeVariant variant,
        out bool deletedRow,
        out SqlFailure? failure)
    {
        isNull = false;
        key = 0;
        variant = default;
        deletedRow = false;
        failure = null;

        FieldResult fr = reader.Read(keyCol);
        if (fr.Failure is { } failKind)
        {
            if (failKind == CursorFailure.DeletedRecord)
            {
                deletedRow = true;
                failure = SqlFailure.Ace(SqlPhase.Open, 3167, "Record is deleted.");
                return false;
            }
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", fr.Detail ?? "storage failure");
            return false;
        }
        NativeValue nv = fr.Value;
        if (nv.Kind == NativeKind.Failed)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nv.Failure ?? "storage failure");
            return false;
        }
        if (nv.Kind == NativeKind.Null)
        {
            isNull = true;
            variant = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        switch (keyVt)
        {
            case VarType.I4:
                {
                    int i4 = (int)nv.Integer;
                    key = i4;
                    variant = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i4 };
                    return true;
                }
            case VarType.I2:
                {
                    short i2 = (short)nv.Integer;
                    key = i2;
                    variant = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = i2 };
                    return true;
                }
            case VarType.UI1:
                {
                    byte u1 = (byte)nv.Integer;
                    key = u1;
                    variant = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = u1 };
                    return true;
                }
            case VarType.Currency:
                {
                    long cy = nv.Integer;
                    key = cy;
                    variant = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = cy };
                    return true;
                }
            case VarType.Bool:
                {
                    long b = nv.Boolean ? -1L : 0L;
                    key = b;
                    variant = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = b };
                    return true;
                }
            case VarType.Date:
                {
                    // Preserve exact IEEE-754 bits (including -0.0 distinct from +0.0 and NaN) so grouping and
                    // DoubleBitsToSortableInt64 ordering match RelationalOrder.Compare bit-for-bit (BUG-CRB-015).
                    long bits = (long)nv.Bits;
                    key = bits;
                    variant = new NativeVariant { Vt = (ushort)VarType.Date, Int64 = bits };
                    return true;
                }
            default:
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.AggregateArgumentType", "unsupported fast key type");
                return false;
        }
    }

    private static bool TryStepDirectAggregates(
        RowReader reader,
        FastDirectAggSpec[] aggSpecs,
        Span<AggregateState> groupStates,
        out bool deletedRow,
        out SqlFailure? failure)
    {
        deletedRow = false;
        failure = null;
        for (int a = 0; a < aggSpecs.Length; a++)
        {
            FastDirectAggSpec spec = aggSpecs[a];
            ref AggregateState st = ref groupStates[a];
            if (spec.Kind == 0)
            {
                st.Count++;
                continue;
            }
            FieldResult fr = reader.Read(spec.Column!);
            if (fr.Failure is { } failKind)
            {
                if (failKind == CursorFailure.DeletedRecord)
                {
                    deletedRow = true;
                    failure = SqlFailure.Ace(SqlPhase.Open, 3167, "Record is deleted.");
                    return false;
                }
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", fr.Detail ?? "storage failure");
                return false;
            }
            NativeValue nv = fr.Value;
            if (nv.Kind == NativeKind.Failed)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nv.Failure ?? "storage failure");
                return false;
            }
            if (nv.Kind == NativeKind.Null)
            {
                continue;
            }
            switch (spec.Kind)
            {
                case 1:
                    st.Count++;
                    break;
                case 2:
                    {
                        st.Seen = true;
                        st.Count++;
                        st.Sum += (double)nv.Integer;
                        if (double.IsInfinity(st.Sum))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                        break;
                    }
                case 3:
                    {
                        st.Seen = true;
                        st.Count++;
                        st.Sum += BitConverter.Int64BitsToDouble((long)nv.Bits);
                        if (double.IsInfinity(st.Sum))
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                        break;
                    }
                case 4:
                    {
                        st.Seen = true;
                        st.Count++;
                        try
                        {
                            st.Money = checked(st.Money + nv.Integer);
                        }
                        catch (OverflowException)
                        {
                            failure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                            return false;
                        }
                        break;
                    }
            }
        }
        return true;
    }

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
        bool trackBudget = keys > 0 && context.ExecutionOptions?.Budget is not null;
        var budgetReserver = new BatchedBudgetReserver(trackBudget ? context.Budget : null);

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
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildGroupKeySpecs(_bound);
        bool useScalarLongHash = ScalarLongGroupHashTable.CanAttemptForPlan(_bound, keySpecs);
        var scalarLongHash = useScalarLongHash ? new ScalarLongGroupHashTable(64) : default;
        bool useGroupComposite = !useScalarLongHash && keys > 0 && groupCollation is not null;
        var groupCommons = new VarType[keys];
        var groupGuid = new bool[keys];
        var groupBareType = new byte?[keys];
        var groupExtent = new TextKeyExtent[keys];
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

        ColumnDescriptor? directKeyCol = null;
        VarType directKeyVt = VarType.Empty;
        FastDirectAggSpec[]? directAggSpecs = null;
        bool useDirectBare = useScalarLongHash
            && _coveringCursor is null
            && _activeReader is not null
            && !_childCarriesComplexSlots
            && !_childMaterializesValues
            && TryPrepareDirectBareSingleTableFastPath(_bound, mixedBigIntSumColumns, out directKeyCol, out directKeyVt, out directAggSpecs);
        if (useDirectBare)
        {
            scalarLongHash.SetExpectedVarType(directKeyVt);
        }

        bool allowGroupByAllLengths = Family2ExecutionHelpers.IsGeneralCollation(_bound.Context.DatabaseOrder)
            && context.CursorKind == ResultKind.Snapshot
            && !context.IsSubquery
            && _bound.Tree is null
            && _bound.Sources.Count == 1
            && _bound.Sources[0].Subquery is null
            && _bound.ComplexExpansionList.Count == 0;

        ExpressionEvaluator[]? keyEvaluators = useDirectBare ? null : CreateKeyEvaluators(_bound);
        SelectProjectionCoercer.ConditionalEvaluators?[]? keyCondEvaluators = useDirectBare ? null : CreateKeyConditionalEvaluators(_bound);
        ExpressionEvaluator?[]? aggArgEvaluators = useDirectBare ? null : CreateAggArgEvaluators(_bound);
        SelectProjectionCoercer.ConditionalEvaluators?[]? aggCondEvaluators = useDirectBare ? null : CreateAggConditionalEvaluators(_bound);
        using ExpressionEvaluator? havingEval = _bound.Having?.CreateEvaluator();
        try
        {
            long directGroupBytes = ResidentGroupOverheadBytes + 16L + (aggregates.Count * 64L);
            AggregateState[]? directStagedStates = useDirectBare && context.SkipDeletedRows && aggregates.Count > 0
                ? new AggregateState[aggregates.Count]
                : null;
            while (true)
            {
                if ((InputRowCount & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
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
                if (useDirectBare && row.PrimaryRowId != default)
                {
                    _activeReader!.Position(row.PrimaryRowId);
                    if (!TryReadDirectKeyField(_activeReader, directKeyCol!, directKeyVt, out bool isNullKey, out long scalarKey, out NativeVariant keyVar, out bool deletedKey, out failure))
                    {
                        if (deletedKey && context.SkipDeletedRows)
                        {
                            failure = null;
                            continue;
                        }
                        return false;
                    }
                    int gDirect = scalarLongHash.FindGroup(isNullKey, scalarKey);
                    if (gDirect < 0)
                    {
                        if (directStagedStates is not null)
                        {
                            Array.Clear(directStagedStates);
                            if (!TryStepDirectAggregates(_activeReader, directAggSpecs!, directStagedStates, out bool deletedAggNew, out failure))
                            {
                                if (deletedAggNew)
                                {
                                    failure = null;
                                    continue;
                                }
                                return false;
                            }
                        }
                        if (!budgetReserver.TryConsume(directGroupBytes))
                        {
                            if (context.TempStore is null)
                            {
                                failure = SqlFailure.ResourceExceeded(
                                    SqlPhase.Open,
                                    "Resource.AggregateBudgetExceeded",
                                    $"HashAggregateOp exceeded resident budget ({context.Budget.OrdinaryLimitBytes} bytes) without an ISqlTempStore");
                                return false;
                            }
                            budgetReserver.ReleaseAll();
                            probe[0] = keyVar;
                            bool spilledDirectOk = ExecuteStandaloneSpilled(
                                context,
                                preloadedSlots: slots,
                                preloadedStates: states,
                                preloadedGroupCount: groupIds.Count,
                                pendingKey: probe,
                                hasPendingRow: true,
                                pendingRow: row,
                                preloadedUnprobedMixedBigInt: unprobedMixedBigInt,
                                out failure);
                            Family2ExecutionHelpers.ClearProbe(probe, 1);
                            return spilledDirectOk;
                        }
                        gDirect = NewGroup();
                        slots[gDirect * slotWidth] = keyVar;
                        if (directStagedStates is not null)
                        {
                            directStagedStates.CopyTo(CollectionsMarshal.AsSpan(states).Slice(gDirect * aggregates.Count, aggregates.Count));
                        }
                        scalarLongHash.AddGroup(isNullKey, scalarKey, gDirect);
                        groupIds.Add(gDirect);
                        if (directStagedStates is not null)
                        {
                            continue;
                        }
                    }
                    if (!TryStepDirectAggregates(_activeReader, directAggSpecs!, CollectionsMarshal.AsSpan(states).Slice(gDirect * aggregates.Count, aggregates.Count), out bool deletedAgg, out failure))
                    {
                        if (deletedAgg && context.SkipDeletedRows)
                        {
                            failure = null;
                            continue;
                        }
                        return false;
                    }
                    continue;
                }

                BindStandaloneRow(row);

                if (!EvaluateGroupKeys(_bound, _evalRow!, keys, keyEvaluators!, keyCondEvaluators, probe, allowGroupByAllLengths, allowDerivedBaseMemo: false, isDerivedOrSubquery: context.IsSubquery, mapFail, out failure))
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
                    bool scalarIsNull = false;
                    long scalarKey = 0;
                    int probeKeyLen = 0;
                    if (useScalarLongHash && !scalarLongHash.TryExtractKey(in probe[0], out scalarIsNull, out scalarKey))
                    {
                        useScalarLongHash = false;
                        if (groupIds.Count > 0)
                        {
                            relationalHash.BuildFromExistingGroups(groupIds.Count, slots, slotWidth, keys, relationalComparer, hashSeed);
                            relationalHashInitialized = true;
                        }
                    }

                    if (!useScalarLongHash
                        && useGroupComposite
                        && !AggregateEvaluator.TryEncodeGroupCompositeKey(probe, keys, groupCollation, groupCommons, groupGuid, groupBareType, groupExtent, ref compositeKeys, out probeKeyLen))
                    {
                        useGroupComposite = false;
                        if (groupIds.Count > 0)
                        {
                            relationalHash.BuildFromExistingGroups(groupIds.Count, slots, slotWidth, keys, relationalComparer, hashSeed);
                            relationalHashInitialized = true;
                        }
                    }

                    ReadOnlySpan<byte> probeKeySpan = !useScalarLongHash && useGroupComposite ? compositeKeys.ProbeSpan(probeKeyLen) : default;
                    ulong relHashVal = 0;
                    bool hasRelHash = false;
                    if (useScalarLongHash)
                    {
                        group = scalarLongHash.FindGroup(scalarIsNull, scalarKey);
                    }
                    else if (useGroupComposite)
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
                            + (useScalarLongHash ? 16L : TempRecordCodec.EstimateOwnedBytes(probe.AsSpan(0, keys)))
                            + (aggregates.Count * 64L);
                        if (!budgetReserver.TryConsume(groupBytes))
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
                            budgetReserver.ReleaseAll();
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
                        if (useScalarLongHash)
                        {
                            scalarLongHash.AddGroup(scalarIsNull, scalarKey, group);
                        }
                        else if (useGroupComposite)
                        {
                            compositeKeys.AddKey(probeKeySpan);
                        }
                        else
                        {
                            relationalHash.AddGroup(group, relHashVal, hasRelHash);
                            relationalHashInitialized = true;
                        }
                        groupIds.Add(group);
                    }
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                }

                for (int a = 0; a < aggregates.Count; a++)
                {
                    if (!AggregateEvaluator.Step(_bound, _evalRow!, aggregates[a], aggArgEvaluators![a], ref CollectionsMarshal.AsSpan(states)[(group * aggregates.Count) + a], mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure, aggCondEvaluators?[a]))
                    {
                        ReleasePhysicalRowValues(ref row);
                        return false;
                    }
                }

                ReleasePhysicalRowValues(ref row);
            }

            if (keys > 0 && groupIds.Count > 1)
            {
                if (useScalarLongHash)
                {
                    scalarLongHash.WriteSortedGroupIds(groupIds);
                }
                else if (useGroupComposite)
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
                if (havingEval is not null)
                {
                    _evalRow!.BindReader(null);
                    _evalRow.BindTuple(groupRow, null);
                    RowTest t = havingEval.Test(_evalRow);
                    if (t == RowTest.Failed)
                    {
                        Family2ExecutionHelpers.ClearProbe(groupRow, slotWidth);
                        ClearOutputRows(output);
                        failure = mapFail(havingEval.LastFailure!);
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
            SelectProjectionCoercer.DisposeEvaluators(keyEvaluators);
            DisposeConditionalEvaluators(keyCondEvaluators);
            SelectProjectionCoercer.DisposeEvaluators(aggArgEvaluators);
            DisposeConditionalEvaluators(aggCondEvaluators);
            budgetReserver.ReleaseAll();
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

        ExpressionEvaluator[] keyEvaluators = CreateKeyEvaluators(_bound);
        SelectProjectionCoercer.ConditionalEvaluators?[]? keyCondEvaluators = CreateKeyConditionalEvaluators(_bound);
        ExpressionEvaluator?[] aggArgEvaluators = CreateAggArgEvaluators(_bound);
        SelectProjectionCoercer.ConditionalEvaluators?[]? aggCondEvaluators = CreateAggConditionalEvaluators(_bound);
        using ExpressionEvaluator? havingEval = _bound.Having?.CreateEvaluator();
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
                    if (!AggregateEvaluator.Step(_bound, _evalRow!, aggregates[a], aggArgEvaluators[a], ref st, mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure, aggCondEvaluators?[a]))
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
                if (!EvaluateGroupKeys(_bound, _evalRow!, keys, keyEvaluators, keyCondEvaluators, probe, allowGroupByAllLengths, allowDerivedBaseMemo: false, isDerivedOrSubquery: context.IsSubquery, mapFail, out failure))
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
                    if (!AggregateEvaluator.Step(_bound, _evalRow!, aggregates[a], aggArgEvaluators[a], ref st, mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure, aggCondEvaluators?[a]))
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
                        if (havingEval is not null)
                        {
                            _evalRow!.BindReader(null);
                            _evalRow.BindTuple(rowVals, null);
                            RowTest t = havingEval.Test(_evalRow);
                            if (t == RowTest.Failed)
                            {
                                Family2ExecutionHelpers.ClearProbe(rowVals, slotWidth);
                                return mapFail(havingEval.LastFailure!);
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
            SelectProjectionCoercer.DisposeEvaluators(keyEvaluators);
            DisposeConditionalEvaluators(keyCondEvaluators);
            SelectProjectionCoercer.DisposeEvaluators(aggArgEvaluators);
            DisposeConditionalEvaluators(aggCondEvaluators);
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
    /// Fast streaming single-table base-scan <c>GROUP BY</c> cutover for direct bare fixed-width keys and simple
    /// aggregates (<c>COUNT(*)</c>, <c>COUNT(col)</c>, <c>SUM(col)</c>) with zero upfront <c>List&lt;ResultRow&gt;</c>
    /// materialization and on-demand tight-budget spill fallback (Wave W225).
    /// </summary>
    internal static bool TryExecuteSingleTableScanForCursor(
        IFamily2ExecutionHost host,
        bool skipDeletedRows,
        out List<ResultRow>? rows,
        out SqlFailure? failure)
    {
        rows = null;
        failure = null;
        BoundSelect plan = host.Plan;
        int keys = plan.Keys.Count;
        if (keys != 1
            || plan.Where is not null
            || plan.HavingPreFilter is not null
            || plan.Tree is not null
            || plan.IsUnion
            || plan.IsCrosstab
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.ComplexExpansionList.Count > 0
            || plan.Subqueries.Count > 0
            || host.Derived
            || host.Readers.Length == 0
            || host.Readers[0] is not { } reader)
        {
            return false;
        }

        if (host.ExecutionOptions is { OnDemandSpillOnly: false } opts
            && (opts.Budget is not null || opts.TempStore is not null))
        {
            return false;
        }

        List<AggregateSpec> aggregates = plan.Aggregates;
        HashSet<ColumnDescriptor>? mixedBigIntSumColumns = AggregateEvaluator.FindMixedBigIntSumColumns(aggregates);
        if (!TryPrepareDirectBareSingleTableFastPath(plan, mixedBigIntSumColumns, out ColumnDescriptor? keyCol, out VarType keyVt, out FastDirectAggSpec[]? aggSpecs))
        {
            return false;
        }

        int slotWidth = 1 + aggregates.Count;
        host.SlotWidth = slotWidth;
        List<NativeVariant> slots = host.Slots;
        var states = new List<AggregateState>();
        using var statesScope = new AggregateListScope(states);
        var sorted = new List<int>();
        var scalarLongHash = new ScalarLongGroupHashTable(64);
        scalarLongHash.SetExpectedVarType(keyVt);

        bool trackBudget = host.ExecutionOptions is { OnDemandSpillOnly: true, Budget: not null };
        var budgetReserver = new BatchedBudgetReserver(trackBudget ? host.GetSpillBudget() : null);
        long groupBytes = ResidentGroupOverheadBytes + 16L + (aggregates.Count * 64L);
        AggregateState[]? stagedStates = skipDeletedRows && aggregates.Count > 0
            ? new AggregateState[aggregates.Count]
            : null;
        long scannedRows = 0;

        try
        {
            for (RowId? root = reader.Scan.Next(null); root is { } rid; root = reader.Scan.Next(rid))
            {
                if ((scannedRows++ & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return true;
                }

                reader.Position(rid);
                if (!TryReadDirectKeyField(reader, keyCol!, keyVt, out bool isNullKey, out long scalarKey, out NativeVariant keyVar, out bool deletedKey, out failure))
                {
                    if (deletedKey && skipDeletedRows)
                    {
                        failure = null;
                        continue;
                    }
                    return true;
                }

                int g = scalarLongHash.FindGroup(isNullKey, scalarKey);
                if (g < 0)
                {
                    if (stagedStates is not null)
                    {
                        Array.Clear(stagedStates);
                        if (!TryStepDirectAggregates(reader, aggSpecs!, stagedStates, out bool deletedAggNew, out failure))
                        {
                            if (deletedAggNew)
                            {
                                failure = null;
                                continue;
                            }
                            return true;
                        }
                    }
                    if (!budgetReserver.TryConsume(groupBytes))
                    {
                        if (host.ExecutionOptions?.TempStore is null)
                        {
                            failure = SqlFailure.ResourceExceeded(
                                SqlPhase.Open,
                                "Resource.AggregateBudgetExceeded",
                                $"HashAggregateOp exceeded resident budget ({host.GetSpillBudget().OrdinaryLimitBytes} bytes) without an ISqlTempStore");
                            return true;
                        }

                        // Spill preloaded resident groups + remaining scan rows (starting at rid) via SpillableAggregateStore!
                        budgetReserver.ReleaseAll();
                        var preloadedSlots = new List<NativeVariant>(slots);
                        slots.Clear();
                        var remaining = new List<ResultRow> { new(rid, -1, 0) };
                        for (RowId? rem = reader.Scan.Next(rid); rem is { } remId; rem = reader.Scan.Next(remId))
                        {
                            remaining.Add(new ResultRow(remId, -1, remaining.Count));
                        }
                        if (reader.Scan.LastFailure is { } remScanFail)
                        {
                            Family2ExecutionHelpers.ClearSlots(preloadedSlots);
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", remScanFail.Predicate);
                            return true;
                        }
                        try
                        {
                            rows = ExecuteSpilledForCursor(
                                host,
                                remaining,
                                keys,
                                aggregates,
                                mixedBigIntSumColumns,
                                out failure,
                                preloadedSlots: preloadedSlots,
                                preloadedStates: states,
                                preloadedGroupCount: sorted.Count,
                                skipDeletedRows: skipDeletedRows);
                            return true;
                        }
                        finally
                        {
                            Family2ExecutionHelpers.ClearSlots(preloadedSlots);
                        }
                    }

                    g = slots.Count / slotWidth;
                    slots.Add(keyVar);
                    for (int i = 1; i < slotWidth; i++)
                    {
                        slots.Add(default);
                    }
                    for (int a = 0; a < aggregates.Count; a++)
                    {
                        states.Add(stagedStates is not null ? stagedStates[a] : default);
                    }
                    scalarLongHash.AddGroup(isNullKey, scalarKey, g);
                    sorted.Add(g);
                    if (stagedStates is not null)
                    {
                        continue;
                    }
                }

                if (!TryStepDirectAggregates(reader, aggSpecs!, CollectionsMarshal.AsSpan(states).Slice(g * aggregates.Count, aggregates.Count), out bool deletedAgg, out failure))
                {
                    if (deletedAgg && skipDeletedRows)
                    {
                        failure = null;
                        continue;
                    }
                    return true;
                }
            }

            if (reader.Scan.LastFailure is { } scanFail)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", scanFail.Predicate);
                return true;
            }

            if (sorted.Count > 1)
            {
                scalarLongHash.WriteSortedGroupIds(sorted);
            }
        }
        finally
        {
            budgetReserver.ReleaseAll();
        }

        int groupCount = slots.Count / slotWidth;
        Span<AggregateState> stateSpan = CollectionsMarshal.AsSpan(states);
        for (int g = 0; g < groupCount; g++)
        {
            for (int a = 0; a < aggregates.Count; a++)
            {
                slots[(g * slotWidth) + 1 + a] = AggregateEvaluator.Finish(plan, aggregates[a], ref stateSpan[(g * aggregates.Count) + a], out failure);
                if (failure is not null)
                {
                    return true;
                }
            }
        }

        var result = new List<ResultRow>(sorted.Count);
        using ExpressionEvaluator? havingEval = plan.Having?.CreateEvaluator();
        foreach (int g in sorted)
        {
            if (havingEval is not null)
            {
                host.CurrentGroup = g;
                RowTest t = havingEval.Test(host);
                if (t == RowTest.Failed)
                {
                    failure = host.At(havingEval.LastFailure!);
                    return true;
                }
                if (t == RowTest.NoMatch)
                {
                    continue;
                }
            }
            result.Add(new ResultRow(default, g, result.Count));
        }

        rows = result;
        return true;
    }

    /// <summary>
    /// Live cursor cutover entry point replacing <c>SelectCursor.Preparer.Groups</c> and <c>SpilledGroups</c>
    /// (Master Plan §5.4, Wave R6). Uses <see cref="ScalarLongGroupHashTable"/>, <see cref="GroupCompositeKeyStore"/>,
    /// and <see cref="GroupRelationalHashStore"/> with batched on-demand budget checks and <see cref="SpillableAggregateStore"/>.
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
        bool forceSpill = keys > 0
            && host.ExecutionOptions is { OnDemandSpillOnly: false } forceOpts
            && (forceOpts.Budget is not null || forceOpts.TempStore is not null);
        if (forceSpill)
        {
            return ExecuteSpilledForCursor(host, roots, keys, aggregates, mixedBigIntSumColumns, out failure);
        }

        List<NativeVariant> slots = host.Slots;
        var states = new List<AggregateState>();
        using var statesScope = new AggregateListScope(states);
        var sorted = new List<int>();
        bool trackBudget = keys > 0 && host.ExecutionOptions is { OnDemandSpillOnly: true, Budget: not null };
        var budgetReserver = new BatchedBudgetReserver(trackBudget ? host.GetSpillBudget() : null);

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
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildGroupKeySpecs(plan);
        bool useScalarLongHash = ScalarLongGroupHashTable.CanAttemptForPlan(plan, keySpecs);
        var scalarLongHash = useScalarLongHash ? new ScalarLongGroupHashTable(64) : default;
        bool useGroupComposite = !useScalarLongHash && keys > 0 && groupCollation is not null;
        var groupCommons = new VarType[keys];
        var groupGuid = new bool[keys];
        var groupBareType = new byte?[keys];
        var groupExtent = new TextKeyExtent[keys];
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

        ColumnDescriptor? directKeyCol = null;
        VarType directKeyVt = VarType.Empty;
        FastDirectAggSpec[]? directAggSpecs = null;
        bool useDirectBare = useScalarLongHash
            && host.Readers.Length == 1
            && host.Readers[0] is not null
            && TryPrepareDirectBareSingleTableFastPath(plan, mixedBigIntSumColumns, out directKeyCol, out directKeyVt, out directAggSpecs);
        if (useDirectBare)
        {
            scalarLongHash.SetExpectedVarType(directKeyVt);
        }

        ExpressionEvaluator[]? keyEvaluators = useDirectBare ? null : CreateKeyEvaluators(plan);
        SelectProjectionCoercer.ConditionalEvaluators?[]? keyCondEvaluators = useDirectBare ? null : CreateKeyConditionalEvaluators(plan);
        ExpressionEvaluator?[]? aggArgEvaluators = useDirectBare ? null : CreateAggArgEvaluators(plan);
        SelectProjectionCoercer.ConditionalEvaluators?[]? aggCondEvaluators = useDirectBare ? null : CreateAggConditionalEvaluators(plan);
        try
        {
            long directGroupBytes = ResidentGroupOverheadBytes + 16L + (aggregates.Count * 64L);
            RowReader? directReader = useDirectBare ? host.Readers[0] : null;
            for (int rowIdx = 0; rowIdx < roots.Count; rowIdx++)
            {
                if ((rowIdx & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return null;
                }
                ResultRow root = roots[rowIdx];

                if (useDirectBare && root.Tuple < 0 && root.Group < 0)
                {
                    directReader!.Position(root.Root);
                    if (!TryReadDirectKeyField(directReader, directKeyCol!, directKeyVt, out bool isNullKey, out long scalarKey, out NativeVariant keyVar, out _, out failure))
                    {
                        return null;
                    }
                    int gDirect = scalarLongHash.FindGroup(isNullKey, scalarKey);
                    if (gDirect < 0)
                    {
                        if (!budgetReserver.TryConsume(directGroupBytes))
                        {
                            if (host.ExecutionOptions?.TempStore is null)
                            {
                                failure = SqlFailure.ResourceExceeded(
                                    SqlPhase.Open,
                                    "Resource.AggregateBudgetExceeded",
                                    $"HashAggregateOp exceeded resident budget ({host.GetSpillBudget().OrdinaryLimitBytes} bytes) without an ISqlTempStore");
                                return null;
                            }
                            budgetReserver.ReleaseAll();
                            var preloadedSlots = new List<NativeVariant>(slots);
                            slots.Clear();
                            try
                            {
                                return ExecuteSpilledForCursor(
                                    host,
                                    roots,
                                    keys,
                                    aggregates,
                                    mixedBigIntSumColumns,
                                    out failure,
                                    startIndex: rowIdx,
                                    preloadedSlots: preloadedSlots,
                                    preloadedStates: states,
                                    preloadedGroupCount: sorted.Count,
                                    preloadedUnprobedMixedBigInt: unprobedMixedBigInt);
                            }
                            finally
                            {
                                Family2ExecutionHelpers.ClearSlots(preloadedSlots);
                            }
                        }
                        gDirect = NewGroup();
                        slots[gDirect * slotWidth] = keyVar;
                        scalarLongHash.AddGroup(isNullKey, scalarKey, gDirect);
                        sorted.Add(gDirect);
                    }
                    if (!TryStepDirectAggregates(directReader, directAggSpecs!, CollectionsMarshal.AsSpan(states).Slice(gDirect * aggregates.Count, aggregates.Count), out _, out failure))
                    {
                        return null;
                    }
                    continue;
                }

                host.Stand(root);
                if (!EvaluateGroupKeys(plan, host, keys, keyEvaluators!, keyCondEvaluators, probe, allowGroupByAllLengths, allowDerivedBaseMemoGroupBy, isDerivedOrSubquery, mapFail, out failure))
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
                    bool scalarIsNull = false;
                    long scalarKey = 0;
                    int probeKeyLen = 0;
                    if (useScalarLongHash && !scalarLongHash.TryExtractKey(in probe[0], out scalarIsNull, out scalarKey))
                    {
                        useScalarLongHash = false;
                        if (sorted.Count > 0)
                        {
                            groupRelationalHash.BuildFromExistingGroups(sorted.Count, slots, slotWidth, keys, relationalComparer, hashSeed);
                            relationalHashInitialized = true;
                        }
                    }

                    if (!useScalarLongHash
                        && useGroupComposite
                        && !AggregateEvaluator.TryEncodeGroupCompositeKey(probe, keys, groupCollation, groupCommons, groupGuid, groupBareType, groupExtent, ref groupCompositeKeys, out probeKeyLen))
                    {
                        useGroupComposite = false;
                        if (sorted.Count > 0)
                        {
                            groupRelationalHash.BuildFromExistingGroups(sorted.Count, slots, slotWidth, keys, relationalComparer, hashSeed);
                            relationalHashInitialized = true;
                        }
                    }

                    ReadOnlySpan<byte> probeKeySpan = !useScalarLongHash && useGroupComposite ? groupCompositeKeys.ProbeSpan(probeKeyLen) : default;
                    ulong relHashVal = 0;
                    bool hasRelHash = false;
                    if (useScalarLongHash)
                    {
                        group = scalarLongHash.FindGroup(scalarIsNull, scalarKey);
                    }
                    else if (useGroupComposite)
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
                        long groupBytes = ResidentGroupOverheadBytes
                            + (useScalarLongHash ? 16L : TempRecordCodec.EstimateOwnedBytes(probe.AsSpan(0, keys)))
                            + (aggregates.Count * 64L);
                        if (!budgetReserver.TryConsume(groupBytes))
                        {
                            Family2ExecutionHelpers.ClearProbe(probe, keys);
                            if (host.ExecutionOptions?.TempStore is null)
                            {
                                failure = SqlFailure.ResourceExceeded(
                                    SqlPhase.Open,
                                    "Resource.AggregateBudgetExceeded",
                                    $"HashAggregateOp exceeded resident budget ({host.GetSpillBudget().OrdinaryLimitBytes} bytes) without an ISqlTempStore");
                                return null;
                            }
                            budgetReserver.ReleaseAll();
                            var preloadedSlots = new List<NativeVariant>(slots);
                            slots.Clear();
                            try
                            {
                                return ExecuteSpilledForCursor(
                                    host,
                                    roots,
                                    keys,
                                    aggregates,
                                    mixedBigIntSumColumns,
                                    out failure,
                                    startIndex: rowIdx,
                                    preloadedSlots: preloadedSlots,
                                    preloadedStates: states,
                                    preloadedGroupCount: sorted.Count,
                                    preloadedUnprobedMixedBigInt: unprobedMixedBigInt);
                            }
                            finally
                            {
                                Family2ExecutionHelpers.ClearSlots(preloadedSlots);
                            }
                        }

                        group = NewGroup();
                        for (int k = 0; k < keys; k++)
                        {
                            slots[(group * slotWidth) + k] = probe[k];
                            probe[k] = default;
                        }
                        if (useScalarLongHash)
                        {
                            scalarLongHash.AddGroup(scalarIsNull, scalarKey, group);
                        }
                        else if (useGroupComposite)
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
                    if (!AggregateEvaluator.Step(plan, host, aggregates[a], aggArgEvaluators![a], ref CollectionsMarshal.AsSpan(states)[(group * aggregates.Count) + a], mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure, aggCondEvaluators?[a]))
                    {
                        return null;
                    }
                }
            }

            if (keys > 0 && sorted.Count > 1)
            {
                if (useScalarLongHash)
                {
                    scalarLongHash.WriteSortedGroupIds(sorted);
                }
                else if (useGroupComposite)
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
            SelectProjectionCoercer.DisposeEvaluators(keyEvaluators);
            DisposeConditionalEvaluators(keyCondEvaluators);
            SelectProjectionCoercer.DisposeEvaluators(aggArgEvaluators);
            DisposeConditionalEvaluators(aggCondEvaluators);
            budgetReserver.ReleaseAll();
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
        using ExpressionEvaluator? havingEval = plan.Having?.CreateEvaluator();
        foreach (int g in sorted)
        {
            if (havingEval is not null)
            {
                host.CurrentGroup = g;
                RowTest t = havingEval.Test(host);
                if (t == RowTest.Failed)
                {
                    failure = host.At(havingEval.LastFailure!);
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
        out SqlFailure? failure,
        int startIndex = 0,
        List<NativeVariant>? preloadedSlots = null,
        List<AggregateState>? preloadedStates = null,
        int preloadedGroupCount = 0,
        SqlFailure? preloadedUnprobedMixedBigInt = null,
        bool skipDeletedRows = false)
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
        SqlFailure? unprobedMixedBigInt = preloadedUnprobedMixedBigInt;
        int preFallbackSpilledRuns = 0;
        int preFallbackEvictions = 0;
        int preFallbackReloads = 0;
        long preFallbackSpillWriteBytes = 0;
        Func<ExpressionFailure, SqlFailure> mapFail = host.At;
        bool isDerivedOrSubquery = host.IsDerivedTable || host.IsSubquery;
        List<NativeVariant> slots = host.Slots;

        ExpressionEvaluator[] keyEvaluators = CreateKeyEvaluators(plan);
        SelectProjectionCoercer.ConditionalEvaluators?[]? keyCondEvaluators = CreateKeyConditionalEvaluators(plan);
        ExpressionEvaluator?[] aggArgEvaluators = CreateAggArgEvaluators(plan);
        SelectProjectionCoercer.ConditionalEvaluators?[]? aggCondEvaluators = CreateAggConditionalEvaluators(plan);
        using ExpressionEvaluator? havingEval = plan.Having?.CreateEvaluator();
        try
        {
            bool CheckCursorCompositeFallback(ReadOnlySpan<NativeVariant> keyRow, out SqlFailure? fbFail)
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
                        out fbFail))
                {
                    relationalStore.Dispose();
                    return false;
                }
                preFallbackSpillWriteBytes += store.TotalSpillWriteBytes;
                store.Dispose();
                store = relationalStore;
                comparer = relationalComparer;
                return true;
            }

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
                    if (!CheckCursorCompositeFallback(ownedKeys, out failure))
                    {
                        Family2ExecutionHelpers.ClearProbe(ownedKeys, keys);
                        return null;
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
                        return null;
                    }
                }
            }

            for (int rIdx = startIndex; rIdx < roots.Count; rIdx++)
            {
                ResultRow root = roots[rIdx];
                host.Stand(root);
                if (!EvaluateGroupKeys(plan, host, keys, keyEvaluators, keyCondEvaluators, probe, allowGroupByAllLengths, allowDerivedBaseMemoGroupBy, isDerivedOrSubquery, mapFail, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    if (skipDeletedRows && failure is { IsNotModelled: false, Number: 3167 })
                    {
                        failure = null;
                        continue;
                    }
                    return null;
                }

                if (!CheckCursorCompositeFallback(probe, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(probe, keys);
                    return null;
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
                    if (!AggregateEvaluator.Step(plan, host, aggregates[a], aggArgEvaluators[a], ref st, mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure, aggCondEvaluators?[a]))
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
                        if (havingEval is not null)
                        {
                            host.CurrentGroup = g;
                            RowTest t = havingEval.Test(host);
                            if (t == RowTest.Failed)
                            {
                                return host.At(havingEval.LastFailure!);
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
            SelectProjectionCoercer.DisposeEvaluators(keyEvaluators);
            DisposeConditionalEvaluators(keyCondEvaluators);
            SelectProjectionCoercer.DisposeEvaluators(aggArgEvaluators);
            DisposeConditionalEvaluators(aggCondEvaluators);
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
        ExpressionEvaluator?[] aggArgEvaluators = CreateAggArgEvaluators(plan);
        SelectProjectionCoercer.ConditionalEvaluators?[]? aggCondEvaluators = CreateAggConditionalEvaluators(plan);
        using ExpressionEvaluator? havingEval = plan.Having?.CreateEvaluator();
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
                        if (!AggregateEvaluator.Step(plan, host, aggregates[a], aggArgEvaluators[a], ref states[a], mixedBigIntSumColumns, ref unprobedMixedBigInt, mapFail, out failure, aggCondEvaluators?[a]))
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
            if (havingEval is not null)
            {
                host.CurrentGroup = 0;
                RowTest t = havingEval.Test(host);
                if (t == RowTest.Failed)
                {
                    failure = host.At(havingEval.LastFailure!);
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
            SelectProjectionCoercer.DisposeEvaluators(aggArgEvaluators);
            DisposeConditionalEvaluators(aggCondEvaluators);
            for (int a = 0; a < states.Length; a++)
            {
                SelectValues.Clear(ref states[a].Value);
            }
        }
    }

    internal static ExpressionEvaluator[] CreateKeyEvaluators(BoundSelect plan)
    {
        var arr = new ExpressionEvaluator[plan.Keys.Count];
        try
        {
            for (int i = 0; i < arr.Length; i++)
            {
                arr[i] = plan.Keys[i].CreateEvaluator();
            }
            return arr;
        }
        catch
        {
            SelectProjectionCoercer.DisposeEvaluators(arr);
            throw;
        }
    }

    internal static ExpressionEvaluator?[] CreateAggArgEvaluators(BoundSelect plan)
    {
        var arr = new ExpressionEvaluator?[plan.Aggregates.Count];
        try
        {
            for (int i = 0; i < arr.Length; i++)
            {
                arr[i] = plan.Aggregates[i].Argument?.CreateEvaluator();
            }
            return arr;
        }
        catch
        {
            SelectProjectionCoercer.DisposeEvaluators(arr);
            throw;
        }
    }

    internal static SelectProjectionCoercer.ConditionalEvaluators?[]? CreateKeyConditionalEvaluators(BoundSelect plan)
    {
        bool any = false;
        for (int i = 0; i < plan.KeyConditionalPlans.Count; i++)
        {
            if (plan.KeyConditionalPlans[i] is not null)
            {
                any = true;
                break;
            }
        }
        if (!any)
        {
            return null;
        }
        var arr = new SelectProjectionCoercer.ConditionalEvaluators?[plan.Keys.Count];
        try
        {
            for (int i = 0; i < plan.KeyConditionalPlans.Count && i < arr.Length; i++)
            {
                if (plan.KeyConditionalPlans[i] is { } condPlan)
                {
                    arr[i] = new SelectProjectionCoercer.ConditionalEvaluators(condPlan);
                }
            }
            return arr;
        }
        catch
        {
            DisposeConditionalEvaluators(arr);
            throw;
        }
    }

    internal static SelectProjectionCoercer.ConditionalEvaluators?[]? CreateAggConditionalEvaluators(BoundSelect plan)
    {
        bool any = false;
        for (int i = 0; i < plan.Aggregates.Count; i++)
        {
            if (plan.Aggregates[i].ConditionalPlan is not null)
            {
                any = true;
                break;
            }
        }
        if (!any)
        {
            return null;
        }
        var arr = new SelectProjectionCoercer.ConditionalEvaluators?[plan.Aggregates.Count];
        try
        {
            for (int i = 0; i < arr.Length; i++)
            {
                if (plan.Aggregates[i].ConditionalPlan is { } condPlan)
                {
                    arr[i] = new SelectProjectionCoercer.ConditionalEvaluators(condPlan);
                }
            }
            return arr;
        }
        catch
        {
            DisposeConditionalEvaluators(arr);
            throw;
        }
    }

    internal static void DisposeConditionalEvaluators(SelectProjectionCoercer.ConditionalEvaluators?[]? evals)
    {
        if (evals is null)
        {
            return;
        }
        for (int i = 0; i < evals.Length; i++)
        {
            evals[i]?.Dispose();
            evals[i] = null;
        }
    }

    internal static bool EvaluateGroupKeys(
        BoundSelect plan,
        IExpressionRow row,
        int keys,
        ExpressionEvaluator[] keyEvaluators,
        SelectProjectionCoercer.ConditionalEvaluators?[]? keyCondEvaluators,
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
            ExpressionProgram key = plan.Keys[k];
            SelectProjectionCoercer.ConditionalEvaluators? condEval = keyCondEvaluators is not null && k < keyCondEvaluators.Length
                ? keyCondEvaluators[k]
                : null;
            NativeVariant rawVal;
            bool valIsDt2;
            bool valIsGuid = false;
            if (condEval is not null)
            {
                if (!SelectProjectionCoercer.TryEvaluateWithEvaluator(null, condEval, row, plan.Context, SqlPhase.Open, plan.Source, out rawVal, out ColumnSemanticFlags rawFlags, out failure))
                {
                    Family2ExecutionHelpers.ClearProbe(probe, k);
                    return false;
                }
                valIsDt2 = (rawFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
                valIsGuid = (rawFlags & ColumnSemanticFlags.Guid) != 0;
            }
            else
            {
                ExpressionEvaluator keyEval = keyEvaluators[k];
                if (!keyEval.Evaluate(row))
                {
                    Family2ExecutionHelpers.ClearProbe(probe, k);
                    failure = mapFail(keyEval.LastFailure!);
                    return false;
                }
                rawVal = keyEval.Value;
                valIsDt2 = keyEval.ValueIsExtendedDateTime;
                valIsGuid = keyEval.ValueIsGuid;
            }
            if (valIsDt2 && key.UsesDomainFunctions)
            {
                Family2ExecutionHelpers.ClearProbe(probe, k);
                failure = SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.ExtendedDateTimeProjection",
                    "GROUP BY over a DATETIME2 domain-function expression is not recorded");
                return false;
            }
            if (plan.KeyCoerceToText[k] && rawVal.Vt is not (ushort)VarType.Null and not (ushort)VarType.Empty)
            {
                if (SelectProjectionCoercer.TryProjectValue(rawVal, 10, plan.Context, SqlPhase.Open, out NativeVariant asText, out failure, valIsDt2, allowDomainExtendedDateTimeText: !key.UsesDomainFunctions, valueIsGuid: valIsGuid))
                {
                    probe[k] = asText;
                    continue;
                }
                if (failure is not null)
                {
                    Family2ExecutionHelpers.ClearProbe(probe, k);
                    return false;
                }
                if (rawVal.Vt == (ushort)VarType.Bstr)
                {
                    probe[k] = SelectValues.Copy(rawVal);
                    continue;
                }
                Family2ExecutionHelpers.ClearProbe(probe, k);
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MixedOrderTypes", "GROUP BY text coercion failed");
                return false;
            }
            if (condEval is not null)
            {
                probe[k] = SelectValues.Copy(rawVal);
                continue;
            }
            ExpressionEvaluator keyEvalMemo = keyEvaluators[k];
            if (plan.KeyMemoPrefix[k] && keyEvalMemo.Value.Vt == (ushort)VarType.Bstr && Bstrs.Chars(keyEvalMemo.Value.Pointer).Length > 255)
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
                    probe[k] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Family2ExecutionHelpers.AllocBstrPrefix(keyEvalMemo.Value.Pointer, 255) };
                    continue;
                }
            }
            probe[k] = SelectValues.Copy(keyEvalMemo.Value);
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
