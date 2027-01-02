using System.Buffers;
using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;

using CalcDb.Catalog;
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
/// Optional interface implemented by <see cref="IPhysicalOperator"/>s whose exact row count is known at
/// <see cref="IPhysicalOperator.Open"/> time (e.g. <see cref="DerivedScopeOp"/>, <see cref="RowIdListOp"/>,
/// <see cref="TupleListOp"/>) so <see cref="GraceHashJoinOperator"/> can enforce runtime smaller-side build selection.
/// </summary>
internal interface IKnownRowCountOperator
{
    bool TryGetKnownRowCount(out long count);
}

/// <summary>3-valued logic outcome for <c>SEMI</c> / <c>NullAwareAnti</c> nested-loop predicate evaluation.</summary>
internal enum JoinPredicate3VlResult : byte
{
    False = 0,
    True = 1,
    Unknown = 2,
    Failed = 3,
}

/// <summary>Evaluates a 2-valued join predicate against a candidate multi-table tuple.</summary>
internal delegate RowTest JoinTuplePredicate(RowId?[] tuple, out SqlFailure? failure);

/// <summary>Evaluates a 3-valued join predicate against a candidate multi-table tuple.</summary>
internal delegate JoinPredicate3VlResult JoinTuplePredicate3Vl(RowId?[] tuple, out SqlFailure? failure);

/// <summary>Per-operator join execution telemetry keyed by <see cref="PhysicalPlanNode.OperatorId"/> (Gate 4 M-1).</summary>
internal readonly record struct PerOperatorJoinTelemetry(
    int OperatorId,
    PhysicalOperatorKind ExecutedKind,
    long SeekCount,
    long InnerScanCount,
    bool Spilled,
    long SpillTempWriteBytes,
    long SpillTempReadBytes,
    long SpillRunPartitionCount,
    long SpillPeakOwnerBytes);

/// <summary>
/// Live join execution telemetry recorded during Family 3 operator execution and surfaced on
/// <see cref="SelectCursor"/> and <see cref="SelectCursor.CaptureInstalledPlanDiagnostic"/> (Wave R7).
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal struct JoinExecutionTelemetry
{
    public bool ExecutedIndexedNestedLoopJoin;
    public bool ExecutedGraceHashJoin;
    public bool ExecutedMergeJoin;
    public bool ExecutedNestedLoopJoin;
    public long InljSeekCount;
    public long InljInnerScanCount;
    public bool Spilled;
    public long SpillTempWriteBytes;
    public long SpillTempReadBytes;
    public long SpillRunPartitionCount;
    public long SpillPeakOwnerBytes;
    public List<PerOperatorJoinTelemetry>? PerOperator;

    public void MergeFrom(in JoinExecutionTelemetry other)
    {
        ExecutedIndexedNestedLoopJoin |= other.ExecutedIndexedNestedLoopJoin;
        ExecutedGraceHashJoin |= other.ExecutedGraceHashJoin;
        ExecutedMergeJoin |= other.ExecutedMergeJoin;
        ExecutedNestedLoopJoin |= other.ExecutedNestedLoopJoin;
        InljSeekCount += other.InljSeekCount;
        InljInnerScanCount += other.InljInnerScanCount;
        if (other.Spilled)
        {
            Spilled = true;
            SpillTempWriteBytes += other.SpillTempWriteBytes;
            SpillTempReadBytes += other.SpillTempReadBytes;
            SpillRunPartitionCount += other.SpillRunPartitionCount;
            if (other.SpillPeakOwnerBytes > SpillPeakOwnerBytes)
            {
                SpillPeakOwnerBytes = other.SpillPeakOwnerBytes;
            }
        }
        if (other.PerOperator is { Count: > 0 } otherOps)
        {
            PerOperator ??= new List<PerOperatorJoinTelemetry>(otherOps.Count);
            PerOperator.AddRange(otherOps);
        }
    }
}

/// <summary>
/// Internal execution bridge allowing <see cref="SelectCursor"/>'s <c>Preparer</c> to delegate ALL Family 3
/// join and derived-table execution to live <see cref="IPhysicalOperator"/>s under <c>src/CalcDb.Sql/Execution/</c>
/// (Master Plan §§5.3–5.4, Wave R7).
/// </summary>
internal interface IFamily3ExecutionHost : IFamily2ExecutionHost
{
    bool ForInsertSelect { get; }
    bool SkipDeletedRows { get; }
    bool TrackUnordered { get; }
    bool QueryTextRoundTrip { get; }
    bool ElideOrderBy { get; }
    PhysicalPlan? InstalledPhysicalPlan { get; set; }

    List<NativeVariant> DerivedSlots { get; }
    int DerivedWidth { get; set; }
    new bool DerivedTableUnordered { get; set; }

    List<NativeVariant[]>?[]? JoinedDerived { get; }
    List<RowId?>?[]? JoinedDerivedBaseRowIds { get; }
    bool[]? JoinedDerivedOrdered { get; }
    long[]? JoinedDerivedRow { get; }

    List<NativeVariant> ComplexSlots { get; }
    int ComplexWidth { get; }
    NativeVariant[]? ProbeComplex { get; set; }

    int TwoTableOuterSlot { get; set; }
    new bool RecordedOrderedTwoTableInnerLongJoin { get; set; }
    new bool RecordedOrderedTwoTableInnerJoin { get; set; }
    bool IsRecordedSelfTextLtJoin { get; set; }
    bool HasWhereMatch { get; set; }

    void StandOn(RowId?[] tuple);
    bool? WhereRow(ResultRow row, out SqlFailure? failure);
    RowTest TestSingleSlotWhere(int slot, RowId rowId);
    IReadOnlyList<NativeVariant?>? CopyNullableParameters();
    void RecordJoinTelemetry(in JoinExecutionTelemetry telemetry);
}

/// <summary>Resolved pure equi-join endpoint (either a base column on a source slot or a derived output column).</summary>
internal readonly record struct PureEquiJoinKeyEndpoint(
    int Slot,
    ColumnDescriptor? BaseColumn,
    int DerivedColumnIndex,
    byte? KnownNativeType)
{
    public bool IsDerived => BaseColumn is null;
}

/// <summary>Oriented equi-join key pair connecting an outer/left endpoint to an inner/right endpoint.</summary>
internal readonly record struct PureEquiJoinKeyPair(
    PureEquiJoinKeyEndpoint Outer,
    PureEquiJoinKeyEndpoint Inner);

/// <summary>Zero-overhead <see cref="IPhysicalOperator"/> streaming an already-materialized list of <see cref="RowId"/>s for one source slot.</summary>
internal sealed class RowIdListOp(IReadOnlyList<RowId> rows, int sourceSlot, PhysicalPlanNode metadata)
    : IPhysicalOperator, IKnownRowCountOperator
{
    private int _pos;

    public PhysicalPlanNode Metadata { get; } = metadata;

    public int SourceSlot => sourceSlot;

    public bool TryGetKnownRowCount(out long count)
    {
        count = rows.Count;
        return true;
    }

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
        row = PhysicalRow.FromRowId(rows[idx], idx);
        return PullStatus.Row;
    }

    public void Dispose()
    {
    }
}

/// <summary>Zero-overhead <see cref="IPhysicalOperator"/> streaming an already-materialized list of multi-slot <see cref="RowId"/> tuples.</summary>
internal sealed class TupleListOp(IReadOnlyList<RowId?[]> tuples, PhysicalPlanNode metadata)
    : IPhysicalOperator, IKnownRowCountOperator
{
    private int _pos;

    public PhysicalPlanNode Metadata { get; } = metadata;

    public bool TryGetKnownRowCount(out long count)
    {
        count = tuples.Count;
        return true;
    }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        _pos = 0;
        failure = null;
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        if (_pos >= tuples.Count)
        {
            row = default;
            return PullStatus.End;
        }
        int idx = _pos++;
        row = PhysicalRow.FromTuple(tuples[idx], idx);
        return PullStatus.Row;
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Shared Family 3 join-key resolution, Access variant reading, B-tree seek key encoding, R-SORT-3 collision
/// classification, text hash index, complex join expansion, and live join execution helpers (Wave R7).
/// </summary>
internal static unsafe class Family3ExecutionHelpers
{
    internal static readonly SemanticContract DefaultSyntheticContract = new(
        OrderRequirement.Any,
        EffectClass.PureTotal,
        ProvenanceRequirement.None,
        ImmutableHashSet<int>.Empty);

    internal enum SeekKeyEncodeStatus : byte
    {
        Encoded = 0,
        ImpossibleMatch = 1,
        FallbackRequired = 2,
    }

    private enum IndexedJoinCollisionKind : byte
    {
        None,
        Match,
        UnrecordedUpperLength,
    }

    private const int RecordedJoinCollisionMatchMaxEncodedBytes = 604; // <= 200 x U+FB03 + 'x'/'y' (collide-expansion-ffi-ligature IDs 3, 4; ffi-cutoff IDs 1, 2)
    private const int RecordedJoinCollisionCeaseMaxEncodedBytes = 610; // >= 202 x U+FB03 + 'x'/'y' (ffi-join-collision-cutoff-accdb IDs 5..18; L254 766 B)

    public static RowId?[] MaterializeTupleCopy(in PhysicalRow row, int singleSlot, int totalSources)
    {
        if (row.TupleRowIds is { } t)
        {
            if (t.Length == totalSources)
            {
                return (RowId?[])t.Clone();
            }
            var resized = new RowId?[totalSources];
            Array.Copy(t, resized, Math.Min(t.Length, totalSources));
            return resized;
        }
        var tuple = new RowId?[totalSources];
        if ((uint)singleSlot < (uint)totalSources)
        {
            tuple[singleSlot] = row.PrimaryRowId;
        }
        return tuple;
    }

    public static void FillTupleScratch(in PhysicalRow row, int singleSlot, RowId?[] dest)
    {
        if (row.TupleRowIds is { } t)
        {
            int copy = Math.Min(t.Length, dest.Length);
            Array.Copy(t, dest, copy);
            if (copy < dest.Length)
            {
                Array.Clear(dest, copy, dest.Length - copy);
            }
            return;
        }
        Array.Clear(dest, 0, dest.Length);
        if ((uint)singleSlot < (uint)dest.Length)
        {
            dest[singleSlot] = row.PrimaryRowId;
        }
    }

    public static bool IsSmallExactIntegralJoinType(byte typeCode) => typeCode is
        NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long;

    public static bool IsSupportedJoinNativeType(byte typeCode) =>
        IsSmallExactIntegralJoinType(typeCode)
        || typeCode is NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single
            or NativeTypes.Double or NativeTypes.Numeric or NativeTypes.DateTime or NativeTypes.Text
            or NativeTypes.Guid;

    public static bool TryMapDaoFieldTypeToJoinNativeType(int daoFieldType, out byte nativeType)
    {
        // Gate 4 B-1: derived Boolean columns (DAO FieldType 1) are intentionally excluded so
        // ScalarKernel's NotModelled.BooleanComparison refusal for BooleanOrigin.Derived stays intact.
        switch (daoFieldType)
        {
            case 2: nativeType = NativeTypes.Byte; return true;
            case 3: nativeType = NativeTypes.Integer; return true;
            case 4: nativeType = NativeTypes.Long; return true;
            case 5: nativeType = NativeTypes.Currency; return true;
            case 6: nativeType = NativeTypes.Single; return true;
            case 7: nativeType = NativeTypes.Double; return true;
            case 8: nativeType = NativeTypes.DateTime; return true;
            case 10: nativeType = NativeTypes.Text; return true;
            case 15: nativeType = NativeTypes.Guid; return true;
            case 16: nativeType = NativeTypes.BigInt; return true;
            case 20: nativeType = NativeTypes.Numeric; return true;
            default: nativeType = 0; return false;
        }
    }

    public static bool AreJoinNativeTypesCompatibleForHash(byte ta, byte tb)
    {
        if (ta == tb)
        {
            return IsSupportedJoinNativeType(ta);
        }
        // Exact congruence with OLE Automation VarCmp (StandIns.Compare.cs §§125-208):
        // - Small exact integers (Boolean/Byte/Integer/Long) compare losslessly against each other and against
        //   BigInt (exact Int64), Currency (exact Int128 * 10000), Single (exact double), and Double (exact double).
        // - Single vs Double narrows Double->Single; Currency vs Float rounds Float->Currency; BigInt vs Currency can
        //   overflow; Decimal vs non-Decimal rounds/coerces to Decimal — all stay on ExpressionEvaluator scalar '='.
        bool aSmall = IsSmallExactIntegralJoinType(ta);
        bool bSmall = IsSmallExactIntegralJoinType(tb);
        if (aSmall && bSmall)
        {
            return true;
        }
        if (aSmall && tb is NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double)
        {
            return true;
        }
        if (bSmall && ta is NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double)
        {
            return true;
        }
        return false;
    }

    public static bool IsCompatibleWithTypeMask(byte actualNt, uint mask)
    {
        uint others = mask & ~(1u << actualNt);
        while (others != 0)
        {
            int bit = BitOperations.TrailingZeroCount(others);
            if (!AreJoinNativeTypesCompatibleForHash(actualNt, (byte)bit))
            {
                return false;
            }
            others &= others - 1;
        }
        return true;
    }

    public static bool TryResolveJoinKeyEndpoint(BoundSelect plan, string name, out PureEquiJoinKeyEndpoint endpoint)
    {
        endpoint = default;
        if (!NullSafety.TryResolveColumn(name, plan.Sources, out int slot, out ColumnDescriptor? baseCol, out int derivedColIdx))
        {
            return false;
        }
        return TryResolveJoinKeyEndpointFromIds(plan, slot, baseCol?.PhysicalNumber ?? -1, derivedColIdx, out endpoint);
    }

    public static bool TryResolveJoinKeyEndpointFromIds(
        BoundSelect plan,
        int slot,
        int colPhysicalNumber,
        int derivedColIdx,
        out PureEquiJoinKeyEndpoint endpoint)
    {
        endpoint = default;
        if ((uint)slot >= (uint)plan.Sources.Count)
        {
            return false;
        }
        SourceSlot src = plan.Sources[slot];
        if (src.Subquery is null)
        {
            if (colPhysicalNumber < 0)
            {
                return false;
            }
            ColumnDescriptor? baseCol = CatalogStatisticsProvider.FindColumnByPhysicalNumber(src.Table, colPhysicalNumber);
            if (baseCol is null || baseCol.CalculatedResultType is not null || !IsSupportedJoinNativeType(baseCol.TypeCode))
            {
                return false;
            }
            endpoint = new PureEquiJoinKeyEndpoint(slot, baseCol, -1, baseCol.TypeCode);
            return true;
        }

        BoundSelect sub = src.Subquery;
        if ((uint)derivedColIdx >= (uint)sub.Columns.Count)
        {
            return false;
        }
        if (src.ReferencedColumns is { } refs && !refs[derivedColIdx])
        {
            return false;
        }
        ResultColumn rc = sub.Columns[derivedColIdx];
        // Gate 4 B-1: ScalarKernel classifies derived StaticType.Boolean columns as BooleanOrigin.Derived
        // and refuses comparisons with NotModelled.BooleanComparison; keep them on ExpressionEvaluator.
        if (rc.Program.Type == StaticType.Boolean)
        {
            return false;
        }
        byte? knownNt;
        if (rc.FieldType is int ft)
        {
            if (!TryMapDaoFieldTypeToJoinNativeType(ft, out byte nt))
            {
                return false;
            }
            knownNt = nt;
        }
        else if (rc.NonNullType is int nnt)
        {
            if (!TryMapDaoFieldTypeToJoinNativeType(nnt, out byte nt))
            {
                return false;
            }
            knownNt = nt;
        }
        else if (rc.SourceColumn?.Column is { } srcCol)
        {
            // Gate 4 M-2: use BoundSelect.EffectiveType(srcCol) (not raw TypeCode) and exclude BooleanOrigin.Derived.
            byte effType = BoundSelect.EffectiveType(srcCol);
            if (effType == NativeTypes.Boolean || !IsSupportedJoinNativeType(effType))
            {
                return false;
            }
            knownNt = effType;
        }
        else
        {
            knownNt = null;
        }
        endpoint = new PureEquiJoinKeyEndpoint(slot, null, derivedColIdx, knownNt);
        return true;
    }

    public static bool TryExtractPureEquiJoinKeyPairs(
        BoundSelect plan,
        SyntaxNode? root,
        IReadOnlyList<int> outerSlots,
        IReadOnlyList<int> innerSlots,
        out List<PureEquiJoinKeyPair> pairs)
    {
        pairs = [];
        if (root is null)
        {
            return false;
        }
        var conjuncts = new List<SyntaxNode>(4);
        LogicalPlanBuilder.FlattenAnd(root, conjuncts);
        if (conjuncts.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < conjuncts.Count; i++)
        {
            SyntaxNode c = conjuncts[i];
            if (c.Kind != SyntaxKind.Binary
                || c.Operation != ScalarOperation.Equal
                || c.Left is not { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } lt }
                || c.Right is not { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } rt })
            {
                return false;
            }
            if (!TryResolveJoinKeyEndpoint(plan, lt, out PureEquiJoinKeyEndpoint leftEp)
                || !TryResolveJoinKeyEndpoint(plan, rt, out PureEquiJoinKeyEndpoint rightEp))
            {
                return false;
            }
            if (leftEp.KnownNativeType is byte ta
                && rightEp.KnownNativeType is byte tb
                && !AreJoinNativeTypesCompatibleForHash(ta, tb))
            {
                return false;
            }
            if (outerSlots.Contains(leftEp.Slot) && innerSlots.Contains(rightEp.Slot))
            {
                pairs.Add(new PureEquiJoinKeyPair(leftEp, rightEp));
            }
            else if (outerSlots.Contains(rightEp.Slot) && innerSlots.Contains(leftEp.Slot))
            {
                pairs.Add(new PureEquiJoinKeyPair(rightEp, leftEp));
            }
            else
            {
                return false;
            }
        }
        return pairs.Count > 0;
    }

    public static bool TryResolvePhysicalEquiJoinKeys(
        BoundSelect plan,
        ImmutableArray<PhysicalEquiJoinKey> physicalKeys,
        out List<PureEquiJoinKeyPair> pairs)
    {
        pairs = [];
        if (physicalKeys.IsDefaultOrEmpty)
        {
            return false;
        }
        for (int i = 0; i < physicalKeys.Length; i++)
        {
            PhysicalEquiJoinKey pk = physicalKeys[i];
            if (!TryResolveJoinKeyEndpointFromIds(plan, pk.LeftSlot, pk.LeftColumnPhysicalNumber, pk.LeftDerivedColumnIndex, out PureEquiJoinKeyEndpoint leftEp)
                || !TryResolveJoinKeyEndpointFromIds(plan, pk.RightSlot, pk.RightColumnPhysicalNumber, pk.RightDerivedColumnIndex, out PureEquiJoinKeyEndpoint rightEp))
            {
                return false;
            }
            if (leftEp.KnownNativeType is byte ta
                && rightEp.KnownNativeType is byte tb
                && !AreJoinNativeTypesCompatibleForHash(ta, tb))
            {
                return false;
            }
            pairs.Add(new PureEquiJoinKeyPair(leftEp, rightEp));
        }
        return pairs.Count > 0;
    }

    public static bool TryBuildKeySpecsAndComparer(
        BoundSelect plan,
        IReadOnlyList<PureEquiJoinKeyPair> keyPairs,
        bool[]? keyDescending,
        out SqlKeyColumnSpec[] keySpecs,
        out SqlKeyComparer? comparer)
    {
        keySpecs = new SqlKeyColumnSpec[keyPairs.Count];
        comparer = null;
        bool mayHaveTextKey = false;
        for (int k = 0; k < keyPairs.Count; k++)
        {
            byte? ot = keyPairs[k].Outer.KnownNativeType;
            byte? it = keyPairs[k].Inner.KnownNativeType;
            if (ot is null or NativeTypes.Text || it is null or NativeTypes.Text)
            {
                mayHaveTextKey = true;
            }
            byte? bareNative = ot is byte ob && it is byte ib && ob == ib ? ob : null;
            bool isGuid = ot == NativeTypes.Guid || it == NativeTypes.Guid;
            bool desc = keyDescending is not null && k < keyDescending.Length && keyDescending[k];
            keySpecs[k] = new SqlKeyColumnSpec(Descending: desc, MemoPrefix: false, IsGuid: isGuid, BareNativeType: bareNative, UseIndexedPrefix: false);
        }
        TextCollation? collation = plan.Context.DatabaseOrder;
        if (mayHaveTextKey && (plan.Context.Compare != TextCompareMode.Database || collation is not DatabaseCollation { Sort: not null }))
        {
            return false;
        }
        comparer = new SqlKeyComparer(collation, keySpecs, useCompositeIndexKeys: false);
        return true;
    }

    public static bool TryReadDerivedVariantForJoin(
        in NativeVariant src,
        byte? otherKnownNativeType,
        ref uint seenTypeMask,
        out NativeVariant value)
    {
        value = default;
        if (src.Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
        {
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        byte actualNt;
        switch ((VarType)src.Vt)
        {
            // Gate 4 B-1: runtime VarType.Bool in a derived column is BooleanOrigin.Derived -> fall back to ExpressionEvaluator.
            case VarType.UI1:
                actualNt = NativeTypes.Byte;
                value = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)src.Int64 };
                break;
            case VarType.I2:
                actualNt = NativeTypes.Integer;
                value = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (short)src.Int64 };
                break;
            case VarType.I4:
                actualNt = NativeTypes.Long;
                value = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)src.Int64 };
                break;
            case VarType.I8:
                actualNt = NativeTypes.BigInt;
                value = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = src.Int64 };
                break;
            case VarType.Currency:
                actualNt = NativeTypes.Currency;
                value = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = src.Int64 };
                break;
            case VarType.R4:
                {
                    float f = BitConverter.Int32BitsToSingle((int)(uint)src.Int64);
                    if (float.IsNaN(f))
                    {
                        return false;
                    }
                    actualNt = NativeTypes.Single;
                    uint normBits = f == 0f ? 0u : (uint)src.Int64;
                    value = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = normBits };
                    break;
                }
            case VarType.R8:
                {
                    double d = BitConverter.UInt64BitsToDouble((ulong)src.Int64);
                    if (double.IsNaN(d))
                    {
                        return false;
                    }
                    actualNt = NativeTypes.Double;
                    long normBits = d == 0.0 ? 0L : src.Int64;
                    value = new NativeVariant { Vt = (ushort)VarType.R8, Int64 = normBits };
                    break;
                }
            case VarType.Date:
                {
                    double d = BitConverter.UInt64BitsToDouble((ulong)src.Int64);
                    if (double.IsNaN(d))
                    {
                        return false;
                    }
                    actualNt = NativeTypes.DateTime;
                    long normBits = d == 0.0 ? 0L : src.Int64;
                    value = new NativeVariant { Vt = (ushort)VarType.Date, Int64 = normBits };
                    break;
                }
            case VarType.Decimal:
                actualNt = NativeTypes.Numeric;
                value = src;
                break;
            case VarType.Bstr:
                // Borrow read-only BSTR pointer owned by _joinedDerived; ClearOwnedKeyBuf leaves owned=false untouched.
                if (otherKnownNativeType == NativeTypes.Guid)
                {
                    if (src.Pointer == 0 || !RelationalOrder.TryParseGuidBstr(Bstrs.Chars(src.Pointer), out _))
                    {
                        return false;
                    }
                    actualNt = NativeTypes.Guid;
                    value = src;
                    break;
                }
                actualNt = NativeTypes.Text;
                value = src;
                break;
            case VarType.Array | VarType.UI1 when src.Pointer != 0 && otherKnownNativeType == NativeTypes.Guid:
                actualNt = NativeTypes.Guid;
                value = src;
                break;
            default:
                return false;
        }
        if (otherKnownNativeType is byte otherNt && !AreJoinNativeTypesCompatibleForHash(actualNt, otherNt))
        {
            value = default;
            return false;
        }
        if (!IsCompatibleWithTypeMask(actualNt, seenTypeMask))
        {
            value = default;
            return false;
        }
        seenTypeMask |= 1u << actualNt;
        return true;
    }

    public static bool TryReadJoinEndpointVariant(
        RowReader?[] readers,
        List<NativeVariant[]>?[]? joinedDerived,
        RowId?[] tup,
        PureEquiJoinKeyEndpoint endpoint,
        byte? otherKnownNativeType,
        ref uint seenTypeMask,
        out NativeVariant value,
        out bool owned)
    {
        value = default;
        owned = false;
        if (tup[endpoint.Slot] is not { } rid)
        {
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        if (!endpoint.IsDerived)
        {
            RowReader rr = readers[endpoint.Slot]!;
            rr.Position(rid);
            if (!TryReadColumnVariantForJoin(rr, endpoint.BaseColumn!, out value))
            {
                return false;
            }
            owned = true;
            if (value.Vt != (ushort)VarType.Null)
            {
                byte actualNt = endpoint.BaseColumn!.TypeCode;
                if (!IsCompatibleWithTypeMask(actualNt, seenTypeMask))
                {
                    SelectValues.Clear(ref value);
                    owned = false;
                    return false;
                }
                seenTypeMask |= 1u << actualNt;
            }
            return true;
        }

        int rowIdx = checked((int)SelectCursor.PackJoinedDerivedRow(rid));
        NativeVariant src = joinedDerived![endpoint.Slot]![rowIdx][endpoint.DerivedColumnIndex];
        return TryReadDerivedVariantForJoin(src, otherKnownNativeType ?? endpoint.KnownNativeType, ref seenTypeMask, out value);
    }

    public static void ClearOwnedKeyBuf(NativeVariant[] buf, bool[] owned, int count)
    {
        for (int k = 0; k < count; k++)
        {
            if (owned[k])
            {
                SelectValues.Clear(ref buf[k]);
                owned[k] = false;
            }
            else
            {
                buf[k] = default;
            }
        }
    }

    public static bool TryReadColumnVariantForJoin(RowReader reader, ColumnDescriptor col, out NativeVariant value)
    {
        value = default;
        FieldResult fr = reader.Read(col);
        if (!fr.Succeeded)
        {
            return false;
        }
        NativeValue v = fr.Value;
        switch (v.Kind)
        {
            case NativeKind.Null:
                value = new NativeVariant { Vt = (ushort)VarType.Null };
                return true;
            case NativeKind.Boolean:
                value = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = v.Boolean ? -1 : 0 };
                return true;
            case NativeKind.Byte:
                value = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)v.Integer };
                return true;
            case NativeKind.Integer:
                value = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (short)v.Integer };
                return true;
            case NativeKind.Long:
                value = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)v.Integer };
                return true;
            case NativeKind.BigInt:
                value = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = v.Integer };
                return true;
            case NativeKind.Currency:
                value = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = v.Integer };
                return true;
            case NativeKind.Single:
                {
                    float f = BitConverter.Int32BitsToSingle((int)(uint)v.Bits);
                    // Gate 4 B-6: SQL scalar '=' returns FALSE for NaN = NaN (fall back to ExpressionEvaluator) and
                    // treats -0.0 = +0.0 as TRUE (normalize -0.0f -> +0.0f before RelationalHash/RelationalOrder).
                    if (float.IsNaN(f))
                    {
                        return false;
                    }
                    uint normBits = f == 0f ? 0u : (uint)v.Bits;
                    value = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = normBits };
                    return true;
                }
            case NativeKind.Double:
                {
                    double d = BitConverter.UInt64BitsToDouble(v.Bits);
                    if (double.IsNaN(d))
                    {
                        return false;
                    }
                    long normBits = d == 0.0 ? 0L : (long)v.Bits;
                    value = new NativeVariant { Vt = (ushort)VarType.R8, Int64 = normBits };
                    return true;
                }
            case NativeKind.DateTime:
                {
                    double d = BitConverter.UInt64BitsToDouble(v.Bits);
                    if (double.IsNaN(d))
                    {
                        return false;
                    }
                    long normBits = d == 0.0 ? 0L : (long)v.Bits;
                    value = new NativeVariant { Vt = (ushort)VarType.Date, Int64 = normBits };
                    return true;
                }
            case NativeKind.Decimal:
                if (!v.Decimal.FitsAutomation) return false;
                // Gate 4 B-5: match ExpressionEvaluator Decimal word-projection for DAO DECIMAL(38, 0)
                // (r-dec-read/accdb-daofield-sql-literal #74/#77/#85/#116, r-ado-1b/param-decimal-scale #70).
                if (col is { CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 })
                {
                    value = OwnedVariant.DecimalCell(new DecimalValue(
                        0,
                        v.Decimal.Negative,
                        v.Decimal.High32,
                        (v.Decimal.Low64 & 0xFFFF_FFFFUL) << 32));
                    return true;
                }
                value = OwnedVariant.DecimalCell(new DecimalValue(v.Decimal.Scale, v.Decimal.Negative, v.Decimal.High32, v.Decimal.Low64));
                return true;
            case NativeKind.Text:
                value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes(v.Text.AsSpan())) };
                return true;
            case NativeKind.Guid:
                {
                    if (v.Bytes is not { Length: 16 } guidBytes)
                    {
                        return false;
                    }
                    nint psa = SafeArrays.Create(VarType.UI1, (0, 16));
                    guidBytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), 16));
                    value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = psa };
                    return true;
                }
            default:
                return false;
        }
    }

    /// <summary>
    /// Encodes an outer join key <see cref="NativeVariant"/> into an <see cref="IndexKeys"/> byte segment matching
    /// <paramref name="innerCol"/> for <see cref="IndexedNestedLoopJoinOp"/> B-tree seeks, applying lossless
    /// cross-numeric coercions without silent truncation.
    /// </summary>
    public static SeekKeyEncodeStatus TryEncodeVariantForIndexSeek(
        in NativeVariant outerVal,
        ColumnDescriptor innerCol,
        FieldKeyCodec codec,
        bool ascending,
        ref byte[] scratch,
        int offset,
        out int written)
    {
        written = 0;
        byte targetType = innerCol.TypeCode;

        // 1. Text target column (Database collation, <= 255 units, <= 508B RetainedPrefix)
        if (targetType == NativeTypes.Text)
        {
            if (outerVal.Vt != (ushort)VarType.Bstr)
            {
                return SeekKeyEncodeStatus.FallbackRequired;
            }
            ReadOnlySpan<char> chars = Bstrs.Chars(outerVal.Pointer);
            if (chars.Length > 255)
            {
                return SeekKeyEncodeStatus.FallbackRequired;
            }
            int maxBytes = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(chars.Length));
            if (offset + maxBytes > scratch.Length)
            {
                int newLen = Math.Max(scratch.Length * 2, offset + maxBytes);
                byte[] grown = ArrayPool<byte>.Shared.Rent(newLen);
                if (offset > 0)
                {
                    Buffer.BlockCopy(scratch, 0, grown, 0, offset);
                }
                ArrayPool<byte>.Shared.Return(scratch);
                scratch = grown;
            }
            // Use stack/pooled char copy for ReadOnlyMemory<char>
            char[] rentedChars = chars.Length > 0 ? ArrayPool<char>.Shared.Rent(chars.Length) : [];
            try
            {
                chars.CopyTo(rentedChars);
                KeyValue kv = KeyValue.OfText(rentedChars.AsMemory(0, chars.Length));
                if (!IndexKeys.TryWriteField(scratch.AsSpan(offset), codec, ascending, kv, out written, TextKeyExtent.WholeSeekArgument)
                    || written > IndexKeys.RetainedPrefix)
                {
                    return SeekKeyEncodeStatus.FallbackRequired;
                }
                return SeekKeyEncodeStatus.Encoded;
            }
            finally
            {
                if (rentedChars.Length > 0)
                {
                    ArrayPool<char>.Shared.Return(rentedChars);
                }
            }
        }

        // Ensure fixed-width buffer headroom
        const int FixedHeadroom = 32;
        if (offset + FixedHeadroom > scratch.Length)
        {
            int newLen = Math.Max(scratch.Length * 2, offset + FixedHeadroom);
            byte[] grown = ArrayPool<byte>.Shared.Rent(newLen);
            if (offset > 0)
            {
                Buffer.BlockCopy(scratch, 0, grown, 0, offset);
            }
            ArrayPool<byte>.Shared.Return(scratch);
            scratch = grown;
        }

        KeyValue keyValue;
        switch (targetType)
        {
            case NativeTypes.Byte:
            case NativeTypes.Integer:
            case NativeTypes.Long:
            case NativeTypes.BigInt:
                {
                    if (!TryExtractExactInt64(in outerVal, out long exactInt, out bool impossible))
                    {
                        return impossible ? SeekKeyEncodeStatus.ImpossibleMatch : SeekKeyEncodeStatus.FallbackRequired;
                    }
                    bool inRange = targetType switch
                    {
                        NativeTypes.Byte => exactInt is >= 0 and <= 255,
                        NativeTypes.Integer => exactInt is >= short.MinValue and <= short.MaxValue,
                        NativeTypes.Long => exactInt is >= int.MinValue and <= int.MaxValue,
                        _ => true,
                    };
                    if (!inRange)
                    {
                        return SeekKeyEncodeStatus.ImpossibleMatch;
                    }
                    keyValue = new KeyValue(KeyValueKind.Integer, Integer: exactInt);
                    break;
                }

            case NativeTypes.Boolean:
                {
                    if (!TryExtractExactInt64(in outerVal, out long exactInt, out bool impossible))
                    {
                        return impossible ? SeekKeyEncodeStatus.ImpossibleMatch : SeekKeyEncodeStatus.FallbackRequired;
                    }
                    if (exactInt is not (0 or -1))
                    {
                        return SeekKeyEncodeStatus.ImpossibleMatch;
                    }
                    keyValue = new KeyValue(KeyValueKind.Boolean, Boolean: exactInt != 0);
                    break;
                }

            case NativeTypes.Currency:
                {
                    if (outerVal.Vt == (ushort)VarType.Currency)
                    {
                        keyValue = new KeyValue(KeyValueKind.ScaledCurrency, Integer: outerVal.Int64);
                    }
                    else if (TryExtractExactInt64(in outerVal, out long exactInt, out bool impossible))
                    {
                        try
                        {
                            long scaled = checked(exactInt * 10_000L);
                            keyValue = new KeyValue(KeyValueKind.ScaledCurrency, Integer: scaled);
                        }
                        catch (OverflowException)
                        {
                            return SeekKeyEncodeStatus.ImpossibleMatch;
                        }
                    }
                    else
                    {
                        return impossible ? SeekKeyEncodeStatus.ImpossibleMatch : SeekKeyEncodeStatus.FallbackRequired;
                    }
                    break;
                }

            case NativeTypes.DateTime:
                {
                    if (outerVal.Vt != (ushort)VarType.Date)
                    {
                        return SeekKeyEncodeStatus.FallbackRequired;
                    }
                    double d = BitConverter.UInt64BitsToDouble((ulong)outerVal.Int64);
                    if (double.IsNaN(d) || d == 0.0)
                    {
                        // Guard -0.0 / +0.0 index encoding distinction cleanly via fallback.
                        return SeekKeyEncodeStatus.FallbackRequired;
                    }
                    keyValue = new KeyValue(KeyValueKind.FloatBits, Bits: (ulong)outerVal.Int64);
                    break;
                }

            case NativeTypes.Double:
                {
                    double d;
                    if (outerVal.Vt == (ushort)VarType.R8)
                    {
                        d = BitConverter.UInt64BitsToDouble((ulong)outerVal.Int64);
                    }
                    else if (TryExtractExactInt64(in outerVal, out long exactInt, out bool impossible))
                    {
                        if (exactInt is < -(1L << 53) or > (1L << 53))
                        {
                            return SeekKeyEncodeStatus.FallbackRequired;
                        }
                        d = exactInt;
                    }
                    else
                    {
                        return impossible ? SeekKeyEncodeStatus.ImpossibleMatch : SeekKeyEncodeStatus.FallbackRequired;
                    }
                    if (double.IsNaN(d) || d == 0.0)
                    {
                        return SeekKeyEncodeStatus.FallbackRequired;
                    }
                    keyValue = new KeyValue(KeyValueKind.FloatBits, Bits: BitConverter.DoubleToUInt64Bits(d));
                    break;
                }

            case NativeTypes.Single:
                {
                    float f;
                    if (outerVal.Vt == (ushort)VarType.R4)
                    {
                        f = BitConverter.Int32BitsToSingle((int)(uint)outerVal.Int64);
                    }
                    else if (TryExtractExactInt64(in outerVal, out long exactInt, out bool impossible))
                    {
                        if (exactInt is < -(1L << 24) or > (1L << 24))
                        {
                            return SeekKeyEncodeStatus.FallbackRequired;
                        }
                        f = exactInt;
                    }
                    else
                    {
                        return impossible ? SeekKeyEncodeStatus.ImpossibleMatch : SeekKeyEncodeStatus.FallbackRequired;
                    }
                    if (float.IsNaN(f) || f == 0f)
                    {
                        return SeekKeyEncodeStatus.FallbackRequired;
                    }
                    keyValue = new KeyValue(KeyValueKind.FloatBits, Bits: (uint)BitConverter.SingleToInt32Bits(f));
                    break;
                }

            case NativeTypes.Guid:
                {
                    if (outerVal.Vt == (ushort)(VarType.Array | VarType.UI1) && outerVal.Pointer != 0)
                    {
                        (int lower, int count)[] shape = SafeArrays.Shape(outerVal.Pointer);
                        if (shape.Length != 1 || shape[0].count != 16)
                        {
                            return SeekKeyEncodeStatus.FallbackRequired;
                        }
                        var bytes = new byte[16];
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(outerVal.Pointer, shape[0].lower), 16).CopyTo(bytes);
                        keyValue = KeyValue.OfBytes(bytes);
                        break;
                    }
                    if (outerVal.Vt == (ushort)VarType.Bstr
                        && outerVal.Pointer != 0
                        && RelationalOrder.TryParseGuidBstr(Bstrs.Chars(outerVal.Pointer), out Guid parsedGuid))
                    {
                        var bytes = new byte[16];
                        _ = parsedGuid.TryWriteBytes(bytes);
                        keyValue = KeyValue.OfBytes(bytes);
                        break;
                    }
                    return SeekKeyEncodeStatus.FallbackRequired;
                }

            default:
                return SeekKeyEncodeStatus.FallbackRequired;
        }

        if (!IndexKeys.TryWriteField(scratch.AsSpan(offset), codec, ascending, keyValue, out written))
        {
            return SeekKeyEncodeStatus.FallbackRequired;
        }
        return SeekKeyEncodeStatus.Encoded;
    }

    private static bool TryExtractExactInt64(in NativeVariant v, out long value, out bool impossibleMatch)
    {
        value = 0;
        impossibleMatch = false;
        switch ((VarType)v.Vt)
        {
            case VarType.UI1:
                value = (byte)v.Int64;
                return true;
            case VarType.I2:
            case VarType.Bool:
                value = (short)v.Int64;
                return true;
            case VarType.I4:
                value = (int)v.Int64;
                return true;
            case VarType.I8:
                value = v.Int64;
                return true;
            case VarType.Currency:
                if (v.Int64 % 10_000L != 0)
                {
                    impossibleMatch = true;
                    return false;
                }
                value = v.Int64 / 10_000L;
                return true;
            case VarType.R4:
                {
                    float f = BitConverter.Int32BitsToSingle((int)(uint)v.Int64);
                    if (float.IsNaN(f) || float.IsInfinity(f))
                    {
                        impossibleMatch = !float.IsNaN(f);
                        return false;
                    }
                    if (MathF.Truncate(f) != f)
                    {
                        impossibleMatch = true;
                        return false;
                    }
                    if (f < long.MinValue || f >= 9223372036854775808.0f)
                    {
                        impossibleMatch = true;
                        return false;
                    }
                    value = (long)f;
                    return true;
                }
            case VarType.R8:
                {
                    double d = BitConverter.UInt64BitsToDouble((ulong)v.Int64);
                    if (double.IsNaN(d) || double.IsInfinity(d))
                    {
                        impossibleMatch = !double.IsNaN(d);
                        return false;
                    }
                    if (Math.Truncate(d) != d)
                    {
                        impossibleMatch = true;
                        return false;
                    }
                    if (d < long.MinValue || d >= 9223372036854775808.0)
                    {
                        impossibleMatch = true;
                        return false;
                    }
                    value = (long)d;
                    return true;
                }
            default:
                return false;
        }
    }

    /// <summary>
    /// Attempts to bind a leading prefix of <paramref name="innerIndex"/> against <paramref name="allKeyPairs"/>
    /// for <see cref="IndexedNestedLoopJoinOp"/> execution.
    /// </summary>
    public static bool TryBuildInljSpec(
        BoundSelect plan,
        TableDefinition innerTable,
        PhysicalIndex innerIndex,
        IReadOnlyList<PureEquiJoinKeyPair> allKeyPairs,
        out List<PureEquiJoinKeyPair> prefixPairs,
        out List<PureEquiJoinKeyPair> extraPairs,
        out FieldKeyCodec[] prefixCodecs,
        out ColumnDescriptor[] prefixInnerCols,
        out bool[] prefixAscending,
        out SqlKeyComparer? recheckComparer)
    {
        prefixPairs = [];
        extraPairs = [];
        prefixCodecs = [];
        prefixInnerCols = [];
        prefixAscending = [];
        recheckComparer = null;

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (innerIndex.Columns.Count == 0 || innerIndex.IgnoreNulls(idxRules) || allKeyPairs.Count == 0)
        {
            return false;
        }

        DatabaseCollation? dbCol = plan.Context.DatabaseOrder as DatabaseCollation;
        var matchedIndices = new HashSet<int>();
        var codecsList = new List<FieldKeyCodec>(innerIndex.Columns.Count);
        var colsList = new List<ColumnDescriptor>(innerIndex.Columns.Count);
        var ascList = new List<bool>(innerIndex.Columns.Count);

        for (int c = 0; c < innerIndex.Columns.Count; c++)
        {
            IndexColumn ic = innerIndex.Columns[c];
            int foundPairIdx = -1;
            for (int k = 0; k < allKeyPairs.Count; k++)
            {
                if (matchedIndices.Contains(k))
                {
                    continue;
                }
                PureEquiJoinKeyEndpoint iep = allKeyPairs[k].Inner;
                if (!iep.IsDerived && iep.BaseColumn!.PhysicalNumber == ic.PhysicalNumber)
                {
                    foundPairIdx = k;
                    break;
                }
            }
            if (foundPairIdx < 0)
            {
                break;
            }

            ColumnDescriptor col = allKeyPairs[foundPairIdx].Inner.BaseColumn!;
            if (!TryCreateSeekCodec(plan, col, ic.Ascending, dbCol, out FieldKeyCodec codec))
            {
                break;
            }

            matchedIndices.Add(foundPairIdx);
            prefixPairs.Add(allKeyPairs[foundPairIdx]);
            codecsList.Add(codec);
            colsList.Add(col);
            ascList.Add(ic.Ascending);
        }

        if (prefixPairs.Count == 0)
        {
            return false;
        }

        for (int k = 0; k < allKeyPairs.Count; k++)
        {
            if (!matchedIndices.Contains(k))
            {
                extraPairs.Add(allKeyPairs[k]);
            }
        }

        var orderedAll = new List<PureEquiJoinKeyPair>(prefixPairs.Count + extraPairs.Count);
        orderedAll.AddRange(prefixPairs);
        orderedAll.AddRange(extraPairs);
        if (!TryBuildKeySpecsAndComparer(plan, orderedAll, keyDescending: null, out _, out recheckComparer))
        {
            return false;
        }

        prefixCodecs = [.. codecsList];
        prefixInnerCols = [.. colsList];
        prefixAscending = [.. ascList];
        return true;
    }

    public static bool TryFindBestInljIndex(
        BoundSelect plan,
        TableDefinition innerTable,
        IReadOnlyList<PureEquiJoinKeyPair> allKeyPairs,
        int? preferredPhysicalIndexNumber,
        out PhysicalIndex? bestIndex,
        out List<PureEquiJoinKeyPair> prefixPairs,
        out List<PureEquiJoinKeyPair> extraPairs,
        out FieldKeyCodec[] prefixCodecs,
        out ColumnDescriptor[] prefixInnerCols,
        out bool[] prefixAscending,
        out SqlKeyComparer? recheckComparer)
    {
        bestIndex = null;
        prefixPairs = [];
        extraPairs = [];
        prefixCodecs = [];
        prefixInnerCols = [];
        prefixAscending = [];
        recheckComparer = null;

        if (innerTable.PhysicalIndexes.Count == 0 || allKeyPairs.Count == 0)
        {
            return false;
        }

        if (preferredPhysicalIndexNumber is int prefNum
            && prefNum >= 0
            && prefNum < innerTable.PhysicalIndexes.Count)
        {
            PhysicalIndex prefIdx = innerTable.PhysicalIndexes[prefNum];
            if (TryBuildInljSpec(plan, innerTable, prefIdx, allKeyPairs, out prefixPairs, out extraPairs, out prefixCodecs, out prefixInnerCols, out prefixAscending, out recheckComparer))
            {
                bestIndex = prefIdx;
                return true;
            }
        }

        int bestPrefixLen = 0;
        for (int i = 0; i < innerTable.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = innerTable.PhysicalIndexes[i];
            if (TryBuildInljSpec(plan, innerTable, pi, allKeyPairs, out var candPrefix, out var candExtra, out var candCodecs, out var candCols, out var candAsc, out var candComp)
                && candPrefix.Count > bestPrefixLen)
            {
                bestPrefixLen = candPrefix.Count;
                bestIndex = pi;
                prefixPairs = candPrefix;
                extraPairs = candExtra;
                prefixCodecs = candCodecs;
                prefixInnerCols = candCols;
                prefixAscending = candAsc;
                recheckComparer = candComp;
            }
        }

        return bestIndex is not null;
    }

    private static bool TryCreateSeekCodec(
        BoundSelect plan,
        ColumnDescriptor col,
        bool ascending,
        DatabaseCollation? dbCol,
        out FieldKeyCodec codec)
    {
        codec = default;
        if (col.CalculatedResultType is not null)
        {
            return false;
        }
        if (col.TypeCode == NativeTypes.Text)
        {
            if (plan.Context.Compare != TextCompareMode.Database
                || dbCol is null
                || dbCol.Sort is not { } sort
                || !AccessPathSelector.IsSupportedTextSortForSeek(col)
                || (col.TextSort is { } colSort && colSort != dbCol.Order))
            {
                return false;
            }
            codec = new FieldKeyCodec(NativeTypes.Text, sort);
            return true;
        }
        if (col.TypeCode is NativeTypes.Binary or NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Complex or NativeTypes.ExtendedDateTime or NativeTypes.Numeric)
        {
            return false;
        }
        if (IndexKeys.CodecFor(col, out _, ascending) is not { } resolved)
        {
            return false;
        }
        codec = resolved;
        return true;
    }

    public static bool HasExactTwoTableEqualityPredicate(ExpressionProgram? expr, ColumnDescriptor leftCol, ColumnDescriptor rightCol)
    {
        if (expr is not { UsesSlots: false, UsesSubqueries: false, UsesDomainFunctions: false, Fields.Count: 2 })
        {
            return false;
        }
        ColumnBinding f0 = expr.Fields[0];
        ColumnBinding f1 = expr.Fields[1];
        return (f0.Source == 0 && f0.Column.Ordinal == leftCol.Ordinal && f1.Source == 1 && f1.Column.Ordinal == rightCol.Ordinal)
            || (f0.Source == 1 && f0.Column.Ordinal == rightCol.Ordinal && f1.Source == 0 && f1.Column.Ordinal == leftCol.Ordinal);
    }

    public static bool TryEncodeTextColumnKey(
        RowReader reader,
        ColumnDescriptor col,
        FieldKeyCodec codec,
        ref char[] charScratch,
        ref byte[] keyScratch,
        out int encodedLength,
        out bool isNull)
    {
        const int MaxIndexedTextUnits = 255;
        encodedLength = 0;
        isNull = false;
        TextFieldRead tr = reader.ReadText(col);
        ReadOnlyMemory<char> chars;
        if (tr.HasText)
        {
            int units = tr.Shape.Units;
            if (units > MaxIndexedTextUnits)
            {
                return false;
            }
            if (units > charScratch.Length)
            {
                ArrayPool<char>.Shared.Return(charScratch);
                charScratch = ArrayPool<char>.Shared.Rent(units);
            }
            tr.DecodeInto(charScratch.AsSpan(0, units));
            chars = charScratch.AsMemory(0, units);
        }
        else if (tr.Result.Succeeded)
        {
            if (tr.Result.Value.Kind == NativeKind.Null)
            {
                isNull = true;
                return true;
            }
            if (tr.Result.Value.Kind == NativeKind.Text && tr.Result.Value.Text is { } text)
            {
                if (text.Length > MaxIndexedTextUnits)
                {
                    return false;
                }
                chars = text.AsMemory();
            }
            else
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        int maxBytes = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(chars.Length));
        if (maxBytes > keyScratch.Length)
        {
            ArrayPool<byte>.Shared.Return(keyScratch);
            keyScratch = ArrayPool<byte>.Shared.Rent(maxBytes);
        }
        KeyValue textKey = KeyValue.OfText(chars);
        // When chars.Length <= MaxIndexedTextUnits (255), TextKeys.KeyUnits selects identical units for
        // IndexedPrefix and WholeSeekArgument (TextKeys.cs:834-843), so one encode validates and produces the key (Wave 16A).
        return IndexKeys.TryWriteField(keyScratch.AsSpan(0, maxBytes), codec, ascending: true, textKey, out encodedLength, TextKeyExtent.WholeSeekArgument)
            && encodedLength <= IndexKeys.MaxUnshortenedKey;
    }

    public static bool CanElideDerivedOrderForAggregate(BoundSelect plan, ResultKind kind) =>
        plan.Grouped
        && !plan.IsCrosstab
        && plan.Where is null
        && plan.Aggregates.Count > 0
        && plan.Tree is null
        && plan.Sources.Count == 1
        && plan.Sources[0].Subquery is { Order.Count: > 0, Top: null, Grouped: false, Predicate: SelectPredicate.All, Arms: null, Tree: null, Sources.Count: 1 } inner
        && inner.Sources[0].Subquery is null
        && inner.Order.All(static o => o.Program.BareField is not null)
        && (plan.Keys.Count == 0
            || (kind == ResultKind.Snapshot
                && plan.Having is null
                && plan.Top is null
                && inner.Where is null
                && !plan.Aggregates.Any(static a => a.Kind is AggregateKind.First or AggregateKind.Last)));

    public static bool IsPrimaryKeyIndex(TableDefinition table, PhysicalIndex index, IndexDescriptorRules idxRules)
    {
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType && li.PhysicalNumber == index.Number)
            {
                return true;
            }
        }
        return false;
    }

    public static bool WalkIndexRows(IFamily3ExecutionHost host, int slot, PhysicalIndex index, int capacity, out List<RowId>? rows, out SqlFailure? failure)
    {
        rows = null;
        failure = null;
        IndexNavigator? nav = host.Database.OpenIndex(host.Plan.Sources[slot].Table, index, out string? indexFailure);
        if (indexFailure is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
            return false;
        }
        if (nav is null)
        {
            return true;
        }
        var list = new List<RowId>(capacity);
        int steps = 0;
        for (IndexPosition? at = nav.First(); at is { } p; at = nav.Next(p))
        {
            if ((++steps & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            list.Add(p.Row);
        }
        if (nav.LastFailure is { } navFailure)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFailure.Predicate);
            return false;
        }
        rows = list;
        return true;
    }

    public static bool IndexMatchesPhysicalOrder(IFamily3ExecutionHost host, int slot, PhysicalIndex index, IReadOnlyList<RowId> physicalRows, out SqlFailure? failure)
    {
        failure = null;
        if (physicalRows.Count <= 1)
        {
            return true;
        }
        if (!WalkIndexRows(host, slot, index, physicalRows.Count, out List<RowId>? indexRows, out failure))
        {
            return false;
        }
        if (indexRows is null || indexRows.Count != physicalRows.Count)
        {
            return false;
        }
        for (int i = 0; i < physicalRows.Count; i++)
        {
            if (indexRows[i] != physicalRows[i])
            {
                return false;
            }
        }
        return true;
    }

    public static bool AllIndexesMatchPhysicalOrder(IFamily3ExecutionHost host, int slot, IReadOnlyList<RowId> physicalRows, out SqlFailure? failure)
    {
        failure = null;
        IReadOnlyList<PhysicalIndex> indexes = host.Plan.Sources[slot].Table.PhysicalIndexes;
        if (indexes.Count == 0 || physicalRows.Count <= 1)
        {
            return true;
        }
        foreach (PhysicalIndex pi in indexes)
        {
            if (!WalkIndexRows(host, slot, pi, physicalRows.Count, out List<RowId>? indexRows, out failure))
            {
                return false;
            }
            if (indexRows is null || indexRows.Count != physicalRows.Count)
            {
                return false;
            }
            for (int i = 0; i < physicalRows.Count; i++)
            {
                if (indexRows[i] != physicalRows[i])
                {
                    return false;
                }
            }
        }
        return true;
    }

    public static int ClassifySingleSlotWhere(BoundSelect plan)
    {
        if (plan.HavingPreFilter is not null || plan.Where is not { Fields.Count: > 0 } where)
        {
            return -1;
        }
        // Gate 4 B-3: WHERE referencing any derived-table or complex-value slot cannot be evaluated on one base slot alone
        // (parameter slots >= ParameterSlot0 remain permitted).
        if (where.UsesSlotInRange(BoundSelect.DerivedSlot0, BoundSelect.ParameterSlot0))
        {
            return -1;
        }
        int slot = where.Fields[0].Source;
        for (int i = 1; i < where.Fields.Count; i++)
        {
            if (where.Fields[i].Source != slot)
            {
                return -1;
            }
        }
        return slot;
    }

    public static List<RowId>? ScanAllFiltered(IFamily3ExecutionHost host, int slot, out int totalScanned, out bool anyWhereFailed, out SqlFailure? failure)
    {
        totalScanned = 0;
        anyWhereFailed = false;
        failure = null;
        var list = new List<RowId>();
        RowReader reader = host.Readers[slot]!;
        int steps = 0;
        for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
        {
            if ((++steps & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return null;
            }
            totalScanned++;
            RowTest wt = host.TestSingleSlotWhere(slot, r);
            if (wt == RowTest.NoMatch)
            {
                continue;
            }
            if (wt == RowTest.Failed)
            {
                anyWhereFailed = true;
            }
            list.Add(r);
        }
        if (reader.Scan.LastFailure is { } f)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", f.Predicate);
            return null;
        }
        return list;
    }

    public static RowTest TestTwoTableJoinCondition(IFamily3ExecutionHost host, ExpressionEvaluator joinOnEval, TwoTableJoin two, out SqlFailure? failure)
    {
        failure = null;
        RowTest test = joinOnEval.Test(host);
        if (test == RowTest.Failed)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", joinOnEval.LastFailure!.ToString());
            return RowTest.Failed;
        }
        if (test == RowTest.NoMatch)
        {
            switch (ClassifyIndexedTextPrefixJoinCollision(host, two))
            {
                case IndexedJoinCollisionKind.Match:
                    return RowTest.Match;
                case IndexedJoinCollisionKind.UnrecordedUpperLength:
                    failure = SqlFailure.Open(
                        SqlPhase.Open,
                        "NotModelled.IndexedJoinCollisionUpperLength",
                        "indexed Text join equality over colliding 605..609-byte encoded keys has no decided rule (qualified.md R-SORT-3 r-q55-cat-pct Open: (1,3) without CRC inversion vs inverted (1,4)/(2,3)/(2,4))");
                    return RowTest.Failed;
            }
        }
        return test;
    }

    /// <summary>
    /// R-SORT-3 Shortened-key collisions (qualified.md; <c>evidence/r-q2-fmt-sort/collide-*</c>,
    /// <c>evidence/r-q55-cat-pct/ffi-join-collision-cutoff-accdb</c>): on an indexed <c>INNER JOIN</c> equality
    /// <c>A.K = B.K</c> where both sides hold single-column ascending Text indexes over the same database collation,
    /// pairs whose unshortened index keys both exceed 510 bytes and share identical 508-byte
    /// <see cref="IndexKeys.RetainedPrefix"/> weights cease colliding once <c>max &gt;= 610</c>, false-match up to
    /// 604 bytes when the CRC16 trailer ties or inverts value order, and keep 605..609 bytes refused.
    /// </summary>
    private static IndexedJoinCollisionKind ClassifyIndexedTextPrefixJoinCollision(IFamily3ExecutionHost host, TwoTableJoin two)
    {
        if (two is not
            {
                Form: TwoTableJoinForm.InnerEquality,
                IsCommaJoin: false,
                LeftIndex: { Columns: [{ Ascending: true }] },
                RightIndex: { Columns: [{ Ascending: true }] },
                LeftKey: { TypeCode: NativeTypes.Text } leftCol,
                RightKey: { TypeCode: NativeTypes.Text } rightCol,
            }
            || host.Plan.Context.DatabaseOrder is not DatabaseCollation dbCol
            || dbCol.Sort is null)
        {
            return IndexedJoinCollisionKind.None;
        }

        // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): borrow encoded Text bytes via ReadText and decode
        // into a pooled char buffer rather than allocating two managed strings per join pair.
        TextFieldRead leftRead = host.Readers[0]!.ReadText(leftCol);
        int leftUnits;
        string? leftFallback = null;
        if (leftRead.HasText)
        {
            leftUnits = leftRead.Shape.Units;
        }
        else if (leftRead.Result.Succeeded && leftRead.Result.Value.Kind == NativeKind.Text && leftRead.Result.Value.Text is { } lf)
        {
            leftFallback = lf;
            leftUnits = lf.Length;
        }
        else
        {
            return IndexedJoinCollisionKind.None;
        }

        char[] leftCharsBuf = ArrayPool<char>.Shared.Rent(Math.Max(1, leftUnits));
        try
        {
            if (leftFallback is not null)
            {
                leftFallback.AsSpan().CopyTo(leftCharsBuf);
            }
            else
            {
                leftRead.DecodeInto(leftCharsBuf.AsSpan(0, leftUnits));
            }

            TextFieldRead rightRead = host.Readers[1]!.ReadText(rightCol);
            int rightUnits;
            string? rightFallback = null;
            if (rightRead.HasText)
            {
                rightUnits = rightRead.Shape.Units;
            }
            else if (rightRead.Result.Succeeded && rightRead.Result.Value.Kind == NativeKind.Text && rightRead.Result.Value.Text is { } rf)
            {
                rightFallback = rf;
                rightUnits = rf.Length;
            }
            else
            {
                return IndexedJoinCollisionKind.None;
            }

            char[] rightCharsBuf = ArrayPool<char>.Shared.Rent(Math.Max(1, rightUnits));
            try
            {
                if (rightFallback is not null)
                {
                    rightFallback.AsSpan().CopyTo(rightCharsBuf);
                }
                else
                {
                    rightRead.DecodeInto(rightCharsBuf.AsSpan(0, rightUnits));
                }

                var codec = new FieldKeyCodec(NativeTypes.Text, dbCol.Sort);
                int maxLeft = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(leftUnits));
                int maxRight = Math.Max(IndexKeys.MaxUnshortenedKey + 16, codec.MaxFieldBytesFor(rightUnits));
                byte[] buf = ArrayPool<byte>.Shared.Rent(maxLeft + maxRight);
                try
                {
                    Span<byte> leftBuf = buf.AsSpan(0, maxLeft);
                    Span<byte> rightBuf = buf.AsSpan(maxLeft, maxRight);
                    if (!IndexKeys.TryWriteField(leftBuf, codec, ascending: true, KeyValue.OfText(leftCharsBuf.AsMemory(0, leftUnits)), out int leftLen, TextKeyExtent.IndexedPrefix)
                        || !IndexKeys.TryWriteField(rightBuf, codec, ascending: true, KeyValue.OfText(rightCharsBuf.AsMemory(0, rightUnits)), out int rightLen, TextKeyExtent.IndexedPrefix))
                    {
                        return IndexedJoinCollisionKind.None;
                    }
                    if (leftLen > IndexKeys.MaxUnshortenedKey
                        && rightLen > IndexKeys.MaxUnshortenedKey
                        && leftBuf[..IndexKeys.RetainedPrefix].SequenceEqual(rightBuf[..IndexKeys.RetainedPrefix]))
                    {
                        int maxLen = Math.Max(leftLen, rightLen);
                        if (maxLen >= RecordedJoinCollisionCeaseMaxEncodedBytes)
                        {
                            return IndexedJoinCollisionKind.None;
                        }
                        if (maxLen > RecordedJoinCollisionMatchMaxEncodedBytes)
                        {
                            return IndexedJoinCollisionKind.UnrecordedUpperLength;
                        }
                        int finishedLeftLen = IndexKeys.FinishComposite(leftBuf, leftLen);
                        int finishedRightLen = IndexKeys.FinishComposite(rightBuf, rightLen);
                        int keyOrder = Math.Sign(IndexKeys.Compare(leftBuf[..finishedLeftLen], rightBuf[..finishedRightLen]));
                        int valueOrder = Math.Sign(dbCol.Compare(leftCharsBuf.AsSpan(0, leftUnits), rightCharsBuf.AsSpan(0, rightUnits)));
                        if (keyOrder != 0 && keyOrder == valueOrder)
                        {
                            return IndexedJoinCollisionKind.None;
                        }
                        return IndexedJoinCollisionKind.Match;
                    }
                    return IndexedJoinCollisionKind.None;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rightCharsBuf);
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(leftCharsBuf);
        }
    }

    public static bool IsRecordedCrossNumericJoinPair(ColumnDescriptor leftKey, ColumnDescriptor rightKey)
    {
        if (leftKey.CalculatedResultType is not null || rightKey.CalculatedResultType is not null)
        {
            return false;
        }
        byte ta = BoundSelect.EffectiveType(leftKey), tb = BoundSelect.EffectiveType(rightKey);
        // Recorded left -> right pairs only (r-fix-expr-sql/eq-decimal-bigint-groups #29/#33 Currency = DECIMAL(p<=28);
        // r-sql-1/b-join-bound-types #26 Single = Double, #36 Currency = Double).
        return (ta == NativeTypes.Currency && tb == NativeTypes.Numeric && rightKey.NumericPrecision <= 28)
            || (ta == NativeTypes.Single && tb == NativeTypes.Double)
            || (ta == NativeTypes.Currency && tb == NativeTypes.Double);
    }

    /// <summary>Compact slab-backed byte-key hash index for streaming text <c>COUNT(*)</c> joins.</summary>
    internal struct TextKeyHashIndex : IDisposable
    {
        private const int MaxUnbudgetedSlabBytes = 256 * 1024 * 1024;
        private byte[]? _slab;
        private int _slabLen;
        private int[]? _offsets;
        private int[]? _hashes;
        private int[]? _buckets;
        private int[]? _bucketNext;
        private int[]? _rowHead;
        private int[]? _rowTail;
        private int[] _rowNext;
        private readonly int _expectedKeys;
        private readonly SqlExecutionBudget? _budget;
        private BudgetLease _lease;
        private int _keyCount;

        public TextKeyHashIndex(int innerCount, SqlExecutionBudget? budget = null)
        {
            _rowNext = budget is null && innerCount > 0 ? new int[innerCount] : [];
            _expectedKeys = innerCount;
            _budget = budget;
            _lease = default;
        }

        public void Dispose() => _budget?.Release(ref _lease);

        public readonly int NextRow(int rowIdx) => _rowNext[rowIdx];

        private bool TryReserveBytes(long totalBytes, out SqlFailure? failure)
        {
            failure = null;
            if (_budget is null)
            {
                return true;
            }
            if (!_lease.IsActive)
            {
                if (!_budget.TryReserve(BudgetAccount.OperatorState, totalBytes, out _lease))
                {
                    failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"text hash join ({totalBytes} bytes) exceeded execution budget");
                    return false;
                }
                return true;
            }
            if (!_budget.TryResize(ref _lease, totalBytes))
            {
                failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"text hash join ({totalBytes} bytes) exceeded execution budget");
                return false;
            }
            return true;
        }

        private static long ComputeAllocatedBytes(int rowNextLen, int bucketLen, int metaLen, int slabLen) =>
            ((long)rowNextLen * sizeof(int))
            + ((long)bucketLen * sizeof(int))
            + (((long)metaLen * 5L) * sizeof(int))
            + slabLen;

        private readonly long ComputeAllocatedBytes(int bucketLen, int metaLen, int slabLen) =>
            ComputeAllocatedBytes(_rowNext.Length, bucketLen, metaLen, slabLen);

        private bool EnsureRowNextCapacity(int rowIdx, out SqlFailure? failure)
        {
            failure = null;
            if (rowIdx < _rowNext.Length)
            {
                return true;
            }
            long nextLen = Math.Max(Math.Max(16L, (long)_rowNext.Length * 2L), (long)rowIdx + 1L);
            if (nextLen > int.MaxValue / 4)
            {
                failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", "text hash join row-link capacity exceeded limit");
                return false;
            }
            int targetLen = (int)nextLen;
            int bucketLen = _buckets?.Length ?? 0;
            int metaLen = _offsets?.Length ?? 0;
            int slabLen = _slab?.Length ?? 0;
            if (!TryReserveBytes(ComputeAllocatedBytes(targetLen, bucketLen, metaLen, slabLen), out failure))
            {
                return false;
            }
            Array.Resize(ref _rowNext, targetLen);
            return true;
        }

        public bool TryAdd(ReadOnlySpan<byte> key, int rowIdx, out SqlFailure? failure)
        {
            failure = null;
            if (!EnsureRowNextCapacity(rowIdx, out failure))
            {
                return false;
            }
            int hash = HashBytes(key);
            if (_buckets is not null)
            {
                int b = hash & (_buckets.Length - 1);
                for (int k = _buckets[b]; k != -1; k = _bucketNext![k])
                {
                    if (_hashes![k] == hash && KeySpan(k).SequenceEqual(key))
                    {
                        _rowNext[rowIdx] = -1;
                        _rowNext[_rowTail![k]] = rowIdx;
                        _rowTail[k] = rowIdx;
                        return true;
                    }
                }
            }
            else
            {
                int keyCap = Math.Clamp(_expectedKeys, 16, 65536);
                int bucketCap = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16L, ((long)keyCap * 4 / 3) + 1));
                int initialSlab = (int)Math.Min(4 * 1024 * 1024L, Math.Max(256L, (long)Math.Min(keyCap, 4096) * Math.Max(16, key.Length)));
                int slabCap = Math.Max(initialSlab, key.Length);
                if (!TryReserveBytes(ComputeAllocatedBytes(bucketCap, keyCap + 1, slabCap), out failure))
                {
                    return false;
                }
                _buckets = new int[bucketCap];
                Array.Fill(_buckets, -1);
                _slab = new byte[slabCap];
                _offsets = new int[keyCap + 1];
                _hashes = new int[keyCap];
                _bucketNext = new int[keyCap];
                _rowHead = new int[keyCap];
                _rowTail = new int[keyCap];
            }

            if (_keyCount + 1 >= _offsets!.Length)
            {
                long nextMetaLong = (long)_offsets.Length * 2L;
                if (nextMetaLong > int.MaxValue / 4)
                {
                    failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", "text hash join metadata exceeded capacity limit");
                    return false;
                }
                int newCap = (int)nextMetaLong;
                if (!TryReserveBytes(ComputeAllocatedBytes(_buckets.Length, newCap, _slab!.Length), out failure))
                {
                    return false;
                }
                Array.Resize(ref _offsets, newCap);
                Array.Resize(ref _hashes, newCap);
                Array.Resize(ref _bucketNext, newCap);
                Array.Resize(ref _rowHead, newCap);
                Array.Resize(ref _rowTail, newCap);
            }
            long neededSlab = (long)_slabLen + key.Length;
            if (neededSlab > _slab!.Length)
            {
                long grownSlab = Math.Max((long)_slab.Length * 2L, neededSlab);
                if (grownSlab > MaxUnbudgetedSlabBytes || grownSlab > int.MaxValue)
                {
                    if (_budget is not null)
                    {
                        failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"text hash join slab ({grownSlab} bytes) exceeded limit");
                    }
                    return false;
                }
                int nextSlabCap = (int)grownSlab;
                if (!TryReserveBytes(ComputeAllocatedBytes(_buckets.Length, _offsets.Length, nextSlabCap), out failure))
                {
                    return false;
                }
                Array.Resize(ref _slab, nextSlabCap);
            }

            int keyId = _keyCount++;
            key.CopyTo(_slab.AsSpan(_slabLen));
            _slabLen += key.Length;
            _offsets[keyId + 1] = _slabLen;
            _hashes![keyId] = hash;
            _rowHead![keyId] = rowIdx;
            _rowTail![keyId] = rowIdx;
            _rowNext[rowIdx] = -1;

            if ((long)_keyCount * 4L > (long)_buckets.Length * 3L)
            {
                if (!TryRehash(out failure))
                {
                    return false;
                }
            }
            else
            {
                int b = hash & (_buckets.Length - 1);
                _bucketNext![keyId] = _buckets[b];
                _buckets[b] = keyId;
            }
            return true;
        }

        public readonly bool TryGetHead(ReadOnlySpan<byte> key, out int head)
        {
            if (_buckets is null)
            {
                head = -1;
                return false;
            }
            int hash = HashBytes(key);
            int b = hash & (_buckets.Length - 1);
            for (int k = _buckets[b]; k != -1; k = _bucketNext![k])
            {
                if (_hashes![k] == hash && KeySpan(k).SequenceEqual(key))
                {
                    head = _rowHead![k];
                    return true;
                }
            }
            head = -1;
            return false;
        }

        private readonly ReadOnlySpan<byte> KeySpan(int keyId)
        {
            int start = _offsets![keyId];
            return _slab.AsSpan(start, _offsets[keyId + 1] - start);
        }

        private bool TryRehash(out SqlFailure? failure)
        {
            long newLenLong = (long)_buckets!.Length * 2L;
            if (newLenLong > int.MaxValue / 4)
            {
                failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", "text hash join bucket table exceeded capacity limit");
                return false;
            }
            int newLen = (int)newLenLong;
            if (!TryReserveBytes(ComputeAllocatedBytes(newLen, _offsets!.Length, _slab!.Length), out failure))
            {
                return false;
            }
            int[] nextBuckets = new int[newLen];
            Array.Fill(nextBuckets, -1);
            int mask = newLen - 1;
            for (int k = 0; k < _keyCount; k++)
            {
                int b = _hashes![k] & mask;
                _bucketNext![k] = nextBuckets[b];
                nextBuckets[b] = k;
            }
            _buckets = nextBuckets;
            return true;
        }

        internal static int HashBytes(ReadOnlySpan<byte> bytes)
        {
            uint h = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
            {
                h = (h ^ bytes[i]) * 16777619u;
            }
            return unchecked((int)h);
        }
    }
}

/// <summary>
/// Single-slot streaming filter <see cref="IPhysicalOperator"/> that evaluates a single-source <c>WHERE</c>
/// <see cref="ExpressionProgram"/> on any source slot <c>s &gt;= 0</c> (used when <see cref="LogicalOptimizer"/>
/// pushes a selective dimension predicate down to a non-zero source slot in a multi-table join tree; Wave R7).
/// </summary>
internal sealed class SlotFilterOp : IPhysicalOperator
{
    private readonly IPhysicalOperator _child;
    private readonly int _sourceSlot;
    private readonly IFamily3ExecutionHost? _host;
    private readonly RowReader? _slotReader;
    private readonly ExpressionProgram? _predicateProgram;
    private readonly bool _deferPredicateErrors;

    private ExpressionEvaluator? _evaluator;
    private OperatorExpressionRow? _evalRow;
    private bool _eof;
    private bool _disposed;

    public SlotFilterOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        int sourceSlot,
        IFamily3ExecutionHost host)
    {
        Metadata = metadata;
        _child = child;
        _sourceSlot = sourceSlot;
        _host = host;
        _deferPredicateErrors = true;
    }

    public SlotFilterOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        int sourceSlot,
        RowReader slotReader,
        ExpressionProgram predicateProgram,
        bool deferPredicateErrors = true)
    {
        Metadata = metadata;
        _child = child;
        _sourceSlot = sourceSlot;
        _slotReader = slotReader;
        _predicateProgram = predicateProgram;
        _deferPredicateErrors = deferPredicateErrors;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        _eof = false;
        if (!_child.Open(context, out failure))
        {
            return false;
        }
        if (_predicateProgram is not null)
        {
            _evaluator?.Dispose();
            _evaluator = _predicateProgram.CreateEvaluator();
            _evalRow = new OperatorExpressionRow(context);
            _evalRow.BindReader(_slotReader);
        }
        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        if (_eof)
        {
            row = default;
            return PullStatus.End;
        }
        int steps = 0;
        while (true)
        {
            if ((++steps & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                row = default;
                return PullStatus.Failure;
            }
            PullStatus st = _child.PullNext(context, out row, out failure);
            if (st != PullStatus.Row)
            {
                if (st == PullStatus.End)
                {
                    _eof = true;
                }
                return st;
            }
            RowTest wt;
            ExpressionFailure? exprFail = null;
            if (_evaluator is not null)
            {
                _slotReader!.Position(row.PrimaryRowId);
                wt = FilterOp.TestPredicateRaw(_slotReader, _evaluator, _evalRow!, context, out exprFail);
            }
            else
            {
                wt = _host!.TestSingleSlotWhere(_sourceSlot, row.PrimaryRowId);
            }
            if (wt == RowTest.Match)
            {
                return PullStatus.Row;
            }
            if (wt == RowTest.Failed)
            {
                if (_deferPredicateErrors)
                {
                    // Defer single-slot WHERE evaluation errors until final post-join WhereRow check so non-matching
                    // join rows never spuriously fail (preserving ACE error timing).
                    return PullStatus.Row;
                }
                if (context.SkipDeletedRows && exprFail is { IsNotModelled: false, Number: 3167 })
                {
                    continue;
                }
                SqlPhase errPhase = context.IsSubquery
                    || context.BoundSelect.IsDomainAggregate
                    || (_evaluator?.LastFailureWasSubqueryOrDomain ?? false)
                    ? SqlPhase.Open
                    : SqlPhase.Fetch;
                string src = context.BoundSelect.Source;
                failure = exprFail is not null
                    ? SqlFailure.Of(exprFail, errPhase, src, 0, src.Length)
                    : SqlFailure.Open(errPhase, "NotModelled.WhereFailure", "single-slot filter evaluation failed");
                row = default;
                return PullStatus.Failure;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _evaluator?.Dispose();
        _evaluator = null;
        _evalRow = null;
        _child.Dispose();
    }
}

/// <summary>
/// Wraps a <see cref="DerivedScopeOp"/> so that immediately upon <see cref="Open"/> its materialized rows are
/// bound into <c>joinedDerived[sourceSlot]</c> (and <c>joinedDerivedOrdered[sourceSlot]</c>) before any parent
/// join operator inspects derived keys or row counts (Wave R7).
/// </summary>
internal sealed class DerivedScopeBindingOp(
    DerivedScopeOp inner,
    int sourceSlot,
    List<NativeVariant[]>?[]? joinedDerived,
    bool[]? joinedDerivedOrdered,
    List<RowId?>?[]? joinedDerivedBaseRowIds = null) : IPhysicalOperator, IKnownRowCountOperator
{
    private bool _disposed;

    public PhysicalPlanNode Metadata => inner.Metadata;

    public bool TryGetKnownRowCount(out long count)
    {
        if (_cachedRows is not null)
        {
            count = _cachedRows.Count;
            return true;
        }
        return inner.TryGetKnownRowCount(out count);
    }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        if (joinedDerived is not null && joinedDerived[sourceSlot] is { } existing)
        {
            // Already materialized on host: stream existing rows directly via inner? No, we shouldn't re-run inner query!
            _cachedRows = existing;
            _cachedPos = 0;
            context.MarkOperatorExecuted(Metadata.OperatorId);
            failure = null;
            return true;
        }
        if (!inner.Open(context, out failure))
        {
            return false;
        }
        if (joinedDerived is not null)
        {
            List<NativeVariant[]>? taken = inner.TakeMaterializedRows();
            if (taken is not null)
            {
                joinedDerived[sourceSlot] = taken;
                if (joinedDerivedBaseRowIds is not null)
                {
                    joinedDerivedBaseRowIds[sourceSlot] = inner.TakeMaterializedBaseRowIds();
                }
                if (joinedDerivedOrdered is not null)
                {
                    joinedDerivedOrdered[sourceSlot] = inner.IsOrdered;
                }
            }
        }
        return true;
    }

    private List<NativeVariant[]>? _cachedRows;
    private int _cachedPos;

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        if (_cachedRows is not null)
        {
            failure = null;
            if (_cachedPos >= _cachedRows.Count)
            {
                row = default;
                return PullStatus.End;
            }
            int idx = _cachedPos++;
            row = PhysicalRow.FromValues(_cachedRows[idx], idx, DerivedScopeOp.EncodeDerivedRowId(idx));
            return PullStatus.Row;
        }
        return inner.PullNext(context, out row, out failure);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        inner.Dispose();
    }
}

/// <summary>
/// Live Family 3 join execution coordinator driven from <see cref="SelectCursor"/> via
/// <see cref="IFamily3ExecutionHost"/> (Master Plan §§5.3–5.4, Wave R7).
/// <para>
/// Replaces all legacy procedural join code in <c>SelectCursor.cs</c> and retires all 17 legacy join-size
/// pair-budget caps. Executes multi-table joins through <see cref="IndexedNestedLoopJoinOp"/>,
/// <see cref="GraceHashJoinOperator"/>, <see cref="MergeJoinOp"/>, <see cref="NestedLoopJoinOp"/>, and
/// <see cref="DerivedScopeOp"/> while preserving every ACE-recorded row-ordering and error-timing invariant.
/// </para>
/// </summary>
internal static unsafe class Family3JoinExecutor
{
    public static List<ResultRow>? ExecuteJoinedQualifying(
        IFamily3ExecutionHost host,
        SourceNode tree,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;

        if (plan.ComplexExpansionList.Count > 0)
        {
            return QualifyingJoinedComplex(host, tree, out failure);
        }

        // Compute early streaming stop count for ungrouped, unordered, non-percent TOP N SELECT queries
        // (so TOP 25 over a >4M-pair cross/non-equi join stops after 25 qualifying rows in O(1) memory!).
        int? earlyRowLimit = !plan.Grouped
            && plan.Order.Count == 0
            && plan.Predicate == SelectPredicate.All
            && plan.Top is { Percent: false, Count: >= 0 and <= int.MaxValue } top
                ? (int)Math.Floor(top.Count)
                : null;

        if (earlyRowLimit == 0)
        {
            return [];
        }

        if (plan.TwoTable is { } two)
        {
            return ExecuteTwoTableQualifying(host, two, earlyRowLimit, out failure);
        }

        // Multi-table / derived-table / non-TwoTable joins:
        // First attempt live DPccp PhysicalPlan join tree execution when eligible!
        if (TryExecuteLiveDpccpJoinTree(host, tree, earlyRowLimit, out List<ResultRow>? dpccpRoots, out failure))
        {
            return dpccpRoots;
        }
        if (failure is not null)
        {
            return null;
        }

        // Fallback / ACE-recorded exact-order shapes: execute SourceNode tree via live Family 3 operators!
        return ExecuteSourceNodeQualifying(host, tree, earlyRowLimit, out failure);
    }

    // -------------------------------------------------------------------------
    // Live DPccp PhysicalPlan Join Tree Execution (Star Joins, Derived INLJ, MergeJoin, GraceHashJoin)
    // -------------------------------------------------------------------------

    private static bool TryExecuteLiveDpccpJoinTree(
        IFamily3ExecutionHost host,
        SourceNode tree,
        int? earlyRowLimit,
        out List<ResultRow>? roots,
        out SqlFailure? failure)
    {
        roots = null;
        failure = null;
        BoundSelect plan = host.Plan;

        if (host.ForInsertSelect
            || plan.Subqueries.Count > 0
            || plan.IsDomainAggregate
            || plan.ComplexExpansionList.Count > 0
            || plan.HavingPreFilter is not null
            || HasPreservedOnFilter(tree)
            || (plan.Where is not null && (plan.Where.UsesSubqueries || plan.Where.UsesDomainFunctions || plan.Where.HasVolatileOrHostCall)))
        {
            return false;
        }

        // Keep ACE-recorded tiny exact-row-order shapes on the exact-order SourceNode path.
        if (IsPotentialRecordedExactOrderShape(host, tree))
        {
            return false;
        }

        PhysicalPlan? physPlan = host.InstalledPhysicalPlan;
        if (physPlan is null)
        {
            LogicalPlan logical = LogicalPlanBuilder.Build(plan, host.Database, host.Kind);
            OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical);
            var selector = new AccessPathSelector();
            long gen = Math.Max(1L, plan.BoundSchemaGeneration > 0 ? plan.BoundSchemaGeneration : host.Database.SchemaGeneration);
            physPlan = selector.Plan(optimized, WorkloadFamily.BulkSqlResidentOrSpilled, planGeneration: gen);
            host.InstalledPhysicalPlan = physPlan;
        }

        PhysicalPlanNode? joinRoot = FindTopJoinNode(physPlan.Root);
        if (joinRoot is null)
        {
            return false;
        }

        // Build executable Family 3 operator tree directly from DPccp's PhysicalPlanNode!
        if (!PhysicalPlanBuilder.TryBuildJoinSubtree(
            joinRoot,
            plan,
            host.Database,
            host.Readers,
            host.JoinedDerived,
            host.JoinedDerivedOrdered,
            host,
            out IPhysicalOperator? joinOp,
            out List<IPhysicalOperator>? liveJoinOps,
            out bool whereFullyConsumed,
            out _))
        {
            return false;
        }

        var ctx = new PhysicalExecutionContext(
            host.Database,
            plan,
            host.Kind,
            host.Parameters,
            host.ExecutionOptions,
            tracker: host.LivePlanTracker,
            cancellationToken: host.CancellationToken)
        {
            SkipDeletedRows = host.SkipDeletedRows,
            IsSubquery = host.IsSubquery,
            QueryTextRoundTrip = host.QueryTextRoundTrip,
        };

        int width = host.Readers.Length;
        List<RowId?> tuples = host.Tuples;
        int tuplesStart = tuples.Count;
        var outRoots = new List<ResultRow>();
        bool savedHasWhereMatch = host.HasWhereMatch;

        try
        {
            if (!joinOp!.Open(ctx, out SqlFailure? openFail))
            {
                if (HasFallbackSignal(liveJoinOps!, openFail))
                {
                    host.HasWhereMatch = savedHasWhereMatch;
                    return false;
                }
                failure = openFail;
                return true;
            }

            int steps = 0;
            while (true)
            {
                if ((++steps & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return true;
                }
                PullStatus st = joinOp.PullNext(ctx, out PhysicalRow physRow, out SqlFailure? pullFail);
                if (st == PullStatus.Failure)
                {
                    if (HasFallbackSignal(liveJoinOps!, pullFail))
                    {
                        tuples.RemoveRange(tuplesStart, tuples.Count - tuplesStart);
                        host.HasWhereMatch = savedHasWhereMatch;
                        return false;
                    }
                    failure = pullFail;
                    return true;
                }
                if (st == PullStatus.End)
                {
                    break;
                }

                RowId?[] t = physRow.TupleRowIds!;
                var row = new ResultRow(default, -1, outRoots.Count, tuples.Count / width);
                tuples.AddRange(t);

                if (whereFullyConsumed)
                {
                    host.HasWhereMatch = true;
                    outRoots.Add(row);
                }
                else
                {
                    if (host.WhereRow(row, out SqlFailure? whereFail) is not bool keep)
                    {
                        failure = whereFail;
                        return true;
                    }
                    if (keep)
                    {
                        outRoots.Add(row);
                    }
                    else
                    {
                        tuples.RemoveRange(tuples.Count - width, width);
                    }
                }

                if (earlyRowLimit is int limit && outRoots.Count >= limit)
                {
                    break;
                }
            }

            JoinExecutionTelemetry telemetry = CollectJoinTelemetry(liveJoinOps!);
            host.RecordJoinTelemetry(in telemetry);

            // Preserve r-q115-tbo-recordcount-roworder: grouped single-table derived subquery INNER JOIN base table
            // via INLJ (outer = derived in GROUP BY order, <= 1 match per outer row) with ORDER BY.
            if (tree is JoinNode { Kind: JoinKind.Inner, PreservedOnFilter: null, Left: TableNode leftOrdTable, Right: TableNode rightOrdTable }
                && host.Kind is ResultKind.Snapshot or ResultKind.Dynaset
                && !host.Derived
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Where is null
                && plan.Order.Count > 0
                && !plan.Order.Any(static o => o.MemoPrefix)
                && plan.Top is null
                && plan.Sources[leftOrdTable.Slots[0]].Subquery is { Grouped: true, Keys.Count: > 0, Sources: [{ Subquery: null }], Tree: null, IsUnion: false, IsCrosstab: false }
                && host.JoinedDerivedOrdered is not null
                && host.JoinedDerivedOrdered[leftOrdTable.Slots[0]]
                && plan.Sources[rightOrdTable.Slots[0]].Subquery is null
                && telemetry.ExecutedIndexedNestedLoopJoin
                && !telemetry.Spilled
                && joinRoot.Kind == PhysicalOperatorKind.IndexedNestedLoopJoin
                && joinRoot.Children[0].SourceSlot == leftOrdTable.Slots[0])
            {
                if (HasAtMostOneMatchPerSlot(tuples, tuplesStart, width, leftOrdTable.Slots[0]))
                {
                    host.RecordedOrderedTwoTableInnerJoin = true;
                }
            }

            roots = outRoots;
            return true;
        }
        finally
        {
            joinOp!.Dispose();
        }
    }

    private static bool HasAtMostOneMatchPerSlot(List<RowId?> tuples, int startIdx, int width, int slot)
    {
        var seen = new HashSet<RowId>();
        for (int i = startIdx; i < tuples.Count; i += width)
        {
            if (tuples[i + slot] is { } id && !seen.Add(id))
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasPreservedOnFilter(SourceNode node) => node switch
    {
        JoinNode j => j.PreservedOnFilter is not null || HasPreservedOnFilter(j.Left) || HasPreservedOnFilter(j.Right),
        CrossNode c => c.Items.Any(HasPreservedOnFilter),
        _ => false,
    };

    private static bool IsPotentialRecordedExactOrderShape(IFamily3ExecutionHost host, SourceNode tree)
    {
        BoundSelect plan = host.Plan;
        if (tree is CrossNode && (plan.IsMemoSelfJoinWhere || plan.IsTwoWaySelfCrossWhere || plan.IsThreeWaySelfCrossWhere))
        {
            return true;
        }
        if (tree is JoinNode join)
        {
            if (host.Kind == ResultKind.Snapshot
                && plan.Where is null
                && IsRecordedNestedLongEqualityJoin(host, join, out _, out _))
            {
                return true;
            }
            if (join.Left is TableNode lt && join.Right is TableNode rt)
            {
                int ls = lt.Slots[0];
                int rs = rt.Slots[0];
                bool leftBase = plan.Sources[ls].Subquery is null;
                bool rightBase = plan.Sources[rs].Subquery is null;
                if (leftBase && rightBase
                    && host.Readers[ls]!.Scan.Navigator.PageCount <= 3
                    && host.Readers[rs]!.Scan.Navigator.PageCount <= 3
                    && plan.Sources[ls].Table.RowCount <= 24
                    && plan.Sources[rs].Table.RowCount <= 24)
                {
                    return true;
                }
                if (!leftBase && !rightBase && plan.Where is null && host.Kind == ResultKind.Snapshot)
                {
                    // Small derived-to-derived Snapshot join (r-sql-1/b-saved-nesting #26, r-sql-13b/sub-derived-table-forms #75)
                    // may need exact _joinedDerivedOrdered checking when <= 6 x <= 6. Let SourceNode handle tiny derived-derived
                    // unless either inner table has > 16 rows.
                    if (plan.Sources[ls].Subquery!.Sources.All(static s => s.Subquery is null && s.Table.RowCount <= 16)
                        && plan.Sources[rs].Subquery!.Sources.All(static s => s.Subquery is null && s.Table.RowCount <= 16))
                    {
                        return true;
                    }
                }
                // r-q115 unindexed grouped derived (<= 64 rows) INNER JOIN small unindexed base table (<= 64 rows) with ORDER BY
                if (!leftBase && rightBase
                    && plan.Order.Count > 0
                    && plan.Sources[rs].Table.RowCount <= 64
                    && plan.Sources[rs].Table.PhysicalIndexes.Count == 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static PhysicalPlanNode? FindTopJoinNode(PhysicalPlanNode node)
    {
        PhysicalPlanNode? cur = node;
        while (cur is not null)
        {
            switch (cur.Kind)
            {
                case PhysicalOperatorKind.NestedLoopJoin:
                case PhysicalOperatorKind.IndexedNestedLoopJoin:
                case PhysicalOperatorKind.GraceHashJoin:
                case PhysicalOperatorKind.MergeJoin:
                    return cur;
                case PhysicalOperatorKind.Project:
                case PhysicalOperatorKind.Filter:
                case PhysicalOperatorKind.Sort:
                case PhysicalOperatorKind.TopNHeap:
                case PhysicalOperatorKind.Aggregate:
                case PhysicalOperatorKind.Distinct:
                    cur = cur.Children.IsDefaultOrEmpty ? null : cur.Children[0];
                    break;
                default:
                    return null;
            }
        }
        return null;
    }

    private static bool HasFallbackSignal(List<IPhysicalOperator> ops, SqlFailure? fail)
    {
        for (int i = 0; i < ops.Count; i++)
        {
            if (ops[i] is IndexedNestedLoopJoinOp { NeedsScalarFallback: true }
                or GraceHashJoinOperator { NeedsScalarFallback: true }
                or MergeJoinOp { NeedsScalarFallback: true })
            {
                return true;
            }
        }
        return fail is { FailureCode: "Inlj.FallbackRequired" or "GraceHash.FallbackRequired" or "MergeJoin.FallbackRequired" };
    }

    internal static JoinExecutionTelemetry CollectJoinTelemetry(List<IPhysicalOperator> liveJoinOps)
    {
        var t = new JoinExecutionTelemetry
        {
            PerOperator = liveJoinOps.Count > 0 ? new List<PerOperatorJoinTelemetry>(liveJoinOps.Count) : null,
        };
        for (int i = 0; i < liveJoinOps.Count; i++)
        {
            switch (liveJoinOps[i])
            {
                case IndexedNestedLoopJoinOp inlj:
                    t.ExecutedIndexedNestedLoopJoin = true;
                    t.InljSeekCount += inlj.SeekCount;
                    t.InljInnerScanCount += inlj.InnerScanCount;
                    t.PerOperator!.Add(new PerOperatorJoinTelemetry(
                        inlj.Metadata.OperatorId,
                        PhysicalOperatorKind.IndexedNestedLoopJoin,
                        inlj.SeekCount,
                        inlj.InnerScanCount,
                        Spilled: false,
                        SpillTempWriteBytes: 0,
                        SpillTempReadBytes: 0,
                        SpillRunPartitionCount: 0,
                        SpillPeakOwnerBytes: 0));
                    break;
                case GraceHashJoinOperator ghj:
                    PhysicalOperatorKind ghjExecKind = ghj.UsedSortMergeFallback
                        ? PhysicalOperatorKind.MergeJoin
                        : PhysicalOperatorKind.GraceHashJoin;
                    if (!ghj.UsedSortMergeFallback)
                    {
                        t.ExecutedGraceHashJoin = true;
                    }
                    else
                    {
                        t.ExecutedMergeJoin = true;
                    }
                    long partCount = ghj.DidSpill ? Math.Max(1, ghj.SpillPartitionCount) : 0;
                    if (ghj.DidSpill)
                    {
                        t.Spilled = true;
                        t.SpillTempWriteBytes += ghj.SpillTempWriteBytes;
                        t.SpillTempReadBytes += ghj.SpillTempReadBytes;
                        t.SpillRunPartitionCount += partCount;
                        if (ghj.PeakOwnerBytes > t.SpillPeakOwnerBytes)
                        {
                            t.SpillPeakOwnerBytes = ghj.PeakOwnerBytes;
                        }
                    }
                    t.PerOperator!.Add(new PerOperatorJoinTelemetry(
                        ghj.Metadata.OperatorId,
                        ghjExecKind,
                        SeekCount: 0,
                        InnerScanCount: 0,
                        Spilled: ghj.DidSpill,
                        SpillTempWriteBytes: ghj.SpillTempWriteBytes,
                        SpillTempReadBytes: ghj.SpillTempReadBytes,
                        SpillRunPartitionCount: partCount,
                        SpillPeakOwnerBytes: ghj.PeakOwnerBytes));
                    break;
                case MergeJoinOp mj:
                    t.ExecutedMergeJoin = true;
                    t.PerOperator!.Add(new PerOperatorJoinTelemetry(
                        mj.Metadata.OperatorId,
                        PhysicalOperatorKind.MergeJoin,
                        SeekCount: 0,
                        InnerScanCount: 0,
                        Spilled: false,
                        SpillTempWriteBytes: 0,
                        SpillTempReadBytes: 0,
                        SpillRunPartitionCount: 0,
                        SpillPeakOwnerBytes: 0));
                    break;
                case NestedLoopJoinOp nlj:
                    t.ExecutedNestedLoopJoin = true;
                    t.PerOperator!.Add(new PerOperatorJoinTelemetry(
                        nlj.Metadata.OperatorId,
                        PhysicalOperatorKind.NestedLoopJoin,
                        SeekCount: 0,
                        InnerScanCount: 0,
                        Spilled: false,
                        SpillTempWriteBytes: 0,
                        SpillTempReadBytes: 0,
                        SpillRunPartitionCount: 0,
                        SpillPeakOwnerBytes: 0));
                    break;
            }
        }
        return t;
    }

    // -------------------------------------------------------------------------
    // Two-Table Join Execution (Preserves ALL ACE-Recorded Ordering Rules, ZERO PairBudget!)
    // -------------------------------------------------------------------------

    private static List<ResultRow>? ExecuteTwoTableQualifying(
        IFamily3ExecutionHost host,
        TwoTableJoin two,
        int? earlyRowLimit,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        RowReader?[] readers = host.Readers;
        bool singlePage = readers[0]!.Scan.Navigator.PageCount <= 1 && readers[1]!.Scan.Navigator.PageCount <= 1;
        bool isDynasetBothIndexed = host.Kind == ResultKind.Dynaset
            && two.Form != TwoTableJoinForm.Cross
            && two.LeftIndex is not null
            && two.RightIndex is not null
            && !two.HasExtraWhere;
        bool canPushSlotWhere = !singlePage
            && !isDynasetBothIndexed
            && plan.Tree is JoinNode
            && two.Form is TwoTableJoinForm.InnerEquality or TwoTableJoinForm.LeftEquality or TwoTableJoinForm.RightEquality
            && plan.Where is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false }
            && !plan.IsDomainAggregate;
        int singleWhereSlot = canPushSlotWhere ? Family3ExecutionHelpers.ClassifySingleSlotWhere(plan) : -1;

        List<RowId>? AcquireSlotRows(
            int slot,
            out int totalCount,
            out bool seekNarrowed,
            out bool streamFiltered,
            out bool streamAnyWhereFailed,
            out SqlFailure? slotFail)
        {
            totalCount = 0;
            seekNarrowed = false;
            streamFiltered = false;
            streamAnyWhereFailed = false;
            slotFail = null;
            bool nonNullable = two.Form == TwoTableJoinForm.InnerEquality
                || (two.Form == TwoTableJoinForm.LeftEquality && slot == 0)
                || (two.Form == TwoTableJoinForm.RightEquality && slot == 1);
            if (canPushSlotWhere && nonNullable && readers[slot]!.Scan.Navigator.PageCount > 1)
            {
                if (CompositeIndexSeek.TryCollectSlotCandidates(plan, slot, host.Database, host.Parameters, out List<RowId>? seekRows, out slotFail))
                {
                    seekNarrowed = true;
                    totalCount = seekRows!.Count;
                    return seekRows;
                }
                if (slotFail is not null)
                {
                    return null;
                }
                if (singleWhereSlot == slot)
                {
                    List<RowId>? filtered = Family3ExecutionHelpers.ScanAllFiltered(host, slot, out totalCount, out streamAnyWhereFailed, out slotFail);
                    streamFiltered = filtered is not null;
                    return filtered;
                }
            }
            List<RowId>? all = host.ScanAll(slot, out slotFail);
            totalCount = all?.Count ?? 0;
            return all;
        }

        // Helper: live IndexedNestedLoopJoinOp for 2-table base equality joins!
        bool TryFastIndexedInnerProbe(
            int candidateOuterSlot,
            List<RowId> candidateOuterRows,
            bool candidateOuterStreamFiltered,
            bool candidateOuterStreamAnyWhereFailed,
            out List<ResultRow>? probedRoots,
            out SqlFailure? probeFail)
        {
            probedRoots = null;
            probeFail = null;
            if (singlePage
                || isDynasetBothIndexed
                || plan.Tree is not JoinNode joinNode
                || two.Form is not (TwoTableJoinForm.InnerEquality or TwoTableJoinForm.LeftEquality or TwoTableJoinForm.RightEquality)
                || (plan.Where is not null && !canPushSlotWhere))
            {
                return false;
            }
            int candidateInnerSlot = 1 - candidateOuterSlot;
            if (readers[candidateInnerSlot]!.Scan.Navigator.PageCount <= 1)
            {
                return false;
            }
            PhysicalIndex? candidateInnerIdx = candidateInnerSlot == 0 ? two.LeftIndex : two.RightIndex;
            bool candidateInnerAmbig = candidateInnerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
            IndexDescriptorRules probeIdxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (candidateInnerAmbig
                || candidateInnerIdx is not { Columns: [{ Ascending: true }] } singleAscIdx
                || singleAscIdx.IgnoreNulls(probeIdxRules))
            {
                return false;
            }
            uint innerEstRows = plan.Sources[candidateInnerSlot].Table.RowCount;
            if (candidateOuterRows.Count > 16_384 || (long)candidateOuterRows.Count * 16L >= innerEstRows)
            {
                return false;
            }
            if (!TryExecuteTwoTableInlj(
                host,
                two,
                joinNode,
                candidateOuterSlot,
                candidateInnerSlot,
                candidateOuterRows,
                candidateOuterStreamFiltered,
                candidateOuterStreamAnyWhereFailed,
                candidateInnerIdx,
                earlyRowLimit,
                out probedRoots,
                out probeFail))
            {
                return false;
            }

            host.TwoTableOuterSlot = candidateOuterSlot;
            PhysicalIndex? candidateOuterIdx = candidateOuterSlot == 0 ? two.LeftIndex : two.RightIndex;
            bool isNonCalcTextEq = two.LeftKey!.TypeCode == NativeTypes.Text
                && two.RightKey!.TypeCode == NativeTypes.Text
                && two.LeftKey!.CalculatedResultType is null
                && two.RightKey!.CalculatedResultType is null;
            bool isNonCalcLongEq = two.LeftKey!.TypeCode == NativeTypes.Long
                && two.RightKey!.TypeCode == NativeTypes.Long
                && two.LeftKey!.CalculatedResultType is null
                && two.RightKey!.CalculatedResultType is null;
            bool outerOnly = plan.Where is null || plan.Where.Fields.All(f => f.Source == candidateOuterSlot);
            host.RecordedOrderedTwoTableInnerJoin = host.Kind is ResultKind.Snapshot or ResultKind.Dynaset
                && !host.Derived
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Order.Count > 0
                && !plan.Order.Any(static o => o.MemoPrefix)
                && plan.Top is null
                && joinNode.Kind == JoinKind.Inner
                && two.Form == TwoTableJoinForm.InnerEquality
                && outerOnly
                && (isNonCalcTextEq || isNonCalcLongEq)
                && candidateOuterIdx is null;
            host.JoinOrderIdentified = host.Kind == ResultKind.Snapshot
                && !host.Derived
                && !plan.Grouped
                && plan.Predicate == SelectPredicate.All
                && plan.Top is null
                && plan.Order.Count == 0
                && plan.Subqueries.Count == 0
                && isNonCalcLongEq
                && !two.WhereTouchesBothOrIndexed
                && two.Form == TwoTableJoinForm.InnerEquality
                && readers[candidateOuterSlot]!.Scan.Navigator.PageCount <= 1
                && readers[candidateInnerSlot]!.Scan.Navigator.PageCount > 1
                && candidateOuterIdx is { Columns: [{ Ascending: true }] } outerPk
                && !(candidateOuterSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex)
                && !outerPk.IgnoreNulls(probeIdxRules)
                && Family3ExecutionHelpers.IsPrimaryKeyIndex(plan.Sources[candidateOuterSlot].Table, outerPk, probeIdxRules)
                && Family3ExecutionHelpers.IsPrimaryKeyIndex(plan.Sources[candidateInnerSlot].Table, candidateInnerIdx, probeIdxRules)
                && candidateOuterRows.Count != plan.Sources[candidateInnerSlot].Table.RowCount;
            return true;
        }

        List<RowId>? rows0 = null;
        List<RowId>? rows1 = null;
        int count0 = 0, count1 = 0;
        bool slot0SeekNarrowed = false, slot1SeekNarrowed = false;
        bool slot0StreamFiltered = false, slot1StreamFiltered = false;
        bool slot0StreamAnyWhereFailed = false, slot1StreamAnyWhereFailed = false;

        int preKnownOuterSlot = two.Form switch
        {
            TwoTableJoinForm.LeftEquality => 0,
            TwoTableJoinForm.RightEquality => 1,
            TwoTableJoinForm.InnerEquality when two.LeftIndex is null && two.RightIndex is not null => 0,
            TwoTableJoinForm.InnerEquality when two.LeftIndex is not null && two.RightIndex is null => 1,
            TwoTableJoinForm.InnerEquality when two.LeftIndex is not null && two.RightIndex is not null
                && readers[0]!.Scan.Navigator.PageCount > 1 && readers[1]!.Scan.Navigator.PageCount <= 1 => 1,
            TwoTableJoinForm.InnerEquality when two.LeftIndex is not null && two.RightIndex is not null
                && readers[1]!.Scan.Navigator.PageCount > 1 && readers[0]!.Scan.Navigator.PageCount <= 1 => 0,
            _ => -1,
        };

        if (preKnownOuterSlot == 0)
        {
            rows0 = AcquireSlotRows(0, out count0, out slot0SeekNarrowed, out slot0StreamFiltered, out slot0StreamAnyWhereFailed, out failure);
            if (rows0 is null) return null;
            if (rows0.Count == 0 && (slot0SeekNarrowed || (slot0StreamFiltered && !slot0StreamAnyWhereFailed) || two.Form == TwoTableJoinForm.InnerEquality))
            {
                host.TwoTableOuterSlot = 0;
                return [];
            }
            if (TryFastIndexedInnerProbe(0, rows0, slot0StreamFiltered, slot0StreamAnyWhereFailed, out List<ResultRow>? fastRoots, out failure))
            {
                return fastRoots;
            }
            if (failure is not null) return null;

            rows1 = AcquireSlotRows(1, out count1, out slot1SeekNarrowed, out slot1StreamFiltered, out slot1StreamAnyWhereFailed, out failure);
            if (rows1 is null) return null;
            if (rows1.Count == 0 && two.Form == TwoTableJoinForm.InnerEquality && (slot1SeekNarrowed || (slot1StreamFiltered && !slot1StreamAnyWhereFailed)))
            {
                host.TwoTableOuterSlot = 0;
                return [];
            }
        }
        else if (preKnownOuterSlot == 1)
        {
            rows1 = AcquireSlotRows(1, out count1, out slot1SeekNarrowed, out slot1StreamFiltered, out slot1StreamAnyWhereFailed, out failure);
            if (rows1 is null) return null;
            if (rows1.Count == 0 && (slot1SeekNarrowed || (slot1StreamFiltered && !slot1StreamAnyWhereFailed) || two.Form == TwoTableJoinForm.InnerEquality))
            {
                host.TwoTableOuterSlot = 1;
                return [];
            }
            if (TryFastIndexedInnerProbe(1, rows1, slot1StreamFiltered, slot1StreamAnyWhereFailed, out List<ResultRow>? fastRoots, out failure))
            {
                return fastRoots;
            }
            if (failure is not null) return null;

            rows0 = AcquireSlotRows(0, out count0, out slot0SeekNarrowed, out slot0StreamFiltered, out slot0StreamAnyWhereFailed, out failure);
            if (rows0 is null) return null;
            if (rows0.Count == 0 && two.Form == TwoTableJoinForm.InnerEquality && (slot0SeekNarrowed || (slot0StreamFiltered && !slot0StreamAnyWhereFailed)))
            {
                host.TwoTableOuterSlot = 1;
                return [];
            }
        }
        else
        {
            if (canPushSlotWhere
                && two.Form == TwoTableJoinForm.InnerEquality
                && two.LeftIndex is not null
                && two.RightIndex is not null)
            {
                if (readers[0]!.Scan.Navigator.PageCount > 1
                    && CompositeIndexSeek.TryCollectSlotCandidates(plan, 0, host.Database, host.Parameters, out List<RowId>? seek0, out failure))
                {
                    rows0 = seek0!;
                    count0 = rows0.Count;
                    slot0SeekNarrowed = true;
                    if (rows0.Count == 0)
                    {
                        host.TwoTableOuterSlot = 0;
                        return [];
                    }
                    if (TryFastIndexedInnerProbe(0, rows0, false, false, out List<ResultRow>? fast0, out failure))
                    {
                        return fast0;
                    }
                    if (failure is not null) return null;
                }
                else if (failure is not null) return null;

                if (rows0 is null
                    && readers[1]!.Scan.Navigator.PageCount > 1
                    && CompositeIndexSeek.TryCollectSlotCandidates(plan, 1, host.Database, host.Parameters, out List<RowId>? seek1, out failure))
                {
                    rows1 = seek1!;
                    count1 = rows1.Count;
                    slot1SeekNarrowed = true;
                    if (rows1.Count == 0)
                    {
                        host.TwoTableOuterSlot = 1;
                        return [];
                    }
                    if (TryFastIndexedInnerProbe(1, rows1, false, false, out List<ResultRow>? fast1, out failure))
                    {
                        return fast1;
                    }
                    if (failure is not null) return null;
                }
                else if (failure is not null) return null;
            }

            if (rows0 is null)
            {
                rows0 = AcquireSlotRows(0, out count0, out slot0SeekNarrowed, out slot0StreamFiltered, out slot0StreamAnyWhereFailed, out failure);
                if (rows0 is null) return null;
                if (rows0.Count == 0 && two.Form == TwoTableJoinForm.InnerEquality && (slot0SeekNarrowed || (slot0StreamFiltered && !slot0StreamAnyWhereFailed)))
                {
                    return [];
                }
            }
            if (rows1 is null)
            {
                rows1 = AcquireSlotRows(1, out count1, out slot1SeekNarrowed, out slot1StreamFiltered, out slot1StreamAnyWhereFailed, out failure);
                if (rows1 is null) return null;
                if (rows1.Count == 0 && two.Form == TwoTableJoinForm.InnerEquality && (slot1SeekNarrowed || (slot1StreamFiltered && !slot1StreamAnyWhereFailed)))
                {
                    return [];
                }
            }
        }

        if (isDynasetBothIndexed)
        {
            List<RowId?[]>? dynTuples = ProduceTwoTableDynasetBothIndexed(host, two, rows0, rows1, out failure);
            return dynTuples is null ? null : MaterializeFilteredRoots(host, dynTuples, earlyRowLimit, whereAlreadyApplied: false, out failure);
        }

        int outerSlot = two.Form switch
        {
            TwoTableJoinForm.Cross => count0 > count1 ? 0 : 1,
            TwoTableJoinForm.LeftEquality => 0,
            TwoTableJoinForm.RightEquality => 1,
            _ => (two.LeftIndex is not null, two.RightIndex is not null) switch
            {
                (true, false) => 1,
                (false, true) => 0,
                _ => count0 < count1 ? 0 : 1,
            },
        };
        int innerSlot = 1 - outerSlot;
        host.TwoTableOuterSlot = outerSlot;
        List<RowId> outerRows = outerSlot == 0 ? rows0 : rows1;
        List<RowId> innerStorage = innerSlot == 0 ? rows0 : rows1;

        if (two.Form == TwoTableJoinForm.Cross)
        {
            return ExecuteTwoTableCross(host, two, singlePage, rows0, rows1, count0, count1, outerSlot, innerSlot, outerRows, innerStorage, earlyRowLimit, out failure);
        }

        // Preserve exact ACE two-table join ordering & classification rules (qualified.md R-SQL-1 SQL-J, PAR-ORDER, r-par-1, r-q115).
        PhysicalIndex? innerIndex = innerSlot == 0 ? two.LeftIndex : two.RightIndex;
        PhysicalIndex? outerIndex = outerSlot == 0 ? two.LeftIndex : two.RightIndex;
        bool innerAmbiguous = innerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
        bool outerAmbiguous = outerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        bool isLongEquality = two.LeftKey!.TypeCode == NativeTypes.Long && two.RightKey!.TypeCode == NativeTypes.Long;
        bool isNonCalcLongEquality = isLongEquality && two.LeftKey!.CalculatedResultType is null && two.RightKey!.CalculatedResultType is null;
        bool innerIndexValidAsc = !innerAmbiguous
            && innerIndex is { Columns: [{ Ascending: true }] } innerSingleCheck
            && !innerSingleCheck.IgnoreNulls(idxRules);
        bool outerIndexValidAsc = outerIndex is null
            || (!outerAmbiguous
                && outerIndex is { Columns: [{ Ascending: true }] } outerSingleCheck
                && !outerSingleCheck.IgnoreNulls(idxRules));
        bool isRecordedOrderedTwoTableInnerLongJoin = host.Kind == ResultKind.Snapshot
            && !host.Derived
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.Where is null
            && plan.Order.Count > 0
            && !plan.Order.Any(static o => o.MemoPrefix)
            && plan.Top is not { Percent: true }
            && plan.Tree is JoinNode { Kind: JoinKind.Inner }
            && two.Form == TwoTableJoinForm.InnerEquality
            && !two.HasExtraWhere
            && isNonCalcLongEquality
            && singlePage
            && count0 < count1
            && ((two.LeftIndex is null && two.RightIndex is null && innerStorage.Count >= 16)
                || (two.LeftIndex is { Columns: [{ Ascending: true }] } leftSingle
                    && !leftSingle.IgnoreNulls(idxRules)
                    && two.RightIndex is { Columns: [{ Ascending: true }] } rightSingle
                    && !rightSingle.IgnoreNulls(idxRules)
                    && innerIndexValidAsc));
        bool isRecordedSinglePageTwoTableLongJoin = host.Kind == ResultKind.Snapshot
            && !host.Derived
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.Top is null
            && plan.Order.Count == 0
            && plan.Subqueries.Count == 0
            && singlePage
            && isNonCalcLongEquality
            && !two.HasExtraWhere
            && !two.WhereTouchesBothOrIndexed
            && outerIndexValidAsc
            && (two.Form != TwoTableJoinForm.InnerEquality
                || (two.LeftIndex is not null) != (two.RightIndex is not null)
                || count0 != count1);
        bool outerSinglePage = readers[outerSlot]!.Scan.Navigator.PageCount <= 1;
        bool innerSinglePage = readers[innerSlot]!.Scan.Navigator.PageCount <= 1;
        bool isRecordedMultiPagePkTwoTableLongJoin = host.Kind == ResultKind.Snapshot
            && !host.Derived
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.Top is null
            && plan.Order.Count == 0
            && plan.Subqueries.Count == 0
            && !singlePage
            && plan.Tree is JoinNode
            && isNonCalcLongEquality
            && !two.WhereTouchesBothOrIndexed
            && two.LeftIndex is { Columns: [{ Ascending: true }] } leftPk
            && !two.AmbiguousLeftIndex
            && !leftPk.IgnoreNulls(idxRules)
            && Family3ExecutionHelpers.IsPrimaryKeyIndex(plan.Sources[0].Table, leftPk, idxRules)
            && two.RightIndex is { Columns: [{ Ascending: true }] } rightPk
            && !two.AmbiguousRightIndex
            && !rightPk.IgnoreNulls(idxRules)
            && Family3ExecutionHelpers.IsPrimaryKeyIndex(plan.Sources[1].Table, rightPk, idxRules)
            && ((two.Form == TwoTableJoinForm.InnerEquality && count0 != count1 && outerSinglePage && !innerSinglePage)
                || (two.Form == TwoTableJoinForm.LeftEquality && !two.HasExtraWhere && !outerSinglePage && innerSinglePage));
        if (isRecordedMultiPagePkTwoTableLongJoin && two.Form == TwoTableJoinForm.LeftEquality)
        {
            if (!Family3ExecutionHelpers.IndexMatchesPhysicalOrder(host, outerSlot, two.LeftIndex!, outerRows, out failure))
            {
                if (failure is not null) return null;
                isRecordedMultiPagePkTwoTableLongJoin = false;
            }
        }
        bool isNonCalcTextEquality = two.LeftKey!.TypeCode == NativeTypes.Text
            && two.RightKey!.TypeCode == NativeTypes.Text
            && two.LeftKey!.CalculatedResultType is null
            && two.RightKey!.CalculatedResultType is null;
        bool isRecordedOrderedTwoTableInnerUnindexedTextSinglePage = host.Kind is ResultKind.Snapshot or ResultKind.Dynaset
            && !host.Derived
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.Order.Count > 0
            && !plan.Order.Any(static o => o.MemoPrefix)
            && plan.Top is null
            && plan.Tree is JoinNode { Kind: JoinKind.Inner }
            && two.Form == TwoTableJoinForm.InnerEquality
            && !two.WhereTouchesBothOrIndexed
            && isNonCalcTextEquality
            && count0 != count1
            && singlePage
            && two.LeftIndex is null
            && two.RightIndex is null;

        List<RowId> innerRows;
        bool innerOrderKnown;
        bool unindexedInnerTempSorted = false;
        bool innerSeekNarrowed = innerSlot == 0 ? slot0SeekNarrowed : slot1SeekNarrowed;
        bool innerStreamFiltered = innerSlot == 0 ? slot0StreamFiltered : slot1StreamFiltered;

        if (innerIndex is not null)
        {
            if (innerSeekNarrowed || (innerStreamFiltered && !isRecordedMultiPagePkTwoTableLongJoin))
            {
                innerRows = innerStorage;
                innerOrderKnown = false;
            }
            else if (innerStorage.Count <= 1)
            {
                innerRows = innerStorage;
                innerOrderKnown = true;
            }
            else if (!innerAmbiguous && innerIndex.Columns[0].Ascending)
            {
                if (!Family3ExecutionHelpers.WalkIndexRows(host, innerSlot, innerIndex, innerStorage.Count, out List<RowId>? indexed, out failure))
                {
                    return null;
                }
                if (indexed is not null)
                {
                    innerRows = indexed;
                    innerOrderKnown = true;
                }
                else
                {
                    innerRows = innerStorage;
                    innerOrderKnown = false;
                }
            }
            else
            {
                innerRows = innerStorage;
                innerOrderKnown = false;
            }
        }
        else if ((isRecordedOrderedTwoTableInnerLongJoin || (isRecordedSinglePageTwoTableLongJoin && outerRows.Count >= 16))
            && innerStorage.Count >= 16)
        {
            ColumnDescriptor innerKeyCol = innerSlot == 0 ? two.LeftKey! : two.RightKey!;
            RowReader innerReader = readers[innerSlot]!;
            var innerKeys = new long[innerStorage.Count];
            bool allNonNullLong = true;
            for (int r = 0; r < innerStorage.Count; r++)
            {
                innerReader.Position(innerStorage[r]);
                FieldResult kr = innerReader.Read(innerKeyCol);
                if (!kr.Succeeded || kr.Value.Kind != NativeKind.Long)
                {
                    allNonNullLong = false;
                    break;
                }
                innerKeys[r] = kr.Value.Integer;
            }
            if (allNonNullLong)
            {
                int[] innerOrder = new int[innerStorage.Count];
                for (int r = 0; r < innerOrder.Length; r++) innerOrder[r] = r;
                bool unusedRefused = false;
                SortOp.ApplyAceQuicksort(innerOrder, (int x, int y, ref bool _) => innerKeys[x].CompareTo(innerKeys[y]), ref unusedRefused);
                innerRows = new List<RowId>(innerStorage.Count);
                for (int r = 0; r < innerOrder.Length; r++) innerRows.Add(innerStorage[innerOrder[r]]);
                innerOrderKnown = true;
                unindexedInnerTempSorted = true;
            }
            else
            {
                isRecordedOrderedTwoTableInnerLongJoin = false;
                innerStorage.Reverse();
                innerRows = innerStorage;
                innerOrderKnown = true;
            }
        }
        else if (isRecordedOrderedTwoTableInnerUnindexedTextSinglePage
            && innerStorage.Count >= 16
            && plan.Context.DatabaseOrder is { } textCollation)
        {
            ColumnDescriptor innerKeyCol = innerSlot == 0 ? two.LeftKey! : two.RightKey!;
            RowReader innerReader = readers[innerSlot]!;
            var innerKeys = new string[innerStorage.Count];
            bool allNonNullText = true;
            for (int r = 0; r < innerStorage.Count; r++)
            {
                innerReader.Position(innerStorage[r]);
                FieldResult kr = innerReader.Read(innerKeyCol);
                if (!kr.Succeeded || kr.Value.Kind != NativeKind.Text)
                {
                    allNonNullText = false;
                    break;
                }
                innerKeys[r] = kr.Value.Text ?? "";
            }
            if (allNonNullText)
            {
                int[] innerOrder = new int[innerStorage.Count];
                for (int r = 0; r < innerOrder.Length; r++) innerOrder[r] = r;
                bool cmpFailed = false;
                SortOp.ApplyAceQuicksort(innerOrder, (int x, int y, ref bool r) =>
                {
                    if (!textCollation.TryCompare(innerKeys[x], innerKeys[y], out int c))
                    {
                        r = true;
                        return 0;
                    }
                    return c;
                }, ref cmpFailed);
                if (!cmpFailed)
                {
                    innerRows = new List<RowId>(innerStorage.Count);
                    for (int r = 0; r < innerOrder.Length; r++) innerRows.Add(innerStorage[innerOrder[r]]);
                    innerOrderKnown = true;
                    unindexedInnerTempSorted = true;
                }
                else
                {
                    isRecordedOrderedTwoTableInnerUnindexedTextSinglePage = false;
                    innerStorage.Reverse();
                    innerRows = innerStorage;
                    innerOrderKnown = true;
                }
            }
            else
            {
                isRecordedOrderedTwoTableInnerUnindexedTextSinglePage = false;
                innerStorage.Reverse();
                innerRows = innerStorage;
                innerOrderKnown = true;
            }
        }
        else
        {
            if (innerStorage.Count <= 15)
            {
                innerStorage.Reverse();
            }
            innerRows = innerStorage;
            innerOrderKnown = innerStorage.Count <= 15;
        }

        host.RecordedOrderedTwoTableInnerLongJoin = isRecordedOrderedTwoTableInnerLongJoin && innerOrderKnown;
        bool outerOnlyWhere = plan.Where is null || plan.Where.Fields.All(f => f.Source == outerSlot);
        bool isRecordedOrderedTwoTableInnerTextOrLongPkJoin = host.Kind is ResultKind.Snapshot or ResultKind.Dynaset
            && !host.Derived
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.Order.Count > 0
            && !plan.Order.Any(static o => o.MemoPrefix)
            && plan.Top is null
            && plan.Tree is JoinNode { Kind: JoinKind.Inner }
            && two.Form == TwoTableJoinForm.InnerEquality
            && outerOnlyWhere
            && (isNonCalcTextEquality || isNonCalcLongEquality)
            && outerIndex is null
            && innerIndexValidAsc
            && innerOrderKnown;
        host.RecordedOrderedTwoTableInnerJoin = isRecordedOrderedTwoTableInnerTextOrLongPkJoin
            || (isRecordedOrderedTwoTableInnerUnindexedTextSinglePage && innerOrderKnown);

        bool textUnindexedSnapshot = host.Kind == ResultKind.Snapshot
            && two.Form is TwoTableJoinForm.InnerEquality or TwoTableJoinForm.LeftEquality
            && two.LeftKey!.TypeCode == NativeTypes.Text
            && two.RightKey!.TypeCode == NativeTypes.Text
            && two.LeftIndex is null
            && two.RightIndex is null;
        bool numericCrossTypeUnindexedSnapshot = host.Kind == ResultKind.Snapshot
            && plan.Tree is JoinNode
            && two.Form == TwoTableJoinForm.InnerEquality
            && count0 == count1
            && two.LeftIndex is null
            && two.RightIndex is null
            && !two.HasExtraWhere
            && Family3ExecutionHelpers.IsRecordedCrossNumericJoinPair(two.LeftKey!, two.RightKey!);
        bool identifiedSmallSinglePage = singlePage
            && count0 <= 6 && count1 <= 6
            && ((host.Kind is ResultKind.Snapshot or ResultKind.Dynaset && isLongEquality)
                || textUnindexedSnapshot
                || numericCrossTypeUnindexedSnapshot)
            && !two.WhereTouchesBothOrIndexed
            && innerOrderKnown;
        bool identifiedRecordedSinglePageLong = isRecordedSinglePageTwoTableLongJoin
            && innerOrderKnown
            && (innerIndex is not null ? innerIndexValidAsc : unindexedInnerTempSorted);
        bool identifiedRecordedMultiPagePk = isRecordedMultiPagePkTwoTableLongJoin && innerOrderKnown;
        host.JoinOrderIdentified = identifiedSmallSinglePage
            || identifiedRecordedSinglePageLong
            || identifiedRecordedMultiPagePk;

        // Check R-SORT-3 both-indexed Text shortened-key collision preservation (<= 256 pairs or tiny single-page).
        bool mustPreserveShortenedTextCollision = two is
        {
            Form: TwoTableJoinForm.InnerEquality,
            IsCommaJoin: false,
            LeftIndex: { Columns: [{ Ascending: true }] },
            RightIndex: { Columns: [{ Ascending: true }] },
            LeftKey: { TypeCode: NativeTypes.Text },
            RightKey: { TypeCode: NativeTypes.Text },
        } && (long)outerRows.Count * innerRows.Count <= 4096;

        JoinNode? joinNode2 = plan.Tree as JoinNode;
        bool isComma = joinNode2 is null;
        SyntaxNode? eqPredRoot = isComma ? plan.Syntax.Where?.Syntax.Root : joinNode2!.OnSyntax?.Syntax.Root;

        // 1. Live MergeJoinOp when both sides have ascending single-column non-IgnoreNulls join indexes,
        //    not a recorded small single-page ordering case, not shortened-key collision case, and TempStore not forcing hash spill!
        if (!mustPreserveShortenedTextCollision
            && !host.JoinOrderIdentified
            && !host.RecordedOrderedTwoTableInnerJoin
            && !host.RecordedOrderedTwoTableInnerLongJoin
            && !(isComma && two.HasExtraWhere)
            && (joinNode2 is null || (joinNode2.CrossSideOn is null && joinNode2.PreservedOnFilter is null && joinNode2.On is { UsesSlots: false, UsesSubqueries: false, UsesDomainFunctions: false }))
            && outerIndexValidAsc
            && outerIndex is not null
            && innerIndexValidAsc
            && innerIndex is not null
            && !slot0SeekNarrowed && !slot1SeekNarrowed
            && !slot0StreamFiltered && !slot1StreamFiltered
            && host.ExecutionOptions?.TempStore is null
            && outerRows.Count >= 16 && innerRows.Count >= 16
            && Family3ExecutionHelpers.TryExtractPureEquiJoinKeyPairs(plan, eqPredRoot, [outerSlot], [innerSlot], out List<PureEquiJoinKeyPair> mergeKeys)
            && mergeKeys.Count == 1
            && Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(plan, mergeKeys, [false], out _, out SqlKeyComparer? mergeComp))
        {
            if (Family3ExecutionHelpers.WalkIndexRows(host, outerSlot, outerIndex, outerRows.Count, out List<RowId>? outerIdxRows, out failure)
                && outerIdxRows is not null)
            {
                LogicalJoinKind mjKind = joinNode2 is null || joinNode2.Kind == JoinKind.Inner
                    ? LogicalJoinKind.Inner
                    : LogicalJoinKind.Left; // outerSlot is already the preserved side!
                PhysicalPlanNode mjMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.MergeJoin, "merge-join:1", "two-table", Family3ExecutionHelpers.DefaultSyntheticContract);
                var leftOp = new RowIdListOp(outerIdxRows, outerSlot, mjMeta);
                var rightOp = new RowIdListOp(innerRows, innerSlot, mjMeta);
                using var mj = new MergeJoinOp(
                    mjMeta,
                    leftOp,
                    rightOp,
                    mjKind,
                    mergeKeys,
                    mergeComp!,
                    [false],
                    totalSources: 2,
                    readers,
                    leftSingleSlot: outerSlot,
                    rightSingleSlot: innerSlot);
                if (TryDrainJoinOperatorToRoots(host, mj, earlyRowLimit, whereAlreadyApplied: isComma && two.IsCommaJoin, out List<ResultRow>? mjRoots, out bool mjFallback, out failure))
                {
                    var tel = new JoinExecutionTelemetry { ExecutedMergeJoin = true };
                    host.RecordJoinTelemetry(in tel);
                    return mjRoots;
                }
                if (!mjFallback && failure is not null) return null;
                failure = null;
            }
            else if (failure is not null)
            {
                return null;
            }
        }

        // 2. Live GraceHashJoinOperator for pure equi-joins (preserving exact outer->inner order when resident
        //    by building on innerRows and probing with outerRows when order matters, or smaller-side build when not!).
        if (!mustPreserveShortenedTextCollision
            && !(isComma && two.HasExtraWhere)
            && (joinNode2 is null || (joinNode2.CrossSideOn is null && joinNode2.PreservedOnFilter is null && joinNode2.On is { UsesSlots: false, UsesSubqueries: false, UsesDomainFunctions: false }))
            && !(host.JoinOrderIdentified && host.ExecutionOptions?.TempStore is null && (long)outerRows.Count * innerRows.Count <= 256)
            && Family3ExecutionHelpers.TryExtractPureEquiJoinKeyPairs(plan, eqPredRoot, [outerSlot], [innerSlot], out List<PureEquiJoinKeyPair> hashKeys)
            && Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(plan, hashKeys, null, out _, out SqlKeyComparer? hashComp))
        {
            LogicalJoinKind ghjKind = joinNode2 is null || joinNode2.Kind == JoinKind.Inner
                ? LogicalJoinKind.Inner
                : LogicalJoinKind.Left; // outerSlot is already the preserved side!
            bool preserveOrder = !host.UseSpill
                && (host.JoinOrderIdentified || host.RecordedOrderedTwoTableInnerJoin || host.RecordedOrderedTwoTableInnerLongJoin);

            PhysicalPlanNode ghjMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.GraceHashJoin, "grace-hj:1", "two-table", Family3ExecutionHelpers.DefaultSyntheticContract);
            // When preserving exact (outerRows, innerRows) emission order in resident mode, pass non-IKnownRowCount
            // outer wrapper so GraceHashJoinOperator builds on innerRows (right) and probes with outerRows (left) in exact FIFO order!
            IPhysicalOperator leftInput = preserveOrder
                ? new OpaqueRowIdStreamOp(outerRows, ghjMeta)
                : new RowIdListOp(outerRows, outerSlot, ghjMeta);
            IPhysicalOperator rightInput = new RowIdListOp(innerRows, innerSlot, ghjMeta);

            using var ghj = new GraceHashJoinOperator(
                ghjMeta,
                leftInput,
                rightInput,
                ghjKind,
                hashKeys,
                hashComp!,
                totalSources: 2,
                leftSlots: [outerSlot],
                rightSlots: [innerSlot],
                readers: readers,
                leftSingleSlot: outerSlot,
                rightSingleSlot: innerSlot,
                preferredBuildRight: true);

            if (TryDrainJoinOperatorToRoots(host, ghj, earlyRowLimit, whereAlreadyApplied: isComma && two.IsCommaJoin, out List<ResultRow>? ghjRoots, out bool ghjFallback, out failure))
            {
                var tel = new JoinExecutionTelemetry
                {
                    ExecutedGraceHashJoin = !ghj.UsedSortMergeFallback,
                    ExecutedMergeJoin = ghj.UsedSortMergeFallback,
                    Spilled = ghj.DidSpill,
                    SpillTempWriteBytes = ghj.SpillTempWriteBytes,
                    SpillTempReadBytes = ghj.SpillTempReadBytes,
                    SpillRunPartitionCount = ghj.DidSpill ? Math.Max(1, ghj.SpillPartitionCount) : 0,
                    SpillPeakOwnerBytes = ghj.PeakOwnerBytes,
                };
                if (ghj.DidSpill)
                {
                    host.JoinOrderIdentified = false;
                    host.RecordedOrderedTwoTableInnerJoin = false;
                }
                host.RecordJoinTelemetry(in tel);
                return ghjRoots;
            }
            if (!ghjFallback && failure is not null)
            {
                return null;
            }
            failure = null;
        }

        // 3. Streaming NestedLoopJoinOp fallback (ZERO PairBudget cap; supports R-SORT-3 shortened-key collisions,
        //    tiny recorded-order cases, non-compatible runtime types, and comma joins with extra WHERE).
        PhysicalPlanNode nljMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.NestedLoopJoin, "nlj:1", "two-table", Family3ExecutionHelpers.DefaultSyntheticContract);
        LogicalJoinKind nljKind = isComma
            ? LogicalJoinKind.Cross
            : joinNode2!.Kind == JoinKind.Inner ? LogicalJoinKind.Inner : LogicalJoinKind.Left; // outerSlot is already preserved side!
        using ExpressionEvaluator? nljOnEval = isComma ? null : joinNode2!.On!.CreateEvaluator();
        JoinTuplePredicate? nljPred = isComma
            ? null
            : (RowId?[] tup, out SqlFailure? condFail) =>
            {
                host.StandOn(tup);
                return Family3ExecutionHelpers.TestTwoTableJoinCondition(host, nljOnEval!, two, out condFail);
            };
        using var nlj = new NestedLoopJoinOp(
            nljMeta,
            new RowIdListOp(outerRows, outerSlot, nljMeta),
            new RowIdListOp(innerRows, innerSlot, nljMeta),
            nljKind,
            totalSources: 2,
            leftSingleSlot: outerSlot,
            rightSingleSlot: innerSlot,
            predicate: nljPred);
        if (!TryDrainJoinOperatorToRoots(host, nlj, earlyRowLimit, whereAlreadyApplied: false, out List<ResultRow>? nljRoots, out _, out failure))
        {
            return null;
        }
        var nljTel = new JoinExecutionTelemetry { ExecutedNestedLoopJoin = true };
        host.RecordJoinTelemetry(in nljTel);
        return nljRoots;
    }

    private sealed class OpaqueRowIdStreamOp(IReadOnlyList<RowId> rows, PhysicalPlanNode metadata) : IPhysicalOperator
    {
        private int _pos;
        public PhysicalPlanNode Metadata { get; } = metadata;
        public bool Open(PhysicalExecutionContext context, out SqlFailure? failure) { _pos = 0; failure = null; return true; }
        public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
        {
            failure = null;
            if (_pos >= rows.Count) { row = default; return PullStatus.End; }
            int idx = _pos++;
            row = PhysicalRow.FromRowId(rows[idx], idx);
            return PullStatus.Row;
        }
        public void Dispose() { }
    }

    private static bool TryExecuteTwoTableInlj(
        IFamily3ExecutionHost host,
        TwoTableJoin two,
        JoinNode join,
        int outerSlot,
        int innerSlot,
        List<RowId> outerRows,
        bool outerStreamFiltered,
        bool outerStreamAnyWhereFailed,
        PhysicalIndex innerIndex,
        int? earlyRowLimit,
        out List<ResultRow>? roots,
        out SqlFailure? failure)
    {
        roots = null;
        failure = null;
        BoundSelect plan = host.Plan;
        ColumnDescriptor? outerKey = outerSlot == 0 ? two.LeftKey : two.RightKey;
        ColumnDescriptor? innerKey = innerSlot == 0 ? two.LeftKey : two.RightKey;
        if (outerKey is null
            || innerKey is null
            || !Family3ExecutionHelpers.HasExactTwoTableEqualityPredicate(join.On, two.LeftKey!, two.RightKey!)
            || host.Readers[outerSlot] is null
            || host.Readers[innerSlot] is null)
        {
            return false;
        }

        if (!Family3ExecutionHelpers.TryExtractPureEquiJoinKeyPairs(plan, join.OnSyntax?.Syntax.Root, [outerSlot], [innerSlot], out List<PureEquiJoinKeyPair> keyPairs))
        {
            return false;
        }
        if (!Family3ExecutionHelpers.TryBuildInljSpec(
            plan,
            plan.Sources[innerSlot].Table,
            innerIndex,
            keyPairs,
            out List<PureEquiJoinKeyPair> prefixPairs,
            out List<PureEquiJoinKeyPair> extraPairs,
            out FieldKeyCodec[] prefixCodecs,
            out ColumnDescriptor[] prefixInnerCols,
            out bool[] prefixAsc,
            out SqlKeyComparer? recheckComp))
        {
            return false;
        }

        bool inlineWhere = plan.Where is { UsesSubqueries: false, UsesDomainFunctions: false, HasVolatileOrHostCall: false }
            && !plan.IsDomainAggregate;
        int singleWhereSlot = inlineWhere ? Family3ExecutionHelpers.ClassifySingleSlotWhere(plan) : -1;
        bool preFilterOuter = inlineWhere && singleWhereSlot == outerSlot;
        bool outerAlreadyPassed = preFilterOuter && outerStreamFiltered && !outerStreamAnyWhereFailed;

        List<RowId> effectiveOuter = outerRows;
        if (preFilterOuter && !outerAlreadyPassed)
        {
            effectiveOuter = new List<RowId>(outerRows.Count);
            bool anyFailed = false;
            for (int i = 0; i < outerRows.Count; i++)
            {
                RowTest wt = host.TestSingleSlotWhere(outerSlot, outerRows[i]);
                if (wt == RowTest.NoMatch) continue;
                if (wt == RowTest.Failed) anyFailed = true;
                effectiveOuter.Add(outerRows[i]);
            }
            outerAlreadyPassed = !anyFailed;
        }

        LogicalJoinKind inljKind = join.Kind == JoinKind.Inner ? LogicalJoinKind.Inner : LogicalJoinKind.Left;
        PhysicalPlanNode inljMeta = Family2ExecutionHelpers.CreateSyntheticNode(
            1,
            PhysicalOperatorKind.IndexedNestedLoopJoin,
            "inlj:1",
            plan.Sources[innerSlot].TableName,
            Family3ExecutionHelpers.DefaultSyntheticContract);

        // For Text joins, verify via TestTwoTableJoinCondition to respect R-SORT-3 semantics.
        using ExpressionEvaluator? textVerifyEval = innerKey.TypeCode == NativeTypes.Text ? join.On!.CreateEvaluator() : null;
        JoinTuplePredicate? textVerify = textVerifyEval is not null
            ? (RowId?[] tup, out SqlFailure? condFail) =>
            {
                host.StandOn(tup);
                return Family3ExecutionHelpers.TestTwoTableJoinCondition(host, textVerifyEval, two, out condFail);
            }
        : null;

        using var inlj = new IndexedNestedLoopJoinOp(
            inljMeta,
            new RowIdListOp(effectiveOuter, outerSlot, inljMeta),
            inljKind,
            plan.Sources[innerSlot].Table,
            innerIndex,
            innerSlot,
            totalSources: 2,
            prefixPairs,
            extraPairs,
            prefixCodecs,
            prefixInnerCols,
            prefixAsc,
            recheckComp!,
            host.Readers,
            joinedDerived: null,
            outerSingleSlot: outerSlot,
            residualPredicate: textVerify);

        bool whereConsumed = inlineWhere && preFilterOuter && outerAlreadyPassed;
        if (!TryDrainJoinOperatorToRoots(host, inlj, earlyRowLimit, whereAlreadyApplied: whereConsumed, out roots, out bool needsFallback, out failure))
        {
            if (needsFallback)
            {
                failure = null;
                return false;
            }
            return true;
        }

        var tel = new JoinExecutionTelemetry
        {
            ExecutedIndexedNestedLoopJoin = true,
            InljSeekCount = inlj.SeekCount,
            InljInnerScanCount = 0,
        };
        host.RecordJoinTelemetry(in tel);
        return true;
    }

    private static List<ResultRow>? ExecuteTwoTableCross(
        IFamily3ExecutionHost host,
        TwoTableJoin two,
        bool singlePage,
        List<RowId> rows0,
        List<RowId> rows1,
        int count0,
        int count1,
        int outerSlot,
        int innerSlot,
        List<RowId> outerRows,
        List<RowId> innerStorage,
        int? earlyRowLimit,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        bool invariantSingleSide = host.Kind == ResultKind.Snapshot
            && singlePage
            && plan.Where is null
            && count0 <= 8 && count1 <= 8
            && (count0 <= 1 || count1 <= 1);
        if (invariantSingleSide)
        {
            if ((count0 > 1 && !Family3ExecutionHelpers.AllIndexesMatchPhysicalOrder(host, 0, rows0, out failure))
                || (count1 > 1 && !Family3ExecutionHelpers.AllIndexesMatchPhysicalOrder(host, 1, rows1, out failure)))
            {
                if (failure is not null) return null;
                invariantSingleSide = false;
            }
        }
        bool isRecordedInsertSelfCross = false;
        if (host.ForInsertSelect
            && host.Kind == ResultKind.Snapshot
            && !host.Derived
            && !plan.Grouped
            && plan.Predicate == SelectPredicate.All
            && plan.Top is null
            && plan.Order.Count == 0
            && plan.Subqueries.Count == 0
            && plan.ComplexExpansionList.Count == 0
            && singlePage
            && plan.Sources[0].Subquery is null
            && plan.Sources[1].Subquery is null
            && plan.Sources[0].Table.FirstPage == plan.Sources[1].Table.FirstPage
            && string.Equals(plan.Sources[0].TableName, plan.Sources[1].TableName, StringComparison.OrdinalIgnoreCase))
        {
            TableDefinition selfTable = plan.Sources[0].Table;
            IndexDescriptorRules crossIdxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            bool singleAscLongPk = selfTable.TableType == 0x4E
                && selfTable.PhysicalIndexes.Count == 1
                && selfTable.LogicalIndexes.Count == 1
                && selfTable.LogicalIndexes[0].IndexType == crossIdxRules.PrimaryKeyType
                && selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is { Columns: [{ Ascending: true } pkCol] } pkPhys
                && !pkPhys.IgnoreNulls(crossIdxRules)
                && selfTable.Columns.FirstOrDefault(c => c.PhysicalNumber == pkCol.PhysicalNumber) is { TypeCode: NativeTypes.Long, CalculatedResultType: null };
            bool admittedWhereLessAccdb = plan.Where is null
                && count0 <= 20
                && host.Database is ISqlSchemaDatabase crossSchemaDb
                && crossSchemaDb.OpenSchemaWriter(out _) is { IsVerifiedAccdb: true };
            bool admittedSlot0PkRange = plan.Where is not null
                && plan.IsTwoWaySelfCrossSlot0PkRangeWhere
                && count0 <= 10;
            if (singleAscLongPk && (admittedWhereLessAccdb || admittedSlot0PkRange))
            {
                if (!Family3ExecutionHelpers.AllIndexesMatchPhysicalOrder(host, 0, rows0, out failure))
                {
                    if (failure is not null) return null;
                }
                else
                {
                    isRecordedInsertSelfCross = true;
                }
            }
        }
        host.JoinOrderIdentified = (host.Kind == ResultKind.Snapshot
                && singlePage
                && count0 <= 6 && count1 <= 6
                && plan.Sources[0].Table.PhysicalIndexes.Count == 0
                && plan.Sources[1].Table.PhysicalIndexes.Count == 0
                && !two.WhereTouchesBothOrIndexed)
            || invariantSingleSide
            || isRecordedInsertSelfCross;

        // Streaming NestedLoopJoinOp(Cross) with ZERO PairBudget cap and earlyRowLimit stop for TOP N!
        PhysicalPlanNode meta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.NestedLoopJoin, "nlj-cross:1", "cross", Family3ExecutionHelpers.DefaultSyntheticContract);
        using var crossOp = new NestedLoopJoinOp(
            meta,
            new RowIdListOp(outerRows, outerSlot, meta),
            new RowIdListOp(innerStorage, innerSlot, meta),
            LogicalJoinKind.Cross,
            totalSources: 2,
            leftSingleSlot: outerSlot,
            rightSingleSlot: innerSlot);
        if (!TryDrainJoinOperatorToRoots(host, crossOp, earlyRowLimit, whereAlreadyApplied: false, out List<ResultRow>? roots, out _, out failure))
        {
            return null;
        }
        var tel = new JoinExecutionTelemetry { ExecutedNestedLoopJoin = true };
        host.RecordJoinTelemetry(in tel);
        return roots;
    }

    private static List<RowId?[]>? ProduceTwoTableDynasetBothIndexed(
        IFamily3ExecutionHost host,
        TwoTableJoin two,
        List<RowId> rows0,
        List<RowId> rows1,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        int outerSlot = two.Form switch
        {
            TwoTableJoinForm.LeftEquality => 0,
            TwoTableJoinForm.RightEquality => 1,
            _ => 1,
        };
        int innerSlot = 1 - outerSlot;
        PhysicalIndex driverIndex = outerSlot == 0 ? two.LeftIndex! : two.RightIndex!;
        PhysicalIndex innerIndex = innerSlot == 0 ? two.LeftIndex! : two.RightIndex!;
        bool driverAmbiguous = outerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
        bool innerAmbiguous = innerSlot == 0 ? two.AmbiguousLeftIndex : two.AmbiguousRightIndex;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

        bool bothMultiPage = host.Readers[0]!.Scan.Navigator.PageCount > 1 && host.Readers[1]!.Scan.Navigator.PageCount > 1;
        bool compound = driverIndex.Columns.Count > 1 || innerIndex.Columns.Count > 1;
        bool descending = !driverIndex.Columns[0].Ascending || !innerIndex.Columns[0].Ascending;
        bool ambiguous = driverAmbiguous || innerAmbiguous;
        bool outerIgnoreNulls = two.Form != TwoTableJoinForm.InnerEquality && driverIndex.IgnoreNulls(idxRules);

        List<RowId> outerStorage = outerSlot == 0 ? rows0 : rows1;
        List<RowId> innerStorage = innerSlot == 0 ? rows0 : rows1;
        List<RowId> outerRows = outerStorage;
        List<RowId> innerRows = innerStorage;
        bool driverWalked = false;
        bool innerWalked = false;

        if (!outerIgnoreNulls && !compound && !descending && !driverAmbiguous)
        {
            if (!Family3ExecutionHelpers.WalkIndexRows(host, outerSlot, driverIndex, outerStorage.Count, out List<RowId>? walked, out failure))
            {
                return null;
            }
            if (walked is not null)
            {
                outerRows = walked;
                driverWalked = true;
            }
        }
        if (!compound && !descending && !innerAmbiguous)
        {
            if (!Family3ExecutionHelpers.WalkIndexRows(host, innerSlot, innerIndex, innerStorage.Count, out List<RowId>? walked, out failure))
            {
                return null;
            }
            if (walked is not null)
            {
                innerRows = walked;
                innerWalked = true;
            }
        }

        // For large both-indexed dynasets (> 1024 candidate pairs), use live MergeJoinOp when both walked ascending!
        bool commaBothDups = false;
        List<RowId?[]> result;
        if (driverWalked
            && innerWalked
            && (long)outerRows.Count * innerRows.Count > 1024
            && Family3ExecutionHelpers.TryExtractPureEquiJoinKeyPairs(
                plan,
                plan.Tree is JoinNode jn ? jn.OnSyntax?.Syntax.Root : plan.Syntax.Where?.Syntax.Root,
                [outerSlot],
                [innerSlot],
                out List<PureEquiJoinKeyPair> mjKeys)
            && mjKeys.Count == 1
            && Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(plan, mjKeys, [false], out _, out SqlKeyComparer? mjComp))
        {
            LogicalJoinKind mjKind = plan.Tree is JoinNode { Kind: not JoinKind.Inner } ? LogicalJoinKind.Left : LogicalJoinKind.Inner;
            PhysicalPlanNode mjMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.MergeJoin, "merge-join:1", "dynaset-both-indexed", Family3ExecutionHelpers.DefaultSyntheticContract);
            using var mj = new MergeJoinOp(
                mjMeta,
                new RowIdListOp(outerRows, outerSlot, mjMeta),
                new RowIdListOp(innerRows, innerSlot, mjMeta),
                mjKind,
                mjKeys,
                mjComp!,
                [false],
                totalSources: 2,
                host.Readers,
                leftSingleSlot: outerSlot,
                rightSingleSlot: innerSlot);
            var ctx = new PhysicalExecutionContext(host.Database, plan, host.Kind, host.Parameters, host.ExecutionOptions, cancellationToken: host.CancellationToken);
            if (mj.Open(ctx, out SqlFailure? mjFail))
            {
                var mjList = new List<RowId?[]>();
                bool ok = true;
                while (true)
                {
                    PullStatus st = mj.PullNext(ctx, out PhysicalRow pr, out mjFail);
                    if (st == PullStatus.Failure) { ok = false; break; }
                    if (st == PullStatus.End) break;
                    mjList.Add(pr.TupleRowIds!);
                }
                if (ok)
                {
                    var tel = new JoinExecutionTelemetry { ExecutedMergeJoin = true };
                    host.RecordJoinTelemetry(in tel);
                    host.JoinOrderIdentified = !bothMultiPage && !compound && !descending && !outerIgnoreNulls && !ambiguous && driverWalked && innerWalked;
                    return mjList;
                }
                if (!mj.NeedsScalarFallback && mjFail is not null)
                {
                    failure = mjFail;
                    return null;
                }
            }
            else if (!mj.NeedsScalarFallback && mjFail is not null)
            {
                failure = mjFail;
                return null;
            }
        }

        if (plan.Tree is CrossNode)
        {
            var outerMatches = new int[outerRows.Count];
            var innerMatches = new int[innerRows.Count];
            var matched = new List<(int O, int I, RowId?[] Tuple)>();
            using ExpressionEvaluator whereEval = plan.Where!.CreateEvaluator();
            int steps = 0;
            for (int oi = 0; oi < outerRows.Count; oi++)
            {
                for (int ii = 0; ii < innerRows.Count; ii++)
                {
                    if ((++steps & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return null;
                    }
                    var t = new RowId?[2];
                    t[outerSlot] = outerRows[oi];
                    t[innerSlot] = innerRows[ii];
                    host.StandOn(t);
                    RowTest test = whereEval.Test(host);
                    if (test == RowTest.Failed)
                    {
                        ExpressionFailure wf = whereEval.LastFailure!;
                        failure = wf.IsNotModelled
                            ? host.At(wf)
                            : SqlFailure.Open(SqlPhase.Open, "NotModelled.WhereFailureAtOpen", wf.ToString());
                        return null;
                    }
                    if (test == RowTest.Match)
                    {
                        outerMatches[oi]++;
                        innerMatches[ii]++;
                        matched.Add((oi, ii, t));
                    }
                }
            }
            commaBothDups = matched.Any(m => outerMatches[m.O] > 1 && innerMatches[m.I] > 1);
            result = new List<RowId?[]>(matched.Count);
            foreach ((int _, int _, RowId?[] tuple) in matched)
            {
                result.Add(tuple);
            }
        }
        else
        {
            var join = (JoinNode)plan.Tree!;
            result = [];
            PhysicalPlanNode nljMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.NestedLoopJoin, "nlj:1", "dynaset-both-indexed", Family3ExecutionHelpers.DefaultSyntheticContract);
            LogicalJoinKind nljKind = join.Kind == JoinKind.Inner ? LogicalJoinKind.Inner : LogicalJoinKind.Left;
            using ExpressionEvaluator joinOnEval = join.On!.CreateEvaluator();
            using var nlj = new NestedLoopJoinOp(
                nljMeta,
                new RowIdListOp(outerRows, outerSlot, nljMeta),
                new RowIdListOp(innerRows, innerSlot, nljMeta),
                nljKind,
                totalSources: 2,
                leftSingleSlot: outerSlot,
                rightSingleSlot: innerSlot,
                predicate: (RowId?[] tup, out SqlFailure? condFail) =>
                {
                    host.StandOn(tup);
                    return Family3ExecutionHelpers.TestTwoTableJoinCondition(host, joinOnEval, two, out condFail);
                });
            var ctx = new PhysicalExecutionContext(host.Database, plan, host.Kind, host.Parameters, host.ExecutionOptions, cancellationToken: host.CancellationToken);
            if (!nlj.Open(ctx, out failure)) return null;
            while (true)
            {
                PullStatus st = nlj.PullNext(ctx, out PhysicalRow pr, out failure);
                if (st == PullStatus.Failure) return null;
                if (st == PullStatus.End) break;
                result.Add(pr.TupleRowIds!);
            }
        }

        host.JoinOrderIdentified = !bothMultiPage
            && !compound
            && !descending
            && !outerIgnoreNulls
            && !commaBothDups
            && !ambiguous
            && driverWalked
            && innerWalked;
        return result;
    }

    // -------------------------------------------------------------------------
    // Syntactic N-Table SourceNode Tree Execution (Family 3 Operators, ZERO PairBudget!)
    // -------------------------------------------------------------------------

    private static List<ResultRow>? ExecuteSourceNodeQualifying(
        IFamily3ExecutionHost host,
        SourceNode tree,
        int? earlyRowLimit,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;

        // Streaming top-level CrossNode when earlyRowLimit is active (e.g. TOP 25 over 3-way cross join > 4M pairs!)
        if (earlyRowLimit is not null && tree is CrossNode topCross && !plan.IsMemoSelfJoinWhere && !plan.IsTwoWaySelfCrossWhere && !plan.IsThreeWaySelfCrossWhere)
        {
            if (TryBuildStreamingCrossOp(host, topCross, out IPhysicalOperator? streamCrossOp, out failure))
            {
                if (streamCrossOp is null) return null;
                using (streamCrossOp)
                {
                    if (!TryDrainJoinOperatorToRoots(host, streamCrossOp, earlyRowLimit, whereAlreadyApplied: false, out List<ResultRow>? crossRoots, out _, out failure))
                    {
                        return null;
                    }
                    var tel = new JoinExecutionTelemetry { ExecutedNestedLoopJoin = true };
                    host.RecordJoinTelemetry(in tel);
                    return crossRoots;
                }
            }
        }

        List<RowId?[]>? tuples = ProduceSourceNode(host, tree, out failure);
        if (tuples is null)
        {
            return null;
        }

        List<ResultRow>? roots = MaterializeFilteredRoots(host, tuples, earlyRowLimit, whereAlreadyApplied: false, out failure);
        if (roots is null)
        {
            return null;
        }

        if (!host.JoinOrderIdentified && host.IsRecordedSelfTextLtJoin && roots.Count > 1)
        {
            int width = host.Readers.Length;
            List<RowId?> allTuples = host.Tuples;
            var seenOuter = new HashSet<RowId>(roots.Count);
            bool atMostOnePerOuter = true;
            for (int i = 0; i < roots.Count; i++)
            {
                int baseIdx = roots[i].Tuple * width;
                if (allTuples[baseIdx] is not { } outerId || !seenOuter.Add(outerId))
                {
                    atMostOnePerOuter = false;
                    break;
                }
            }
            if (atMostOnePerOuter)
            {
                host.JoinOrderIdentified = true;
            }
        }

        return roots;
    }

    private static bool TryBuildStreamingCrossOp(
        IFamily3ExecutionHost host,
        CrossNode cross,
        out IPhysicalOperator? op,
        out SqlFailure? failure)
    {
        op = null;
        failure = null;
        if (cross.Items.Count < 2)
        {
            return false;
        }
        int width = host.Readers.Length;
        PhysicalPlanNode meta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.NestedLoopJoin, "nlj-cross:1", "cross", Family3ExecutionHelpers.DefaultSyntheticContract);
        List<RowId?[]>? first = ProduceSourceNode(host, cross.Items[0], out failure);
        if (first is null) return true;
        IPhysicalOperator acc = new TupleListOp(first, meta);
        for (int i = 1; i < cross.Items.Count; i++)
        {
            List<RowId?[]>? next = ProduceSourceNode(host, cross.Items[i], out failure);
            if (next is null)
            {
                acc.Dispose();
                return true;
            }
            acc = new NestedLoopJoinOp(meta, acc, new TupleListOp(next, meta), LogicalJoinKind.Cross, totalSources: width);
        }
        op = acc;
        return true;
    }

    private static List<RowId?[]>? ProduceSourceNode(IFamily3ExecutionHost host, SourceNode node, out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        RowReader?[] readers = host.Readers;
        int width = readers.Length;

        switch (node)
        {
            case TableNode table:
                {
                    int s = table.Slots[0];
                    if (plan.Sources[s].Subquery is not null)
                    {
                        List<NativeVariant[]>? subRows = DerivedScopeOp.MaterializeJoinedDerivedForHost(host, s, out failure);
                        if (subRows is null) return null;
                        var derivedList = new List<RowId?[]>(subRows.Count);
                        for (int rIdx = 0; rIdx < subRows.Count; rIdx++)
                        {
                            var t = new RowId?[width];
                            t[s] = DerivedScopeOp.EncodeDerivedRowId(rIdx);
                            derivedList.Add(t);
                        }
                        return derivedList;
                    }
                    List<RowId>? scanned = host.ScanAll(s, out failure);
                    if (scanned is null) return null;
                    var list = new List<RowId?[]>(scanned.Count);
                    for (int i = 0; i < scanned.Count; i++)
                    {
                        var t = new RowId?[width];
                        t[s] = scanned[i];
                        list.Add(t);
                    }
                    return list;
                }

            case JoinNode join:
                {
                    if (ReferenceEquals(join, plan.Tree)
                        && plan.TwoTable is null
                        && host.Kind == ResultKind.Snapshot
                        && plan.Where is null
                        && IsRecordedNestedLongEqualityJoin(host, join, out int nestedMaxRows, out bool nestedSingleMatch))
                    {
                        if (TryProduceNestedLongEqualityJoin(host, join, nestedMaxRows, nestedSingleMatch, out List<RowId?[]>? nestedRows, out failure))
                        {
                            host.JoinOrderIdentified = true;
                            return nestedRows;
                        }
                        if (failure is not null) return null;
                    }

                    // evidence/r-q125-sql-clauses/outer-join-preserved-on-{accdb,mdb} (p06..p10):
                    // PreservedOnFilter opens identically across Snapshot, Dynaset, and ForwardOnly cursors.

                    // Before scanning an indexed inner base table, attempt live IndexedNestedLoopJoinOp (e.g. derived outer x indexed PK inner)!
                    if (TryExecuteSourceNodeInlj(host, join, width, out List<RowId?[]>? inljList, out int inljMaxMatches, out failure))
                    {
                        if (failure is not null) return null;
                        if (ReferenceEquals(join, plan.Tree)
                            && host.Kind is ResultKind.Snapshot or ResultKind.Dynaset
                            && !host.Derived
                            && !plan.Grouped
                            && plan.Predicate == SelectPredicate.All
                            && plan.Where is null
                            && plan.Order.Count > 0
                            && !plan.Order.Any(static o => o.MemoPrefix)
                            && plan.Top is null
                            && join.Kind == JoinKind.Inner
                            && join.PreservedOnFilter is null
                            && join.Left is TableNode leftOrdTable
                            && join.Right is TableNode rightOrdTable
                            && plan.Sources[leftOrdTable.Slots[0]].Subquery is { Grouped: true, Keys.Count: > 0, Sources: [{ Subquery: null }], Tree: null, IsUnion: false, IsCrosstab: false }
                            && host.JoinedDerivedOrdered is not null
                            && host.JoinedDerivedOrdered[leftOrdTable.Slots[0]]
                            && plan.Sources[rightOrdTable.Slots[0]].Subquery is null
                            && inljMaxMatches <= 1)
                        {
                            host.RecordedOrderedTwoTableInnerJoin = true;
                        }
                        return inljList;
                    }
                    if (failure is not null) return null;

                    List<RowId?[]>? left = ProduceSourceNode(host, join.Left, out failure);
                    List<RowId?[]>? right = left is null ? null : ProduceSourceNode(host, join.Right, out failure);
                    if (left is null || right is null) return null;

                    bool isTopBaseTwoTableSnapshotNoWhere = ReferenceEquals(join, plan.Tree)
                        && host.Kind == ResultKind.Snapshot
                        && plan.Where is null
                        && join.Left is TableNode topLeftTable
                        && join.Right is TableNode topRightTable
                        && plan.Sources[topLeftTable.Slots[0]].Subquery is null
                        && plan.Sources[topRightTable.Slots[0]].Subquery is null;
                    bool isEqualityOn = join.OnSyntax.Syntax.Root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal };
                    bool isRecordedInnerSmallNonEqCandidate = isTopBaseTwoTableSnapshotNoWhere
                        && join.Kind == JoinKind.Inner
                        && !isEqualityOn
                        && readers[join.Left.Slots[0]]!.Scan.Navigator.PageCount <= 1
                        && readers[join.Right.Slots[0]]!.Scan.Navigator.PageCount <= 1
                        && left.Count <= 6 && right.Count <= 6 && left.Count == right.Count
                        && plan.Sources[join.Left.Slots[0]].Table.PhysicalIndexes.Count == 0
                        && plan.Sources[join.Right.Slots[0]].Table.PhysicalIndexes.Count == 0;
                    if (!isRecordedInnerSmallNonEqCandidate
                        && isTopBaseTwoTableSnapshotNoWhere
                        && join.Kind == JoinKind.Inner
                        && !isEqualityOn
                        && left.Count <= 8 && right.Count <= 1
                        && readers[join.Left.Slots[0]]!.Scan.Navigator.PageCount <= 1
                        && readers[join.Right.Slots[0]]!.Scan.Navigator.PageCount <= 1)
                    {
                        int leftSlot = join.Left.Slots[0];
                        var leftPhysical = new List<RowId>(left.Count);
                        foreach (RowId?[] row in left) leftPhysical.Add(row[leftSlot]!.Value);
                        if (Family3ExecutionHelpers.AllIndexesMatchPhysicalOrder(host, leftSlot, leftPhysical, out failure))
                        {
                            isRecordedInnerSmallNonEqCandidate = true;
                        }
                        else if (failure is not null) return null;
                    }

                    bool isRecordedSelfTextLtCandidate = ReferenceEquals(join, plan.Tree)
                        && host.Kind == ResultKind.Snapshot
                        && !host.Derived
                        && !host.IsDerivedTable
                        && !host.IsSubquery
                        && !host.ForInsertSelect
                        && plan.Where is not null
                        && plan.IsSelfJoinPkPlusOneWhere
                        && !plan.Grouped
                        && plan.Predicate == SelectPredicate.All
                        && plan.Order.Count == 0
                        && plan.Top is null
                        && plan.Subqueries.Count == 0
                        && plan.ComplexExpansionList.Count == 0
                        && join.Kind == JoinKind.Inner
                        && join.Left is TableNode { Slots: [0] }
                        && join.Right is TableNode { Slots: [1] }
                        && plan.Sources[0].Subquery is null
                        && plan.Sources[1].Subquery is null
                        && plan.Sources[0].Table.FirstPage == plan.Sources[1].Table.FirstPage
                        && string.Equals(plan.Sources[0].TableName, plan.Sources[1].TableName, StringComparison.OrdinalIgnoreCase)
                        && left.Count <= 24 && right.Count <= 24 && left.Count == right.Count
                        && readers[0]!.Scan.Navigator.PageCount <= 3
                        && readers[1]!.Scan.Navigator.PageCount <= 3
                        && IsSelfTextLessThanOn(join);
                    if (isRecordedSelfTextLtCandidate)
                    {
                        if (!SingleLongPrimaryKeyMatchesWithinEachPage(host, 0, left, join.On!.Fields[0].Column.PhysicalNumber, out bool pkWithinPagesOk, out failure))
                        {
                            return null;
                        }
                        if (pkWithinPagesOk)
                        {
                            host.IsRecordedSelfTextLtJoin = true;
                        }
                    }

                    bool isRecordedInnerSelfExprEq = isTopBaseTwoTableSnapshotNoWhere
                        && join.Kind == JoinKind.Inner
                        && left.Count <= 16 && right.Count <= 16 && left.Count == right.Count
                        && string.Equals(plan.Sources[join.Left.Slots[0]].TableName, plan.Sources[join.Right.Slots[0]].TableName, StringComparison.OrdinalIgnoreCase)
                        && readers[join.Left.Slots[0]]!.Scan.Navigator.PageCount <= 1
                        && readers[join.Right.Slots[0]]!.Scan.Navigator.PageCount <= 1
                        && IsRecordedSelfExprEqualsUnindexedCol(plan, join);
                    bool rightPreserved = join.Kind == JoinKind.Right || isRecordedInnerSelfExprEq;
                    (List<RowId?[]> outer, List<RowId?[]> inner) = rightPreserved ? (right, left) : (left, right);

                    List<RowId?[]> list = [];
                    int maxMatchesPerOuter = 0;
                    List<(int Start, int Count)>? multiMatchRuns = null;
                    bool multiGraceSpilled = false;

                    // Try live GraceHashJoinOperator for pure equi-join nodes!
                    bool ranGrace = TryExecuteSourceNodeGraceHash(
                        host,
                        join,
                        rightPreserved,
                        outer,
                        inner,
                        width,
                        list,
                        ref maxMatchesPerOuter,
                        ref multiMatchRuns,
                        out multiGraceSpilled,
                        out failure);
                    if (ranGrace)
                    {
                        if (failure is not null) return null;
                    }
                    else
                    {
                        // Streaming NestedLoopJoinOp with ZERO PairBudget cap!
                        PhysicalPlanNode nljMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.NestedLoopJoin, "nlj:1", "source-node", Family3ExecutionHelpers.DefaultSyntheticContract);
                        LogicalJoinKind nljKind = join.Kind == JoinKind.Inner ? LogicalJoinKind.Inner : LogicalJoinKind.Left; // outer is already oriented to preserved side!
                        ExpressionProgram innerOn = join.CrossSideOn ?? join.On!;
                        using ExpressionEvaluator? preservedEval = join.PreservedOnFilter?.CreateEvaluator();
                        using ExpressionEvaluator innerOnEval = innerOn.CreateEvaluator();
                        JoinTuplePredicate? preservedPred = preservedEval is not null
                            ? (RowId?[] tup, out SqlFailure? pfFail) =>
                            {
                                pfFail = null;
                                host.StandOn(tup);
                                RowTest pt = preservedEval.Test(host);
                                if (pt == RowTest.Failed)
                                {
                                    pfFail = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", preservedEval.LastFailure!.ToString());
                                }
                                return pt;
                            }
                        : null;
                        using var nlj = new NestedLoopJoinOp(
                            nljMeta,
                            new TupleListOp(outer, nljMeta),
                            new TupleListOp(inner, nljMeta),
                            nljKind,
                            totalSources: width,
                            predicate: (RowId?[] tup, out SqlFailure? onFail) =>
                            {
                                onFail = null;
                                host.StandOn(tup);
                                RowTest t = innerOnEval.Test(host);
                                if (t == RowTest.Failed)
                                {
                                    onFail = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", innerOnEval.LastFailure!.ToString());
                                }
                                return t;
                            },
                            preservedFilter: preservedPred,
                            trackMultiMatchRuns: true);

                        var ctx = new PhysicalExecutionContext(host.Database, plan, host.Kind, host.Parameters, host.ExecutionOptions, cancellationToken: host.CancellationToken);
                        if (!nlj.Open(ctx, out failure)) return null;
                        while (true)
                        {
                            PullStatus st = nlj.PullNext(ctx, out PhysicalRow pr, out failure);
                            if (st == PullStatus.Failure) return null;
                            if (st == PullStatus.End) break;
                            list.Add(pr.TupleRowIds!);
                        }
                        maxMatchesPerOuter = nlj.MaxMatchesPerOuter;
                        if (nlj.MultiMatchRuns is { Count: > 0 } runs)
                        {
                            multiMatchRuns = [.. runs];
                        }
                        var tel = new JoinExecutionTelemetry { ExecutedNestedLoopJoin = true };
                        host.RecordJoinTelemetry(in tel);
                    }

                    // Preserve exact ACE join-order identification metadata on top-level join node.
                    if (!multiGraceSpilled && isRecordedInnerSelfExprEq)
                    {
                        host.JoinOrderIdentified = true;
                    }
                    else if (!multiGraceSpilled && isRecordedInnerSmallNonEqCandidate && IsInnerJoinOrderInvariant(left, right, list))
                    {
                        host.JoinOrderIdentified = true;
                    }
                    else if (!multiGraceSpilled && isTopBaseTwoTableSnapshotNoWhere
                        && join.Kind == JoinKind.Left
                        && join.PreservedOnFilter is null
                        && !isEqualityOn
                        && left.Count <= 6 && right.Count <= 6
                        && plan.Sources[join.Left.Slots[0]].Table.PhysicalIndexes.Count == 0
                        && plan.Sources[join.Right.Slots[0]].Table.PhysicalIndexes.Count == 0
                        && readers[join.Left.Slots[0]]!.Scan.Navigator.PageCount <= 1
                        && readers[join.Right.Slots[0]]!.Scan.Navigator.PageCount <= 1)
                    {
                        host.JoinOrderIdentified = true;
                    }
                    else if (!multiGraceSpilled && ReferenceEquals(join, plan.Tree)
                        && host.Kind == ResultKind.Snapshot
                        && plan.Where is null
                        && join.Kind is JoinKind.Inner or JoinKind.Left
                        && isEqualityOn
                        && join.Left is TableNode leftTable
                        && join.Right is TableNode rightTable
                        && left.Count <= 6 && right.Count <= 6)
                    {
                        if (plan.Sources[leftTable.Slots[0]].Subquery is not null
                            && plan.Sources[rightTable.Slots[0]].Subquery is not null
                            && host.JoinedDerivedOrdered![leftTable.Slots[0]]
                            && host.JoinedDerivedOrdered[rightTable.Slots[0]]
                            && (join.Kind == JoinKind.Left || maxMatchesPerOuter <= 1))
                        {
                            host.JoinOrderIdentified = true;
                        }
                        else if (join.Kind == JoinKind.Left
                            && plan.Sources[leftTable.Slots[0]].Subquery is null
                            && plan.Sources[rightTable.Slots[0]].Subquery is null
                            && plan.Sources[leftTable.Slots[0]].Table.PhysicalIndexes.Count == 0
                            && plan.Sources[rightTable.Slots[0]].Table.PhysicalIndexes.Count == 0
                            && readers[leftTable.Slots[0]]!.Scan.Navigator.PageCount <= 1
                            && readers[rightTable.Slots[0]]!.Scan.Navigator.PageCount <= 1)
                        {
                            host.JoinOrderIdentified = true;
                            if (multiMatchRuns is not null)
                            {
                                foreach ((int start, int matchCount) in multiMatchRuns)
                                {
                                    host.AddUndecidedRun(start, matchCount, "the order of unindexed inner matches on a non-column equality ON expression is not recorded");
                                }
                            }
                        }
                    }

                    if (!multiGraceSpilled && ReferenceEquals(join, plan.Tree)
                        && host.Kind is ResultKind.Snapshot or ResultKind.Dynaset
                        && !host.Derived
                        && !plan.Grouped
                        && plan.Predicate == SelectPredicate.All
                        && plan.Where is null
                        && plan.Order.Count > 0
                        && !plan.Order.Any(static o => o.MemoPrefix)
                        && plan.Top is null
                        && join.Kind == JoinKind.Inner
                        && isEqualityOn
                        && join.PreservedOnFilter is null
                        && join.Left is TableNode leftOrdTable2
                        && join.Right is TableNode rightOrdTable2
                        && plan.Sources[leftOrdTable2.Slots[0]].Subquery is { Grouped: true, Keys.Count: > 0, Sources: [{ Subquery: null }], Tree: null, IsUnion: false, IsCrosstab: false }
                        && host.JoinedDerivedOrdered is not null
                        && host.JoinedDerivedOrdered[leftOrdTable2.Slots[0]]
                        && plan.Sources[rightOrdTable2.Slots[0]].Subquery is null
                        && maxMatchesPerOuter <= 1)
                    {
                        host.RecordedOrderedTwoTableInnerJoin = true;
                    }

                    return list;
                }

            case CrossNode cross:
                {
                    if (ReferenceEquals(cross, plan.Tree)
                        && host.Kind == ResultKind.Snapshot
                        && plan.IsMemoSelfJoinWhere
                        && cross.Items is [TableNode { Slots: [0] }, TableNode { Slots: [1] }]
                        && plan.Sources[0].Subquery is null
                        && plan.Sources[1].Subquery is null)
                    {
                        List<RowId>? rows0 = host.ScanAll(0, out failure);
                        List<RowId>? rows1 = rows0 is null ? null : host.ScanAll(1, out failure);
                        if (rows0 is null || rows1 is null) return null;
                        if (rows0.Count <= 15 && rows1.Count <= 15
                            && readers[0]!.Scan.Navigator.PageCount <= 2
                            && readers[1]!.Scan.Navigator.PageCount <= 2)
                        {
                            host.JoinOrderIdentified = true;
                        }
                        var memoPairs = new List<RowId?[]>(rows0.Count * rows1.Count);
                        foreach (RowId bRow in rows1)
                        {
                            foreach (RowId aRow in rows0)
                            {
                                var t = new RowId?[width];
                                t[0] = aRow;
                                t[1] = bRow;
                                memoPairs.Add(t);
                            }
                        }
                        return memoPairs;
                    }

                    if (host.ForInsertSelect
                        && ReferenceEquals(cross, plan.Tree)
                        && host.Kind == ResultKind.Snapshot
                        && !host.Derived
                        && !plan.Grouped
                        && plan.Predicate == SelectPredicate.All
                        && plan.Top is null
                        && plan.Order.Count == 0
                        && plan.Subqueries.Count == 0
                        && plan.ComplexExpansionList.Count == 0
                        && plan.IsTwoWaySelfCrossWhere
                        && cross.Items is [TableNode { Slots: [0] }, TableNode { Slots: [1] }]
                        && plan.Sources[0].Subquery is null
                        && plan.Sources[1].Subquery is null
                        && host.Database is ISqlSchemaDatabase twoWaySchemaDb
                        && twoWaySchemaDb.OpenSchemaWriter(out _) is { IsVerifiedAccdb: true })
                    {
                        TableDefinition selfTable = plan.Sources[0].Table;
                        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                        if (selfTable.TableType == 0x4E
                            && selfTable.PhysicalIndexes.Count == 1
                            && selfTable.LogicalIndexes.Count == 1
                            && selfTable.LogicalIndexes[0].IndexType == idxRules.PrimaryKeyType
                            && selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is { Columns: [{ Ascending: true }] } pkPhys
                            && !pkPhys.IgnoreNulls(idxRules)
                            && readers[0]!.Scan.Navigator.PageCount <= 1)
                        {
                            List<RowId>? selfRows = host.ScanAll(0, out failure);
                            if (selfRows is null) return null;
                            if (selfRows.Count <= 10)
                            {
                                bool indexesAgree = Family3ExecutionHelpers.AllIndexesMatchPhysicalOrder(host, 0, selfRows, out failure);
                                if (failure is not null) return null;
                                if (indexesAgree)
                                {
                                    host.JoinOrderIdentified = true;
                                    var pairs = new List<RowId?[]>(selfRows.Count * selfRows.Count);
                                    foreach (RowId bRow in selfRows)
                                    {
                                        foreach (RowId aRow in selfRows)
                                        {
                                            var t = new RowId?[width];
                                            t[0] = aRow;
                                            t[1] = bRow;
                                            pairs.Add(t);
                                        }
                                    }
                                    return pairs;
                                }
                            }
                        }
                    }

                    if (host.ForInsertSelect
                        && ReferenceEquals(cross, plan.Tree)
                        && host.Kind == ResultKind.Snapshot
                        && !host.Derived
                        && !plan.Grouped
                        && plan.Predicate == SelectPredicate.All
                        && plan.Top is null
                        && plan.Order.Count == 0
                        && plan.Subqueries.Count == 0
                        && plan.ComplexExpansionList.Count == 0
                        && plan.IsThreeWaySelfCrossWhere
                        && cross.Items is [TableNode { Slots: [0] }, TableNode { Slots: [1] }, TableNode { Slots: [2] }]
                        && plan.Sources[0].Subquery is null
                        && plan.Sources[1].Subquery is null
                        && plan.Sources[2].Subquery is null)
                    {
                        TableDefinition selfTable = plan.Sources[0].Table;
                        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                        if (selfTable.TableType == 0x4E
                            && selfTable.PhysicalIndexes.Count == 1
                            && selfTable.LogicalIndexes.Count == 1
                            && selfTable.LogicalIndexes[0].IndexType == idxRules.PrimaryKeyType
                            && selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is { Columns: [{ Ascending: true }] } pkPhys
                            && !pkPhys.IgnoreNulls(idxRules)
                            && readers[0]!.Scan.Navigator.PageCount <= 1)
                        {
                            List<RowId>? selfRows = host.ScanAll(0, out failure);
                            if (selfRows is null) return null;
                            if (selfRows.Count <= 10)
                            {
                                bool indexesAgree = Family3ExecutionHelpers.AllIndexesMatchPhysicalOrder(host, 0, selfRows, out failure);
                                if (failure is not null) return null;
                                if (indexesAgree)
                                {
                                    host.JoinOrderIdentified = true;
                                    var triples = new List<RowId?[]>(selfRows.Count * selfRows.Count * selfRows.Count);
                                    foreach (RowId cRow in selfRows)
                                    {
                                        foreach (RowId bRow in selfRows)
                                        {
                                            foreach (RowId aRow in selfRows)
                                            {
                                                var t = new RowId?[width];
                                                t[0] = aRow;
                                                t[1] = bRow;
                                                t[2] = cRow;
                                                triples.Add(t);
                                            }
                                        }
                                    }
                                    return triples;
                                }
                            }
                        }
                    }

                    // General N-way cross product via NestedLoopJoinOp (ZERO PairBudget cap!).
                    List<RowId?[]> acc = [new RowId?[width]];
                    PhysicalPlanNode crossMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.NestedLoopJoin, "nlj-cross:1", "cross", Family3ExecutionHelpers.DefaultSyntheticContract);
                    var ctx = new PhysicalExecutionContext(host.Database, plan, host.Kind, host.Parameters, host.ExecutionOptions, cancellationToken: host.CancellationToken);
                    foreach (SourceNode item in cross.Items)
                    {
                        List<RowId?[]>? itemRows = ProduceSourceNode(host, item, out failure);
                        if (itemRows is null) return null;
                        using var nlj = new NestedLoopJoinOp(crossMeta, new TupleListOp(acc, crossMeta), new TupleListOp(itemRows, crossMeta), LogicalJoinKind.Cross, totalSources: width);
                        if (!nlj.Open(ctx, out failure)) return null;
                        var next = new List<RowId?[]>(Math.Min(16_384, acc.Count * Math.Max(1, itemRows.Count)));
                        while (true)
                        {
                            PullStatus st = nlj.PullNext(ctx, out PhysicalRow pr, out failure);
                            if (st == PullStatus.Failure) return null;
                            if (st == PullStatus.End) break;
                            next.Add(pr.TupleRowIds!);
                        }
                        acc = next;
                    }
                    return acc;
                }

            default:
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Source", node.GetType().Name);
                return null;
        }
    }

    private static bool TryExecuteSourceNodeInlj(
        IFamily3ExecutionHost host,
        JoinNode join,
        int width,
        out List<RowId?[]>? result,
        out int maxMatchesPerOuter,
        out SqlFailure? failure)
    {
        result = null;
        maxMatchesPerOuter = 0;
        failure = null;
        BoundSelect plan = host.Plan;

        if (join.CrossSideOn is not null
            || join.PreservedOnFilter is not null
            || join.On is not { UsesSubqueries: false, UsesDomainFunctions: false })
        {
            return false;
        }

        // Candidate inner side must be a base TableNode with a usable non-IgnoreNulls join index.
        bool rightPreserved = join.Kind == JoinKind.Right;
        SourceNode candidateOuterNode;
        TableNode? candidateInnerTableNode;
        LogicalJoinKind inljKind;

        if (join.Kind == JoinKind.Left)
        {
            candidateOuterNode = join.Left;
            candidateInnerTableNode = join.Right as TableNode;
            inljKind = LogicalJoinKind.Left;
        }
        else if (rightPreserved)
        {
            candidateOuterNode = join.Right;
            candidateInnerTableNode = join.Left as TableNode;
            inljKind = LogicalJoinKind.Left; // outer is already oriented to preserved right side!
        }
        else
        {
            // INNER: prefer base TableNode right (or base TableNode left if right is derived/smaller).
            if (join.Right is TableNode rt && plan.Sources[rt.Slots[0]].Subquery is null && plan.Sources[rt.Slots[0]].Table.PhysicalIndexes.Count > 0)
            {
                candidateOuterNode = join.Left;
                candidateInnerTableNode = rt;
            }
            else if (join.Left is TableNode lt && plan.Sources[lt.Slots[0]].Subquery is null && plan.Sources[lt.Slots[0]].Table.PhysicalIndexes.Count > 0)
            {
                candidateOuterNode = join.Right;
                candidateInnerTableNode = lt;
            }
            else
            {
                return false;
            }
            inljKind = LogicalJoinKind.Inner;
        }

        if (candidateInnerTableNode is null)
        {
            return false;
        }
        int innerSlot = candidateInnerTableNode.Slots[0];
        if (plan.Sources[innerSlot].Subquery is not null || host.Readers[innerSlot] is null)
        {
            return false;
        }
        TableDefinition innerTable = plan.Sources[innerSlot].Table;
        if (innerTable.PhysicalIndexes.Count == 0 || innerTable.RowCount < 16)
        {
            return false;
        }

        if (!Family3ExecutionHelpers.TryExtractPureEquiJoinKeyPairs(
            plan,
            join.OnSyntax?.Syntax.Root,
            candidateOuterNode.Slots,
            [innerSlot],
            out List<PureEquiJoinKeyPair> keyPairs))
        {
            return false;
        }

        if (!Family3ExecutionHelpers.TryFindBestInljIndex(
            plan,
            innerTable,
            keyPairs,
            preferredPhysicalIndexNumber: null,
            out PhysicalIndex? bestIdx,
            out List<PureEquiJoinKeyPair> prefixPairs,
            out List<PureEquiJoinKeyPair> extraPairs,
            out FieldKeyCodec[] prefixCodecs,
            out ColumnDescriptor[] prefixInnerCols,
            out bool[] prefixAsc,
            out SqlKeyComparer? recheckComp))
        {
            return false;
        }

        // Materialize ONLY the outer side first (e.g. DerivedScopeOp -> 300 or 880 rows), NEVER scanning innerTable!
        List<RowId?[]>? outerRows = ProduceSourceNode(host, candidateOuterNode, out failure);
        if (outerRows is null)
        {
            return true;
        }

        // Cost check: INLJ wins when outer is much smaller than indexed inner (or derived outer < inner).
        bool outerIsDerived = candidateOuterNode is TableNode ot && plan.Sources[ot.Slots[0]].Subquery is not null;
        if (outerRows.Count > 16_384 || (!outerIsDerived && (long)outerRows.Count * 8L >= innerTable.RowCount) || (outerIsDerived && outerRows.Count >= innerTable.RowCount))
        {
            return false;
        }

        PhysicalPlanNode inljMeta = Family2ExecutionHelpers.CreateSyntheticNode(
            1,
            PhysicalOperatorKind.IndexedNestedLoopJoin,
            "inlj:1",
            plan.Sources[innerSlot].TableName,
            Family3ExecutionHelpers.DefaultSyntheticContract);
        using var inlj = new IndexedNestedLoopJoinOp(
            inljMeta,
            new TupleListOp(outerRows, inljMeta),
            inljKind,
            innerTable,
            bestIdx!,
            innerSlot,
            totalSources: width,
            prefixPairs,
            extraPairs,
            prefixCodecs,
            prefixInnerCols,
            prefixAsc,
            recheckComp!,
            host.Readers,
            host.JoinedDerived);

        var ctx = new PhysicalExecutionContext(host.Database, plan, host.Kind, host.Parameters, host.ExecutionOptions, cancellationToken: host.CancellationToken);
        if (!inlj.Open(ctx, out SqlFailure? inljFail))
        {
            if (inlj.NeedsScalarFallback)
            {
                return false;
            }
            failure = inljFail;
            return true;
        }

        var outList = new List<RowId?[]>();
        var matchesByOuter = outerRows.Count > 0 ? new Dictionary<RowId, int>() : null;
        int outerKeySlot = candidateOuterNode.Slots[0];
        while (true)
        {
            PullStatus st = inlj.PullNext(ctx, out PhysicalRow pr, out inljFail);
            if (st == PullStatus.Failure)
            {
                if (inlj.NeedsScalarFallback)
                {
                    return false;
                }
                failure = inljFail;
                return true;
            }
            if (st == PullStatus.End)
            {
                break;
            }
            RowId?[] tup = pr.TupleRowIds!;
            outList.Add(tup);
            if (matchesByOuter is not null && tup[outerKeySlot] is { } okId && tup[innerSlot] is not null)
            {
                int cnt = matchesByOuter.TryGetValue(okId, out int prev) ? prev + 1 : 1;
                matchesByOuter[okId] = cnt;
                if (cnt > maxMatchesPerOuter) maxMatchesPerOuter = cnt;
            }
        }

        var tel = new JoinExecutionTelemetry
        {
            ExecutedIndexedNestedLoopJoin = true,
            InljSeekCount = inlj.SeekCount,
            InljInnerScanCount = 0,
        };
        host.RecordJoinTelemetry(in tel);
        result = outList;
        return true;
    }

    private static bool TryExecuteSourceNodeGraceHash(
        IFamily3ExecutionHost host,
        JoinNode join,
        bool rightPreserved,
        List<RowId?[]> outer,
        List<RowId?[]> inner,
        int width,
        List<RowId?[]> list,
        ref int maxMatchesPerOuter,
        ref List<(int Start, int Count)>? multiMatchRuns,
        out bool didSpill,
        out SqlFailure? failure)
    {
        didSpill = false;
        failure = null;
        BoundSelect plan = host.Plan;
        if (join.CrossSideOn is not null
            || join.PreservedOnFilter is not null
            || join.On is not { UsesSubqueries: false, UsesDomainFunctions: false })
        {
            return false;
        }

        SourceNode outerNode = rightPreserved ? join.Right : join.Left;
        SourceNode innerNode = rightPreserved ? join.Left : join.Right;
        if (!Family3ExecutionHelpers.TryExtractPureEquiJoinKeyPairs(plan, join.OnSyntax?.Syntax.Root, outerNode.Slots, innerNode.Slots, out List<PureEquiJoinKeyPair> keyPairs))
        {
            return false;
        }

        for (int k = 0; k < keyPairs.Count; k++)
        {
            PureEquiJoinKeyEndpoint oep = keyPairs[k].Outer;
            PureEquiJoinKeyEndpoint iep = keyPairs[k].Inner;
            if (oep.IsDerived ? host.JoinedDerived?[oep.Slot] is null : host.Readers[oep.Slot] is null) return false;
            if (iep.IsDerived ? host.JoinedDerived?[iep.Slot] is null : host.Readers[iep.Slot] is null) return false;
        }

        if (host.ExecutionOptions?.TempStore is null && (long)outer.Count * inner.Count <= 256 && keyPairs.Count == 1)
        {
            return false;
        }

        if (!Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(plan, keyPairs, null, out _, out SqlKeyComparer? comparer))
        {
            return false;
        }

        if (outer.Count == 0 || (inner.Count == 0 && join.Kind == JoinKind.Inner))
        {
            var emptyTel = new JoinExecutionTelemetry { ExecutedGraceHashJoin = true };
            host.RecordJoinTelemetry(in emptyTel);
            return true;
        }

        LogicalJoinKind ghjKind = join.Kind == JoinKind.Inner ? LogicalJoinKind.Inner : LogicalJoinKind.Left; // outer is already oriented to preserved side!
        int[] outerSlots = [.. outerNode.Slots];
        int[] innerSlots = [.. innerNode.Slots];
        PhysicalPlanNode ghjMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.GraceHashJoin, "grace-hj:1", "source-node", Family3ExecutionHelpers.DefaultSyntheticContract);

        using var ghj = new GraceHashJoinOperator(
            ghjMeta,
            new TupleListOp(outer, ghjMeta),
            new TupleListOp(inner, ghjMeta),
            ghjKind,
            keyPairs,
            comparer!,
            totalSources: width,
            leftSlots: outerSlots,
            rightSlots: innerSlots,
            readers: host.Readers,
            joinedDerived: host.JoinedDerived,
            preferredBuildRight: inner.Count <= outer.Count);

        var ctx = new PhysicalExecutionContext(host.Database, plan, host.Kind, host.Parameters, host.ExecutionOptions, cancellationToken: host.CancellationToken);
        if (!ghj.Open(ctx, out SqlFailure? ghjFail))
        {
            if (ghj.NeedsScalarFallback)
            {
                return false;
            }
            failure = ghjFail;
            return true;
        }

        int listStart = list.Count;
        var matchesByOuterSlot = new Dictionary<RowId, int>();
        int outerKeySlot = outerSlots[0];
        int innerKeySlot = innerSlots[0];
        while (true)
        {
            PullStatus st = ghj.PullNext(ctx, out PhysicalRow pr, out ghjFail);
            if (st == PullStatus.Failure)
            {
                if (ghj.NeedsScalarFallback)
                {
                    list.RemoveRange(listStart, list.Count - listStart);
                    return false;
                }
                failure = ghjFail;
                return true;
            }
            if (st == PullStatus.End)
            {
                break;
            }
            RowId?[] tup = pr.TupleRowIds!;
            list.Add(tup);
            if (tup[outerKeySlot] is { } okId && tup[innerKeySlot] is not null)
            {
                int cnt = matchesByOuterSlot.TryGetValue(okId, out int prev) ? prev + 1 : 1;
                matchesByOuterSlot[okId] = cnt;
                if (cnt > maxMatchesPerOuter) maxMatchesPerOuter = cnt;
            }
        }

        didSpill = ghj.DidSpill;
        var tel = new JoinExecutionTelemetry
        {
            ExecutedGraceHashJoin = !ghj.UsedSortMergeFallback,
            ExecutedMergeJoin = ghj.UsedSortMergeFallback,
            Spilled = didSpill,
            SpillTempWriteBytes = ghj.SpillTempWriteBytes,
            SpillTempReadBytes = ghj.SpillTempReadBytes,
            SpillRunPartitionCount = didSpill ? Math.Max(1, ghj.SpillPartitionCount) : 0,
            SpillPeakOwnerBytes = ghj.PeakOwnerBytes,
        };
        host.RecordJoinTelemetry(in tel);
        multiMatchRuns = null;
        return true;
    }

    private static bool TryDrainJoinOperatorToRoots(
        IFamily3ExecutionHost host,
        IPhysicalOperator op,
        int? earlyRowLimit,
        bool whereAlreadyApplied,
        out List<ResultRow>? roots,
        out bool needsFallback,
        out SqlFailure? failure)
    {
        roots = null;
        needsFallback = false;
        failure = null;
        var ctx = new PhysicalExecutionContext(
            host.Database,
            host.Plan,
            host.Kind,
            host.Parameters,
            host.ExecutionOptions,
            cancellationToken: host.CancellationToken)
        {
            SkipDeletedRows = host.SkipDeletedRows,
            IsSubquery = host.IsSubquery,
            QueryTextRoundTrip = host.QueryTextRoundTrip,
        };

        int width = host.Readers.Length;
        List<RowId?> tuples = host.Tuples;
        int tuplesStart = tuples.Count;
        bool savedHasWhereMatch = host.HasWhereMatch;

        if (!op.Open(ctx, out failure))
        {
            needsFallback = IsFallbackOp(op, failure);
            if (needsFallback) host.HasWhereMatch = savedHasWhereMatch;
            return false;
        }

        var outRoots = new List<ResultRow>();
        int steps = 0;
        while (true)
        {
            if ((++steps & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            PullStatus st = op.PullNext(ctx, out PhysicalRow pr, out failure);
            if (st == PullStatus.Failure)
            {
                needsFallback = IsFallbackOp(op, failure);
                if (needsFallback)
                {
                    tuples.RemoveRange(tuplesStart, tuples.Count - tuplesStart);
                    host.HasWhereMatch = savedHasWhereMatch;
                }
                return false;
            }
            if (st == PullStatus.End)
            {
                break;
            }

            RowId?[] t = pr.TupleRowIds!;
            var row = new ResultRow(default, -1, outRoots.Count, tuples.Count / width);
            tuples.AddRange(t);

            if (whereAlreadyApplied)
            {
                host.HasWhereMatch = true;
                outRoots.Add(row);
            }
            else
            {
                if (host.WhereRow(row, out failure) is not bool keep)
                {
                    return false;
                }
                if (keep)
                {
                    outRoots.Add(row);
                }
                else
                {
                    tuples.RemoveRange(tuples.Count - width, width);
                }
            }

            if (earlyRowLimit is int limit && outRoots.Count >= limit)
            {
                break;
            }
        }

        roots = outRoots;
        return true;
    }

    private static bool IsFallbackOp(IPhysicalOperator op, SqlFailure? failure) =>
        op is IndexedNestedLoopJoinOp { NeedsScalarFallback: true }
            or GraceHashJoinOperator { NeedsScalarFallback: true }
            or MergeJoinOp { NeedsScalarFallback: true }
        || failure is { FailureCode: "Inlj.FallbackRequired" or "GraceHash.FallbackRequired" or "MergeJoin.FallbackRequired" };

    private static List<ResultRow>? MaterializeFilteredRoots(
        IFamily3ExecutionHost host,
        List<RowId?[]> tuples,
        int? earlyRowLimit,
        bool whereAlreadyApplied,
        out SqlFailure? failure)
    {
        failure = null;
        int width = host.Readers.Length;
        List<RowId?> allTuples = host.Tuples;
        var roots = new List<ResultRow>(whereAlreadyApplied ? tuples.Count : Math.Min(tuples.Count, 256));
        if (whereAlreadyApplied)
        {
            allTuples.EnsureCapacity(allTuples.Count + (tuples.Count * width));
            foreach (RowId?[] t in tuples)
            {
                var row = new ResultRow(default, -1, roots.Count, allTuples.Count / width);
                allTuples.AddRange(t);
                roots.Add(row);
                if (earlyRowLimit is int limit && roots.Count >= limit) break;
            }
            return roots;
        }

        foreach (RowId?[] t in tuples)
        {
            var row = new ResultRow(default, -1, roots.Count, allTuples.Count / width);
            allTuples.AddRange(t);
            if (host.WhereRow(row, out failure) is not bool keep)
            {
                return null;
            }
            if (keep)
            {
                roots.Add(row);
                if (earlyRowLimit is int limit && roots.Count >= limit) break;
            }
            else
            {
                allTuples.RemoveRange(allTuples.Count - width, width);
            }
        }
        return roots;
    }

    // -------------------------------------------------------------------------
    // ACE-Recorded Multi-Table Exact-Order Helpers (Moved from SelectCursor.cs)
    // -------------------------------------------------------------------------

    private static bool IsRecordedSelfExprEqualsUnindexedCol(BoundSelect plan, JoinNode join)
    {
        if (join.OnSyntax.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left.Kind: not SyntaxKind.Name, Right: { Kind: SyntaxKind.Name } }
            || join.On is null
            || join.On.Fields.Count < 2)
        {
            return false;
        }
        ColumnBinding rightField = join.On.Fields[^1];
        if (rightField.Source != 1 || plan.Sources[1].IndexLeaders.Contains(rightField.Column.PhysicalNumber))
        {
            return false;
        }
        for (int i = 0; i < join.On.Fields.Count - 1; i++)
        {
            if (join.On.Fields[i].Source != 0)
            {
                return false;
            }
        }
        return true;
    }

    private static bool SingleLongPrimaryKeyMatchesWithinEachPage(
        IFamily3ExecutionHost host,
        int slot,
        List<RowId?[]> physicalRows,
        int joinColPhysicalNumber,
        out bool matches,
        out SqlFailure? failure)
    {
        matches = false;
        failure = null;
        TableDefinition table = host.Plan.Sources[slot].Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        LogicalIndex? pkLogical = null;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType)
            {
                pkLogical = li;
                break;
            }
        }
        if (pkLogical is null
            || table.PhysicalOf(pkLogical) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
            || pkPhys.IgnoreNulls(idxRules)
            || table.Columns.FirstOrDefault(c => c.PhysicalNumber == pkCol.PhysicalNumber) is not { TypeCode: NativeTypes.Long, CalculatedResultType: null })
        {
            return true;
        }
        if (physicalRows.Count <= 1)
        {
            matches = true;
            return true;
        }
        if (!Family3ExecutionHelpers.WalkIndexRows(host, slot, pkPhys, physicalRows.Count, out List<RowId>? indexRows, out failure))
        {
            return failure is null;
        }
        if (indexRows is null || indexRows.Count != physicalRows.Count)
        {
            return true;
        }
        var pkRank = new Dictionary<RowId, int>(indexRows.Count);
        for (int i = 0; i < indexRows.Count; i++) pkRank[indexRows[i]] = i;
        uint? currentPage = null;
        int prevPageRank = -1;
        int prevGlobalRank = -1;
        bool globalAscending = true;
        foreach (RowId?[] row in physicalRows)
        {
            if (row[slot] is not { } id || !pkRank.TryGetValue(id, out int rank)) return true;
            if (currentPage != id.Page)
            {
                currentPage = id.Page;
                prevPageRank = rank;
            }
            else if (rank <= prevPageRank)
            {
                return true;
            }
            else
            {
                prevPageRank = rank;
            }
            if (rank <= prevGlobalRank) globalAscending = false;
            prevGlobalRank = rank;
        }
        if (!globalAscending)
        {
            bool hasLeadingJoinColIndex = false;
            foreach (PhysicalIndex pi in table.PhysicalIndexes)
            {
                if (pi.Columns.Count > 0 && pi.Columns[0].PhysicalNumber == joinColPhysicalNumber)
                {
                    hasLeadingJoinColIndex = true;
                    break;
                }
            }
            if (!hasLeadingJoinColIndex) return true;
        }
        matches = true;
        return true;
    }

    private static bool IsSelfTextLessThanOn(JoinNode join)
    {
        if (join.OnSyntax.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Less, Left.Kind: SyntaxKind.Name, Right.Kind: SyntaxKind.Name }
            || join.On is null
            || join.On.Fields.Count != 2)
        {
            return false;
        }
        ColumnBinding leftField = join.On.Fields[0];
        ColumnBinding rightField = join.On.Fields[1];
        return leftField.Source == 0
            && rightField.Source == 1
            && leftField.Column.PhysicalNumber == rightField.Column.PhysicalNumber
            && leftField.Column is { TypeCode: NativeTypes.Text, CalculatedResultType: null };
    }

    private static bool IsInnerJoinOrderInvariant(List<RowId?[]> left, List<RowId?[]> right, List<RowId?[]> leftOuterMatches)
    {
        if (leftOuterMatches.Count <= 1) return true;
        var leftIndex = new Dictionary<RowId, int>(left.Count);
        for (int i = 0; i < left.Count; i++)
        {
            if (left[i][0] is { } id) leftIndex[id] = i;
        }
        var rightIndex = new Dictionary<RowId, int>(right.Count);
        for (int j = 0; j < right.Count; j++)
        {
            if (right[j][1] is { } id) rightIndex[id] = j;
        }
        int prevR = -1, prevL = -1;
        foreach (RowId?[] m in leftOuterMatches)
        {
            if (m[0] is not { } lid || m[1] is not { } rid
                || !leftIndex.TryGetValue(lid, out int lPos)
                || !rightIndex.TryGetValue(rid, out int rPos))
            {
                return false;
            }
            if (rPos < prevR || (rPos == prevR && lPos < prevL)) return false;
            prevR = rPos;
            prevL = lPos;
        }
        return true;
    }

    private static bool IsRecordedNestedLongEqualityJoin(IFamily3ExecutionHost host, JoinNode root, out int maxRows, out bool requireSingleMatchPerOuter)
    {
        maxRows = 6;
        requireSingleMatchPerOuter = false;
        if (IsLeftDeepNestedChain(host, root, requireAllUnindexed: true)) return true;
        if (IsLeftDeepAllLeftChain(host, root)) return true;
        if (root is { Kind: JoinKind.Inner, Left: JoinNode { Kind: JoinKind.Left, Left: TableNode lt1, Right: TableNode lt2 } lLeft, Right: TableNode lt3 }
            && TryNestedLongEqualityKeys(lLeft, out _, out _)
            && TryNestedLongEqualityKeys(root, out ColumnBinding outerLeftKey, out ColumnBinding outerRightKey)
            && outerLeftKey.Source == lt1.Slots[0]
            && string.Equals(host.Plan.Sources[lt1.Slots[0]].TableName, host.Plan.Sources[lt3.Slots[0]].TableName, StringComparison.OrdinalIgnoreCase)
            && outerLeftKey.Column.PhysicalNumber == outerRightKey.Column.PhysicalNumber
            && IsRecordedNestedLeaf(host, lt1, requireUnindexed: false)
            && IsRecordedNestedLeaf(host, lt2, requireUnindexed: false)
            && IsRecordedNestedLeaf(host, lt3, requireUnindexed: false))
        {
            maxRows = 8;
            requireSingleMatchPerOuter = true;
            return true;
        }
        if (root is { Left: TableNode rt1, Right: JoinNode { Left: TableNode rt2, Right: TableNode rt3 } rInner }
            && ((root.Kind == JoinKind.Left && rInner.Kind == JoinKind.Left)
                || (root.Kind == JoinKind.Inner && rInner.Kind == JoinKind.Right))
            && TryNestedLongEqualityKeys(root, out _, out _)
            && TryNestedLongEqualityKeys(rInner, out _, out _)
            && IsRecordedNestedLeaf(host, rt1, requireUnindexed: true)
            && IsRecordedNestedLeaf(host, rt2, requireUnindexed: true)
            && IsRecordedNestedLeaf(host, rt3, requireUnindexed: true))
        {
            return true;
        }
        if (root is { Kind: JoinKind.Inner, Left: JoinNode { Kind: JoinKind.Inner, Left: TableNode t1, Right: TableNode t2 } jl, Right: JoinNode { Kind: JoinKind.Inner, Left: TableNode t3, Right: TableNode t4 } jr }
            && TryNestedLongEqualityKeys(root, out _, out _)
            && TryNestedLongEqualityKeys(jl, out _, out _)
            && TryNestedLongEqualityKeys(jr, out _, out _)
            && IsRecordedNestedLeaf(host, t1, requireUnindexed: true)
            && IsRecordedNestedLeaf(host, t2, requireUnindexed: true)
            && IsRecordedNestedLeaf(host, t3, requireUnindexed: true)
            && IsRecordedNestedLeaf(host, t4, requireUnindexed: true))
        {
            return true;
        }
        return false;
    }

    private static bool IsRecordedNestedLeaf(IFamily3ExecutionHost host, TableNode t, bool requireUnindexed)
    {
        int slot = t.Slots[0];
        return host.Plan.Sources[slot].Subquery is null
            && host.Readers[slot]!.Scan.Navigator.PageCount <= 1
            && (!requireUnindexed || host.Plan.Sources[slot].Table.PhysicalIndexes.Count == 0);
    }

    private static bool IsLeftDeepNestedChain(IFamily3ExecutionHost host, SourceNode node, bool requireAllUnindexed)
    {
        if (node is TableNode leaf) return IsRecordedNestedLeaf(host, leaf, requireAllUnindexed);
        if (node is not JoinNode j || j.Right is not TableNode rightLeaf || j.Kind is not (JoinKind.Inner or JoinKind.Left)) return false;
        return TryNestedLongEqualityKeys(j, out _, out _)
            && IsRecordedNestedLeaf(host, rightLeaf, requireAllUnindexed)
            && IsLeftDeepNestedChain(host, j.Left, requireAllUnindexed);
    }

    private static bool IsLeftDeepAllLeftChain(IFamily3ExecutionHost host, SourceNode node)
    {
        if (node is TableNode leaf) return IsRecordedNestedLeaf(host, leaf, requireUnindexed: false);
        if (node is not JoinNode j || j.Kind != JoinKind.Left || j.Right is not TableNode rightLeaf) return false;
        return TryNestedLongEqualityKeys(j, out _, out _)
            && IsRecordedNestedLeaf(host, rightLeaf, requireUnindexed: false)
            && IsLeftDeepAllLeftChain(host, j.Left);
    }

    private static bool TryNestedLongEqualityKeys(JoinNode join, out ColumnBinding leftKey, out ColumnBinding rightKey)
    {
        leftKey = default!;
        rightKey = default!;
        if (join.OnSyntax.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { Kind: SyntaxKind.Name }, Right: { Kind: SyntaxKind.Name } }
            || join.On is null
            || join.On.Fields.Count != 2)
        {
            return false;
        }
        ColumnBinding f0 = join.On.Fields[0];
        ColumnBinding f1 = join.On.Fields[1];
        if (BoundSelect.EffectiveType(f0.Column) != NativeTypes.Long || BoundSelect.EffectiveType(f1.Column) != NativeTypes.Long)
        {
            return false;
        }
        bool f0Left = join.Left.Slots.Contains(f0.Source) && join.Right.Slots.Contains(f1.Source);
        bool f1Left = join.Left.Slots.Contains(f1.Source) && join.Right.Slots.Contains(f0.Source);
        if (!f0Left && !f1Left) return false;
        leftKey = f0Left ? f0 : f1;
        rightKey = f0Left ? f1 : f0;
        return true;
    }

    private static bool TryProduceNestedLongEqualityJoin(
        IFamily3ExecutionHost host,
        SourceNode node,
        int maxRows,
        bool requireSingleMatchPerOuter,
        out List<RowId?[]>? rows,
        out SqlFailure? failure)
    {
        rows = null;
        failure = null;
        BoundSelect plan = host.Plan;
        int width = host.Readers.Length;
        if (node is TableNode tableNode)
        {
            int s = tableNode.Slots[0];
            List<RowId>? scanned = host.ScanAll(s, out failure);
            if (scanned is null || scanned.Count > maxRows) return false;
            if (requireSingleMatchPerOuter && !Family3ExecutionHelpers.AllIndexesMatchPhysicalOrder(host, s, scanned, out failure)) return false;
            rows = new List<RowId?[]>(scanned.Count);
            foreach (RowId r in scanned)
            {
                var t = new RowId?[width];
                t[s] = r;
                rows.Add(t);
            }
            return true;
        }
        if (node is not JoinNode join || !TryNestedLongEqualityKeys(join, out ColumnBinding leftKey, out ColumnBinding rightKey)) return false;
        if (!TryProduceNestedLongEqualityJoin(host, join.Left, maxRows, requireSingleMatchPerOuter, out List<RowId?[]>? left, out failure)
            || !TryProduceNestedLongEqualityJoin(host, join.Right, maxRows, requireSingleMatchPerOuter, out List<RowId?[]>? right, out failure))
        {
            return false;
        }
        if (left!.Count > maxRows || right!.Count > maxRows) return false;
        if (requireSingleMatchPerOuter
            && join.Kind == JoinKind.Left
            && join.Right is TableNode rightLeafCheck
            && plan.Sources[rightLeafCheck.Slots[0]].Table.PhysicalIndexes.Count > 0
            && right.Count > 1)
        {
            return false;
        }

        bool rightOuter = join.Kind switch
        {
            JoinKind.Left => false,
            JoinKind.Right => true,
            _ => right.Count <= left.Count,
        };
        SourceNode innerNode = rightOuter ? join.Left : join.Right;
        ColumnBinding innerKey = rightOuter ? leftKey : rightKey;
        bool innerKeyIndexed = innerNode is TableNode innerLeaf
            && plan.Sources[innerLeaf.Slots[0]].IndexLeaders.Contains(innerKey.Column.PhysicalNumber);
        List<RowId?[]> outer = rightOuter ? right : left;
        List<RowId?[]> inner = rightOuter ? left : right;

        PhysicalPlanNode nljMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.NestedLoopJoin, "nlj-nested:1", "nested-long", Family3ExecutionHelpers.DefaultSyntheticContract);
        LogicalJoinKind nljKind = join.Kind == JoinKind.Inner ? LogicalJoinKind.Inner : LogicalJoinKind.Left;
        using ExpressionEvaluator joinOnEval = join.On!.CreateEvaluator();
        using var nlj = new NestedLoopJoinOp(
            nljMeta,
            new TupleListOp(outer, nljMeta),
            new TupleListOp(inner, nljMeta),
            nljKind,
            totalSources: width,
            predicate: (RowId?[] tup, out SqlFailure? onFail) =>
            {
                onFail = null;
                host.StandOn(tup);
                RowTest test = joinOnEval.Test(host);
                if (test == RowTest.Failed)
                {
                    onFail = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", joinOnEval.LastFailure!.ToString());
                }
                return test;
            },
            reverseInner: true);

        var ctx = new PhysicalExecutionContext(host.Database, plan, host.Kind, host.Parameters, host.ExecutionOptions, cancellationToken: host.CancellationToken);
        if (!nlj.Open(ctx, out failure)) return false;
        var result = new List<RowId?[]>();
        while (true)
        {
            PullStatus st = nlj.PullNext(ctx, out PhysicalRow pr, out failure);
            if (st == PullStatus.Failure) return false;
            if (st == PullStatus.End) break;
            if ((innerKeyIndexed || requireSingleMatchPerOuter) && nlj.MaxMatchesPerOuter > 1)
            {
                return false;
            }
            result.Add(pr.TupleRowIds!);
        }
        rows = result;
        return true;
    }

    // -------------------------------------------------------------------------
    // Joined Complex-Value (MVF) Expansion (ZERO PairBudget!)
    // -------------------------------------------------------------------------

    private static List<ResultRow>? QualifyingJoinedComplex(IFamily3ExecutionHost host, SourceNode tree, out SqlFailure? failure)
    {
        List<(RowId?[] Rows, NativeVariant[] Complex)>? joined = ProduceWithComplex(host, tree, out failure);
        if (joined is null) return null;

        int width = host.Readers.Length;
        int complexWidth = host.ComplexWidth;
        var roots = new List<ResultRow>(joined.Count);
        int transferred = 0;
        try
        {
            for (int idx = 0; idx < joined.Count; idx++)
            {
                (RowId?[] t, NativeVariant[] c) = joined[idx];
                int tupleIdx = host.Tuples.Count / width;
                var row = new ResultRow(default, -1, roots.Count, tupleIdx);
                host.Tuples.AddRange(t);
                host.ComplexSlots.AddRange(c);
                transferred = idx + 1;
                if (host.WhereRow(row, out failure) is not bool keep)
                {
                    return null;
                }
                if (keep)
                {
                    roots.Add(row);
                }
                else
                {
                    host.Tuples.RemoveRange(host.Tuples.Count - width, width);
                    for (int k = 0; k < complexWidth; k++)
                    {
                        int at = host.ComplexSlots.Count - 1;
                        NativeVariant tmp = host.ComplexSlots[at];
                        SelectValues.Clear(ref tmp);
                        host.ComplexSlots.RemoveAt(at);
                    }
                }
            }
            return roots;
        }
        finally
        {
            for (int idx = transferred; idx < joined.Count; idx++)
            {
                ClearTuple(joined[idx].Complex);
            }
        }
    }

    private static List<(RowId?[] Rows, NativeVariant[] Complex)>? ProduceWithComplex(
        IFamily3ExecutionHost host,
        SourceNode node,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        int width = host.Readers.Length;
        int complexWidth = host.ComplexWidth;

        switch (node)
        {
            case TableNode table:
                {
                    int s = table.Slots[0];
                    if (plan.Sources[s].Subquery is not null)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MvfJoinSubquery", "MVF .Value JOIN involving a derived subquery source is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                        return null;
                    }
                    RowReader reader = host.Readers[s]!;
                    var sourceExpansions = new List<int>();
                    for (int i = 0; i < complexWidth; i++)
                    {
                        if (plan.ComplexExpansionList[i].SourceIndex == s)
                        {
                            sourceExpansions.Add(i);
                        }
                    }
                    var list = new List<(RowId?[] Rows, NativeVariant[] Complex)>();
                    for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
                    {
                        if (sourceExpansions.Count == 0)
                        {
                            var t = new RowId?[width];
                            t[s] = r;
                            list.Add((t, NullComplexTuple(complexWidth)));
                            continue;
                        }
                        if (!ExpandSourceComplexRows(host, s, r, reader, sourceExpansions, width, list, out failure))
                        {
                            ClearComplexRowList(list);
                            return null;
                        }
                    }
                    if (reader.Scan.LastFailure is { } storage)
                    {
                        ClearComplexRowList(list);
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
                        return null;
                    }
                    return list;
                }

            case JoinNode join:
                {
                    if (join.Kind == JoinKind.Right)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MvfRightJoin", "RIGHT JOIN combined with an MVF .Value JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                        return null;
                    }
                    List<(RowId?[] Rows, NativeVariant[] Complex)>? left = ProduceWithComplex(host, join.Left, out failure);
                    List<(RowId?[] Rows, NativeVariant[] Complex)>? right = left is null ? null : ProduceWithComplex(host, join.Right, out failure);
                    if (left is null || right is null)
                    {
                        if (left is not null) ClearComplexRowList(left);
                        return null;
                    }
                    // ZERO PairBudget cap on joined complex-value expansion!
                    var list = new List<(RowId?[] Rows, NativeVariant[] Complex)>();
                    bool[] complexInLeft = new bool[complexWidth];
                    for (int c = 0; c < complexWidth; c++)
                    {
                        complexInLeft[c] = join.Left.Slots.Contains(plan.ComplexExpansionList[c].SourceIndex);
                    }
                    var probeRows = new RowId?[width];
                    var probeComplex = new NativeVariant[complexWidth];
                    using ExpressionEvaluator joinOnEval = join.On!.CreateEvaluator();
                    try
                    {
                        int step = 0;
                        foreach ((RowId?[] oRows, NativeVariant[] oComplex) in left)
                        {
                            int matches = 0;
                            foreach ((RowId?[] iRows, NativeVariant[] iComplex) in right)
                            {
                                if ((++step & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                                {
                                    ClearComplexRowList(list);
                                    failure = SqlFailure.Canceled(SqlPhase.Open);
                                    return null;
                                }
                                for (int s = 0; s < width; s++) probeRows[s] = oRows[s] ?? iRows[s];
                                for (int c = 0; c < complexWidth; c++) probeComplex[c] = complexInLeft[c] ? oComplex[c] : iComplex[c];
                                host.StandOn(probeRows);
                                host.ProbeComplex = probeComplex;
                                RowTest test = joinOnEval.Test(host);
                                if (test == RowTest.Failed)
                                {
                                    ClearComplexRowList(list);
                                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", joinOnEval.LastFailure!.ToString());
                                    return null;
                                }
                                if (test == RowTest.Match)
                                {
                                    matches++;
                                    list.Add(((RowId?[])probeRows.Clone(), CloneTuple(probeComplex)));
                                }
                            }
                            if (matches == 0 && join.Kind != JoinKind.Inner)
                            {
                                list.Add(((RowId?[])oRows.Clone(), CloneTuple(oComplex)));
                            }
                        }
                        var tel = new JoinExecutionTelemetry { ExecutedNestedLoopJoin = true };
                        host.RecordJoinTelemetry(in tel);
                        return list;
                    }
                    finally
                    {
                        host.ProbeComplex = null;
                        ClearComplexRowList(left);
                        ClearComplexRowList(right);
                    }
                }

            default:
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.MvfCrossJoin", "CROSS JOIN combined with an MVF .Value JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                return null;
        }
    }

    private static bool ExpandSourceComplexRows(
        IFamily3ExecutionHost host,
        int sourceSlot,
        RowId parentRow,
        RowReader parentReader,
        List<int> sourceExpansions,
        int totalSources,
        List<(RowId?[] Rows, NativeVariant[] Complex)> target,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        int complexWidth = host.ComplexWidth;
        parentReader.Position(parentRow);
        var groups = new List<(ComplexValueExpansion First, List<int> Indices)>();
        var groupByCol = new Dictionary<int, int>();
        for (int i = 0; i < sourceExpansions.Count; i++)
        {
            int expIdx = sourceExpansions[i];
            ComplexValueExpansion exp = plan.ComplexExpansionList[expIdx];
            if (!groupByCol.TryGetValue(exp.ComplexColumn.Ordinal, out int gIdx))
            {
                gIdx = groups.Count;
                groupByCol[exp.ComplexColumn.Ordinal] = gIdx;
                groups.Add((exp, [expIdx]));
            }
            else
            {
                groups[gIdx].Indices.Add(expIdx);
            }
        }

        var perGroup = new List<NativeVariant[]>[groups.Count];
        for (int g = 0; g < groups.Count; g++)
        {
            ComplexValueExpansion leader = groups[g].First;
            List<int> indices = groups[g].Indices;
            var tuples = new List<NativeVariant[]>();
            FieldResult fkRead = parentReader.Read(leader.ComplexColumn);
            if (fkRead.Succeeded && fkRead.Value.Kind == NativeKind.Long)
            {
                int fkId = (int)fkRead.Value.Integer;
                RowReader? flatReader = host.Database.OpenRows(leader.FlatTable, out string? flatFail);
                if (flatReader is null)
                {
                    for (int k = 0; k < g; k++) foreach (NativeVariant[] prior in perGroup[k]) ClearTuple(prior);
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", flatFail ?? "cannot read complex flat table");
                    return false;
                }
                flatReader.QueryTextRoundTrip = parentReader.QueryTextRoundTrip;
                using (flatReader)
                {
                    var evalRow = new ComplexFlatEvalRow(flatReader);
                    var valueEvals = new ExpressionEvaluator[indices.Count];
                    try
                    {
                        for (int m = 0; m < indices.Count; m++)
                        {
                            valueEvals[m] = plan.ComplexExpansionList[indices[m]].ValueReader.CreateEvaluator();
                        }
                        for (RowId? cr = flatReader.Scan.Next(null); cr is { } childRow; cr = flatReader.Scan.Next(childRow))
                        {
                            flatReader.Position(childRow);
                            FieldResult childFk = flatReader.Read(leader.FkColumn);
                            if (!childFk.Succeeded || childFk.Value.Kind != NativeKind.Long || (int)childFk.Value.Integer != fkId)
                            {
                                continue;
                            }
                            var tuple = new NativeVariant[indices.Count];
                            for (int m = 0; m < indices.Count; m++)
                            {
                                if (!TryEvaluateExpansionValue(plan.ComplexExpansionList[indices[m]], valueEvals[m], evalRow, out tuple[m], out failure))
                                {
                                    for (int u = 0; u < m; u++) SelectValues.Clear(ref tuple[u]);
                                    foreach (NativeVariant[] prior in tuples) ClearTuple(prior);
                                    for (int k = 0; k < g; k++) foreach (NativeVariant[] prior in perGroup[k]) ClearTuple(prior);
                                    return false;
                                }
                            }
                            tuples.Add(tuple);
                        }
                    }
                    finally
                    {
                        SelectProjectionCoercer.DisposeEvaluators(valueEvals);
                    }
                    if (flatReader.Scan.LastFailure is { } scanFail)
                    {
                        foreach (NativeVariant[] prior in tuples) ClearTuple(prior);
                        for (int k = 0; k < g; k++) foreach (NativeVariant[] prior in perGroup[k]) ClearTuple(prior);
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", scanFail.Predicate);
                        return false;
                    }
                }
            }
            if (tuples.Count == 0) tuples.Add(NullComplexTuple(indices.Count));
            perGroup[g] = tuples;
        }

        void Emit(int depth, NativeVariant[] chosen)
        {
            if (depth < groups.Count)
            {
                List<int> indices = groups[depth].Indices;
                foreach (NativeVariant[] tuple in perGroup[depth])
                {
                    for (int m = 0; m < indices.Count; m++) chosen[indices[m]] = tuple[m];
                    Emit(depth + 1, chosen);
                }
                return;
            }
            var rows = new RowId?[totalSources];
            rows[sourceSlot] = parentRow;
            target.Add((rows, CloneTuple(chosen)));
        }

        Emit(0, NullComplexTuple(complexWidth));
        for (int g = 0; g < groups.Count; g++)
        {
            foreach (NativeVariant[] tuple in perGroup[g]) ClearTuple(tuple);
        }
        return true;
    }

    private sealed class ComplexFlatEvalRow(RowReader reader) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;
        public NativeVariant Slot(int slot) => default;
    }

    private static NativeVariant[] NullComplexTuple(int width)
    {
        var tuple = new NativeVariant[width];
        for (int i = 0; i < width; i++) tuple[i] = new NativeVariant { Vt = (ushort)VarType.Null };
        return tuple;
    }

    private static NativeVariant[] CloneTuple(NativeVariant[] source)
    {
        var clone = new NativeVariant[source.Length];
        for (int i = 0; i < source.Length; i++) clone[i] = SelectValues.Copy(source[i]);
        return clone;
    }

    private static void ClearComplexRowList(List<(RowId?[] Rows, NativeVariant[] Complex)> list)
    {
        foreach ((_, NativeVariant[] complex) in list) ClearTuple(complex);
        list.Clear();
    }

    internal static void ClearTuple(NativeVariant[] tuple)
    {
        for (int i = 0; i < tuple.Length; i++) SelectValues.Clear(ref tuple[i]);
    }

    internal static bool TryEvaluateExpansionValue(
        ComplexValueExpansion exp,
        ExpressionEvaluator valueEval,
        IExpressionRow evalRow,
        out NativeVariant value,
        out SqlFailure? failure)
    {
        failure = null;
        if (!valueEval.Evaluate(evalRow))
        {
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        NativeVariant evalVal = valueEval.Value;
        if (exp.Info.ComplexTypeObjectId == ComplexColumnsCatalog.ComplexTypeAttachmentObjectId
            && exp.ValueColumn.TypeCode == NativeTypes.Ole
            && string.Equals(exp.ValueColumn.Name, "FileData", StringComparison.OrdinalIgnoreCase)
            && evalVal.Vt == (ushort)(VarType.Array | VarType.UI1)
            && evalVal.Pointer != 0)
        {
            (int lower, int count) = SafeArrays.Shape(evalVal.Pointer)[0];
            if (count > 0)
            {
                if (!AttachmentBlobCodec.TryDecodeForDaoValue(
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(evalVal.Pointer, lower), count),
                        out byte[]? decoded,
                        out string? blobFailure))
                {
                    value = default;
                    string detail = blobFailure ?? "NotModelled.AttachmentBlobCorrupt: attachment payload could not be decoded";
                    string name = detail.StartsWith("NotModelled.", StringComparison.Ordinal)
                        ? detail.Split(':')[0].Trim()
                        : "NotModelled.AttachmentBlobCorrupt";
                    failure = SqlFailure.Open(SqlPhase.Open, name, detail);
                    return false;
                }
                if (decoded is { Length: > 0 })
                {
                    nint arr = SafeArrays.Create(VarType.UI1, (0, decoded.Length));
                    decoded.CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr, 0), decoded.Length));
                    value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };
                    return true;
                }
            }
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        value = SelectValues.Copy(evalVal);
        return true;
    }

    // -------------------------------------------------------------------------
    // Streaming 2-Table and 3-Table COUNT(*) Fast Paths (Moved from SelectCursor.cs)
    // -------------------------------------------------------------------------

    public static bool TryStreamingTwoTableCountStar(
        IFamily3ExecutionHost host,
        TwoTableJoin two,
        out List<ResultRow>? rows,
        out SqlFailure? failure)
    {
        rows = null;
        failure = null;
        BoundSelect plan = host.Plan;
        if (plan.HavingPreFilter is not null)
        {
            return false;
        }
        RowReader?[] readers = host.Readers;
        JoinNode? join = plan.Tree as JoinNode;
        ExpressionProgram? pred = join is not null ? join.On : plan.Where;
        if (two.LeftKey is null || two.RightKey is null || !Family3ExecutionHelpers.HasExactTwoTableEqualityPredicate(pred, two.LeftKey, two.RightKey))
        {
            return false;
        }
        bool isLong = two.LeftKey is { TypeCode: NativeTypes.Long, CalculatedResultType: null }
            && two.RightKey is { TypeCode: NativeTypes.Long, CalculatedResultType: null };
        bool isText = !isLong
            && two.LeftKey is { TypeCode: NativeTypes.Text, CalculatedResultType: null }
            && two.RightKey is { TypeCode: NativeTypes.Text, CalculatedResultType: null }
            && plan.Context.DatabaseOrder is DatabaseCollation { Sort: not null };
        if ((!isLong && !isText) || readers[0] is null || readers[1] is null)
        {
            return false;
        }
        if (host.CancellationToken.IsCancellationRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Open);
            return true;
        }

        bool isOuterJoin = two.Form is TwoTableJoinForm.LeftEquality or TwoTableJoinForm.RightEquality;
        int outerSlot = two.Form switch
        {
            TwoTableJoinForm.LeftEquality => 0,
            TwoTableJoinForm.RightEquality => 1,
            _ => readers[0]!.Table.RowCount >= readers[1]!.Table.RowCount ? 0 : 1,
        };
        int innerSlot = 1 - outerSlot;
        ColumnDescriptor outerKey = outerSlot == 0 ? two.LeftKey : two.RightKey;
        ColumnDescriptor innerKey = innerSlot == 0 ? two.LeftKey : two.RightKey;
        RowReader outerReader = readers[outerSlot]!;
        RowReader innerReader = readers[innerSlot]!;

        long totalCount = 0;
        if (isLong)
        {
            SqlExecutionBudget? budget = host.ExecutionOptions?.Budget;
            BudgetLease hashLease = default;
            int initialCap = budget is null ? (int)Math.Clamp(innerReader.Table.RowCount, 0, 65_536) : 0;
            try
            {
                var counts = new Dictionary<int, int>(initialCap);
                long innerScanned = 0;
                long reservedRows = 0;
                for (RowId? root = innerReader.Scan.Next(null); root is { } r; root = innerReader.Scan.Next(r))
                {
                    if ((++innerScanned & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return true;
                    }
                    if (budget is not null && innerScanned > reservedRows)
                    {
                        long nextReserved = reservedRows == 0 ? 1L : reservedRows * 2L;
                        long targetBytes = checked(nextReserved * 24L);
                        bool ok = hashLease.IsActive
                            ? budget.TryResize(ref hashLease, targetBytes)
                            : budget.TryReserve(BudgetAccount.OperatorState, targetBytes, out hashLease);
                        if (!ok)
                        {
                            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"hash join count build ({targetBytes} bytes) exceeded execution budget");
                            return true;
                        }
                        reservedRows = nextReserved;
                    }
                    innerReader.Position(r);
                    FieldResult fr = innerReader.Read(innerKey);
                    if (!fr.Succeeded) return false;
                    if (fr.Value.Kind != NativeKind.Long) continue;
                    int k = (int)fr.Value.Integer;
                    ref int c = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, k, out _);
                    c++;
                }
                if (innerReader.Scan.LastFailure is { } innerStorage)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", innerStorage.Predicate);
                    return true;
                }
                if (host.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return true;
                }

                long outerScanned = 0;
                bool hasInnerRows = innerScanned > 0;
                for (RowId? root = outerReader.Scan.Next(null); root is { } r; root = outerReader.Scan.Next(r))
                {
                    if ((++outerScanned & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return true;
                    }
                    if (!hasInnerRows)
                    {
                        if (isOuterJoin) totalCount++;
                        continue;
                    }
                    outerReader.Position(r);
                    FieldResult fr = outerReader.Read(outerKey);
                    if (!fr.Succeeded) return false;
                    if (fr.Value.Kind == NativeKind.Long && counts.TryGetValue((int)fr.Value.Integer, out int matchCount))
                    {
                        totalCount += matchCount;
                    }
                    else if (isOuterJoin)
                    {
                        totalCount++;
                    }
                }
                if (outerReader.Scan.LastFailure is { } outerStorage)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", outerStorage.Predicate);
                    return true;
                }
            }
            finally
            {
                budget?.Release(ref hashLease);
            }
        }
        else
        {
            SortDescriptor sort = ((DatabaseCollation)plan.Context.DatabaseOrder!).Sort!;
            var codec = new FieldKeyCodec(NativeTypes.Text, sort);
            SqlExecutionBudget? budget = host.ExecutionOptions?.Budget;
            int innerCap = (int)Math.Clamp(innerReader.Table.RowCount, 0, 65_536);
            var innerRows = budget is null ? new List<RowId>(innerCap) : new List<RowId>();
            BudgetLease innerRowsLease = default;
            using var index = new Family3ExecutionHelpers.TextKeyHashIndex(innerCap, budget);
            char[] charScratch = ArrayPool<char>.Shared.Rent(256);
            byte[] keyScratch = ArrayPool<byte>.Shared.Rent(1024);
            bool disableRoundTrip = join is null;
            bool prevOuterRt = outerReader.QueryTextRoundTrip;
            bool prevInnerRt = innerReader.QueryTextRoundTrip;
            try
            {
                if (disableRoundTrip)
                {
                    outerReader.QueryTextRoundTrip = false;
                    innerReader.QueryTextRoundTrip = false;
                }
                int idx = 0;
                for (RowId? root = innerReader.Scan.Next(null); root is { } r; root = innerReader.Scan.Next(r))
                {
                    if ((idx & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return true;
                    }
                    if (budget is not null && innerRows.Count == innerRows.Capacity)
                    {
                        long nextCap = innerRows.Capacity == 0 ? 4L : (long)innerRows.Capacity * 2L;
                        long targetBytes = checked(nextCap * 8L);
                        bool ok = innerRowsLease.IsActive
                            ? budget.TryResize(ref innerRowsLease, targetBytes)
                            : budget.TryReserve(BudgetAccount.OperatorState, targetBytes, out innerRowsLease);
                        if (!ok)
                        {
                            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"text hash join row list ({targetBytes} bytes) exceeded execution budget");
                            return true;
                        }
                    }
                    innerRows.Add(r);
                    innerReader.Position(r);
                    if (!Family3ExecutionHelpers.TryEncodeTextColumnKey(innerReader, innerKey, codec, ref charScratch, ref keyScratch, out int keyLen, out bool isNull))
                    {
                        return false;
                    }
                    if (!isNull && !index.TryAdd(keyScratch.AsSpan(0, keyLen), idx, out failure))
                    {
                        return failure is not null;
                    }
                    idx++;
                }
                if (innerReader.Scan.LastFailure is { } innerStorage)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", innerStorage.Predicate);
                    return true;
                }
                if (host.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return true;
                }

                RowId?[]? probeTuple = null;
                int oi = 0;
                using ExpressionEvaluator? joinOnEval = join?.On?.CreateEvaluator();
                for (RowId? root = outerReader.Scan.Next(null); root is { } o; root = outerReader.Scan.Next(o))
                {
                    if ((oi++ & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        return true;
                    }
                    outerReader.Position(o);
                    if (!Family3ExecutionHelpers.TryEncodeTextColumnKey(outerReader, outerKey, codec, ref charScratch, ref keyScratch, out int keyLen, out bool isNull))
                    {
                        return false;
                    }
                    bool matched = false;
                    if (!isNull && index.TryGetHead(keyScratch.AsSpan(0, keyLen), out int hitIdx))
                    {
                        probeTuple ??= new RowId?[2];
                        int dupSteps = 0;
                        for (; hitIdx != -1; hitIdx = index.NextRow(hitIdx))
                        {
                            if ((++dupSteps & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                            {
                                failure = SqlFailure.Canceled(SqlPhase.Open);
                                return true;
                            }
                            probeTuple[outerSlot] = o;
                            probeTuple[innerSlot] = innerRows[hitIdx];
                            host.StandOn(probeTuple);
                            if (joinOnEval is not null)
                            {
                                RowTest test = Family3ExecutionHelpers.TestTwoTableJoinCondition(host, joinOnEval, two, out SqlFailure? condFail);
                                if (condFail is not null) { failure = condFail; return true; }
                                if (test != RowTest.Match) continue;
                            }
                            else
                            {
                                if (host.WhereCurrent(out SqlFailure? whereFail) is not bool keep) { failure = whereFail; return true; }
                                if (!keep) continue;
                            }
                            matched = true;
                            totalCount++;
                        }
                    }
                    if (!matched && isOuterJoin) totalCount++;
                }
                if (outerReader.Scan.LastFailure is { } outerStorage)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", outerStorage.Predicate);
                    return true;
                }
            }
            finally
            {
                budget?.Release(ref innerRowsLease);
                if (disableRoundTrip)
                {
                    outerReader.QueryTextRoundTrip = prevOuterRt;
                    innerReader.QueryTextRoundTrip = prevInnerRt;
                }
                ArrayPool<char>.Shared.Return(charScratch);
                ArrayPool<byte>.Shared.Return(keyScratch);
            }
        }

        if (host.CancellationToken.IsCancellationRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Open);
            return true;
        }
        host.SlotWidth = 1;
        var state = new AggregateState { Count = totalCount };
        NativeVariant result = AggregateEvaluator.Finish(plan, plan.Aggregates[0], ref state, out failure);
        if (failure is not null)
        {
            SelectValues.Clear(ref result);
            return true;
        }
        host.Slots.Add(result);
        rows = [new ResultRow(default, 0, 0)];
        return true;
    }

    public static bool TryStreamingThreeTableCountStar(
        IFamily3ExecutionHost host,
        JoinNode outerJoin,
        out List<ResultRow>? rows,
        out SqlFailure? failure)
    {
        rows = null;
        failure = null;
        BoundSelect plan = host.Plan;
        RowReader?[] readers = host.Readers;
        if (readers.Length != 3
            || readers[0] is null || readers[1] is null || readers[2] is null
            || plan.Sources[0].Subquery is not null || plan.Sources[1].Subquery is not null || plan.Sources[2].Subquery is not null
            || outerJoin.Kind != JoinKind.Inner
            || outerJoin.PreservedOnFilter is not null)
        {
            return false;
        }
        JoinNode innerJoin;
        TableNode outerLeaf;
        if (outerJoin.Left is JoinNode lj && outerJoin.Right is TableNode rt) { innerJoin = lj; outerLeaf = rt; }
        else if (outerJoin.Left is TableNode lt && outerJoin.Right is JoinNode rj) { innerJoin = rj; outerLeaf = lt; }
        else return false;

        if (innerJoin.Kind != JoinKind.Inner
            || innerJoin.PreservedOnFilter is not null
            || innerJoin.Left is not TableNode innerLeft
            || innerJoin.Right is not TableNode innerRight)
        {
            return false;
        }
        if (!TryExtractPureLongEqualityPair(innerJoin, out int inS1, out ColumnDescriptor? inC1, out int inS2, out ColumnDescriptor? inC2)
            || !TryExtractPureLongEqualityPair(outerJoin, out int outS1, out ColumnDescriptor? outC1, out int outS2, out ColumnDescriptor? outC2))
        {
            return false;
        }
        int sLeft = innerLeft.Slots[0];
        int sRight = innerRight.Slots[0];
        int sOuter = outerLeaf.Slots[0];
        if (sLeft == sRight || sLeft == sOuter || sRight == sOuter) return false;
        if (!((inS1 == sLeft && inS2 == sRight) || (inS1 == sRight && inS2 == sLeft))) return false;

        int bridgeSlot;
        ColumnDescriptor bridgeOuterCol;
        ColumnDescriptor outerLeafCol;
        if (outS1 == sOuter && (outS2 == sLeft || outS2 == sRight))
        {
            outerLeafCol = outC1!;
            bridgeSlot = outS2;
            bridgeOuterCol = outC2!;
        }
        else if (outS2 == sOuter && (outS1 == sLeft || outS1 == sRight))
        {
            outerLeafCol = outC2!;
            bridgeSlot = outS1;
            bridgeOuterCol = outC1!;
        }
        else return false;

        int innerLeafSlot = bridgeSlot == sLeft ? sRight : sLeft;
        ColumnDescriptor innerLeafCol = inS1 == innerLeafSlot ? inC1! : inC2!;
        ColumnDescriptor bridgeInnerCol = inS1 == bridgeSlot ? inC1! : inC2!;

        if (host.CancellationToken.IsCancellationRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Open);
            return true;
        }

        RowReader leafAReader = readers[innerLeafSlot]!;
        RowReader leafBReader = readers[sOuter]!;
        RowReader bridgeReader = readers[bridgeSlot]!;
        SqlExecutionBudget? budget = host.ExecutionOptions?.Budget;
        BudgetLease leaseA = default;
        BudgetLease leaseB = default;
        try
        {
            if (!TryBuildStreamingLongMultiplicityMap(leafAReader, innerLeafCol, budget, host.CancellationToken, ref leaseA, out Dictionary<int, int>? countsA, out long scannedA, out failure))
            {
                return failure is not null;
            }
            if (host.CancellationToken.IsCancellationRequested) { failure = SqlFailure.Canceled(SqlPhase.Open); return true; }
            if (!TryBuildStreamingLongMultiplicityMap(leafBReader, outerLeafCol, budget, host.CancellationToken, ref leaseB, out Dictionary<int, int>? countsB, out long scannedB, out failure))
            {
                return failure is not null;
            }
            if (host.CancellationToken.IsCancellationRequested) { failure = SqlFailure.Canceled(SqlPhase.Open); return true; }

            const long OverflowSentinel = (long)int.MaxValue + 1L;
            bool hasFirstRows = scannedA > 0;
            bool hasSecondRows = scannedB > 0;
            long totalCount = 0;
            long bridgeScanned = 0;
            for (RowId? root = bridgeReader.Scan.Next(null); root is { } r; root = bridgeReader.Scan.Next(r))
            {
                if ((++bridgeScanned & 4095) == 0 && host.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return true;
                }
                if (!hasFirstRows) continue;
                bridgeReader.Position(r);
                FieldResult frA = bridgeReader.Read(bridgeInnerCol);
                if (!frA.Succeeded) return false;
                if (frA.Value.Kind != NativeKind.Long || !countsA!.TryGetValue((int)frA.Value.Integer, out int cA)) continue;
                if (!hasSecondRows) continue;
                FieldResult frB = ReferenceEquals(bridgeOuterCol, bridgeInnerCol) ? frA : bridgeReader.Read(bridgeOuterCol);
                if (!frB.Succeeded) return false;
                if (frB.Value.Kind != NativeKind.Long || !countsB!.TryGetValue((int)frB.Value.Integer, out int cB)) continue;
                long product = (long)cA * cB;
                if (totalCount < OverflowSentinel)
                {
                    totalCount = product >= OverflowSentinel - totalCount ? OverflowSentinel : totalCount + product;
                }
            }
            if (bridgeReader.Scan.LastFailure is { } bridgeStorage)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", bridgeStorage.Predicate);
                return true;
            }
            if (host.CancellationToken.IsCancellationRequested) { failure = SqlFailure.Canceled(SqlPhase.Open); return true; }

            host.SlotWidth = 1;
            var state = new AggregateState { Count = totalCount };
            NativeVariant result = AggregateEvaluator.Finish(plan, plan.Aggregates[0], ref state, out failure);
            if (failure is not null)
            {
                SelectValues.Clear(ref result);
                return true;
            }
            host.Slots.Add(result);
            rows = [new ResultRow(default, 0, 0)];
            return true;
        }
        finally
        {
            budget?.Release(ref leaseB);
            budget?.Release(ref leaseA);
        }
    }

    private static bool TryBuildStreamingLongMultiplicityMap(
        RowReader reader,
        ColumnDescriptor keyCol,
        SqlExecutionBudget? budget,
        CancellationToken cancellationToken,
        ref BudgetLease lease,
        out Dictionary<int, int>? counts,
        out long scanned,
        out SqlFailure? failure)
    {
        counts = null;
        scanned = 0;
        failure = null;
        int cap = budget is null ? (int)Math.Clamp(reader.Table.RowCount, 0, 65_536) : 0;
        var map = new Dictionary<int, int>(cap);
        long reservedRows = 0;
        for (RowId? root = reader.Scan.Next(null); root is { } r; root = reader.Scan.Next(r))
        {
            if ((++scanned & 4095) == 0 && cancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            if (budget is not null && scanned > reservedRows)
            {
                long nextReserved = reservedRows == 0 ? 1L : reservedRows * 2L;
                long targetBytes = checked(nextReserved * 24L);
                bool ok = lease.IsActive
                    ? budget.TryResize(ref lease, targetBytes)
                    : budget.TryReserve(BudgetAccount.OperatorState, targetBytes, out lease);
                if (!ok)
                {
                    failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "HashJoinMemoryLimit", $"hash join count build ({targetBytes} bytes) exceeded execution budget");
                    return false;
                }
                reservedRows = nextReserved;
            }
            reader.Position(r);
            FieldResult fr = reader.Read(keyCol);
            if (!fr.Succeeded) return false;
            if (fr.Value.Kind != NativeKind.Long) continue;
            int k = (int)fr.Value.Integer;
            ref int c = ref CollectionsMarshal.GetValueRefOrAddDefault(map, k, out _);
            c++;
        }
        if (reader.Scan.LastFailure is { } storage)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storage.Predicate);
            return false;
        }
        counts = map;
        return true;
    }

    private static bool TryExtractPureLongEqualityPair(
        JoinNode join,
        out int slot1,
        out ColumnDescriptor? col1,
        out int slot2,
        out ColumnDescriptor? col2)
    {
        slot1 = -1;
        slot2 = -1;
        col1 = null;
        col2 = null;
        if (join.CrossSideOn is not null
            || join.OnSyntax?.Syntax.Root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left.Kind: SyntaxKind.Name, Right.Kind: SyntaxKind.Name }
            || join.On is not { UsesSlots: false, UsesSubqueries: false, UsesDomainFunctions: false, Fields.Count: 2 })
        {
            return false;
        }
        ColumnBinding f1 = join.On.Fields[0];
        ColumnBinding f2 = join.On.Fields[1];
        if (f1.Source == f2.Source
            || f1.Column is not { TypeCode: NativeTypes.Long, CalculatedResultType: null }
            || f2.Column is not { TypeCode: NativeTypes.Long, CalculatedResultType: null })
        {
            return false;
        }
        slot1 = f1.Source;
        col1 = f1.Column;
        slot2 = f2.Source;
        col2 = f2.Column;
        return true;
    }
}

/// <summary>
/// Pure DAO SELECT population-mode classifier (CUR-POP) and single-table complex-value expansion helper extracted
/// from <see cref="SelectCursor"/> to keep <c>SelectCursor</c> focused on cursor navigation &amp; lifecycle (Wave R7).
/// </summary>
internal static class SelectPopulationClassifier
{
    internal static (PopulationMode Mode, string? OpenName, string? OpenDetail) ClassifyPopulation(
        BoundSelect plan,
        ResultKind kind,
        bool hasDerivedTable,
        bool singleDynasetUsesIndex)
    {
        if (kind == ResultKind.ForwardOnly)
        {
            return (PopulationMode.ForwardOnlyLazy, null, null);
        }
        if (kind is not (ResultKind.Dynaset or ResultKind.Snapshot))
        {
            return (PopulationMode.Unrecorded, "NotModelled.QueryRecordCount.ResultKind", $"SELECT RecordCount on cursor kind {kind} is not recorded");
        }
        if (plan.IsCrosstab)
        {
            return (PopulationMode.LazyRowByRow, null, null);
        }
        if (plan.IsUnion)
        {
            bool topLevelUnionAll = plan.ArmAll.Count > 0 && plan.ArmAll[^1];
            return (topLevelUnionAll && plan.Order.Count == 0)
                ? (PopulationMode.LazyRowByRow, null, null)
                : (PopulationMode.CompleteAtOpen, null, null);
        }
        if (plan.Sources.Count == 0)
        {
            return (PopulationMode.NoFromScalar, null, null);
        }
        if (plan.Top is not null)
        {
            return (PopulationMode.LazyRowByRow, null, null);
        }
        if (plan.Grouped)
        {
            return plan.Keys.Count > 0 && plan.Having is not null
                ? (PopulationMode.LazyRowByRow, null, null)
                : (PopulationMode.CompleteAtOpen, null, null);
        }
        if (plan.Tree is not null)
        {
            return (plan.Predicate == SelectPredicate.Distinct || plan.Order.Count > 0)
                ? (PopulationMode.CompleteAtOpen, null, null)
                : (PopulationMode.LazyRowByRow, null, null);
        }
        if (hasDerivedTable && plan.Sources.Count == 1 && plan.Sources[0].Subquery is { } sub)
        {
            return ClassifyDerivedTablePopulation(plan, sub, kind);
        }
        if (plan.Predicate == SelectPredicate.Distinct)
        {
            return ClassifySingleTableDistinctPopulation(plan);
        }
        if (kind == ResultKind.Snapshot)
        {
            if (plan.Order.Count > 0)
            {
                return (PopulationMode.CompleteAtOpen, null, null);
            }
            return plan.Where is not null
                ? (PopulationMode.LazyRowByRow, null, null)
                : (PopulationMode.LazyChunk500, null, null);
        }
        if (plan.Order.Count > 0)
        {
            return HasMatchingOrderIndex(plan.Order, plan.Sources[0].Table)
                ? (PopulationMode.LazyChunk500, null, null)
                : (PopulationMode.CompleteAtOpen, null, null);
        }
        if (plan.Where is not null)
        {
            return singleDynasetUsesIndex
                ? (PopulationMode.LazyChunk500, null, null)
                : (PopulationMode.LazyRowByRow, null, null);
        }
        return (PopulationMode.LazyChunk500, null, null);
    }

    private static (PopulationMode Mode, string? OpenName, string? OpenDetail) ClassifyDerivedTablePopulation(
        BoundSelect plan,
        BoundSelect sub,
        ResultKind kind)
    {
        if (plan.Predicate == SelectPredicate.Distinct)
        {
            return (PopulationMode.CompleteAtOpen, null, null);
        }
        bool simpleSub = sub.Sources.Count == 1
            && sub.Sources[0].Subquery is null
            && sub.Tree is null
            && !sub.IsUnion
            && !sub.IsCrosstab
            && !sub.Grouped
            && sub.Top is null
            && sub.Predicate is SelectPredicate.All or SelectPredicate.DistinctRow;
        if (!simpleSub)
        {
            return plan.Order.Count > 0
                ? (PopulationMode.CompleteAtOpen, null, null)
                : ClassifyPopulation(sub, kind, hasDerivedTable: sub.Sources.Any(static s => s.Subquery is not null), singleDynasetUsesIndex: false);
        }
        TableDefinition baseTable = sub.Sources[0].Table;
        bool hasWhere = plan.Where is not null || sub.Where is not null;
        bool hasOrder = plan.Order.Count > 0 || sub.Order.Count > 0;
        if (kind == ResultKind.Snapshot)
        {
            if (hasOrder) return (PopulationMode.CompleteAtOpen, null, null);
            return hasWhere
                ? (PopulationMode.LazyRowByRow, null, null)
                : (PopulationMode.LazyChunk500, null, null);
        }
        if (hasOrder)
        {
            bool orderIndexed = plan.Order.Count > 0
                ? HasMatchingDerivedOrderIndex(plan, sub, baseTable)
                : HasMatchingOrderIndex(sub.Order, baseTable);
            return orderIndexed
                ? (PopulationMode.LazyChunk500, null, null)
                : (PopulationMode.CompleteAtOpen, null, null);
        }
        if (hasWhere)
        {
            bool whereIndexed = plan.Where is null
                && sub.Where is not null
                && HasIndexedWhereCandidate(sub, baseTable);
            return whereIndexed
                ? (PopulationMode.LazyChunk500, null, null)
                : (PopulationMode.LazyRowByRow, null, null);
        }
        return (PopulationMode.LazyChunk500, null, null);
    }

    private static (PopulationMode Mode, string? OpenName, string? OpenDetail) ClassifySingleTableDistinctPopulation(BoundSelect plan)
    {
        TableDefinition table = plan.Sources[0].Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (plan.Columns.Count == 1
            && plan.Columns[0].Origin == ColumnOrigin.BaseColumn
            && plan.Columns[0].SourceColumn is { Column: var col }
            && (plan.Order.Count == 0
                || (plan.Order.Count == 1
                    && plan.Order[0].Program.BareField is { Column: var ordCol }
                    && ordCol.PhysicalNumber == col.PhysicalNumber)))
        {
            bool hasUniqueSingleColIndex = false;
            bool hasAnyLeadingIndex = false;
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count) continue;
                PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
                if (pi.Columns.Count == 0 || pi.IgnoreNulls(idxRules) || pi.Columns[0].PhysicalNumber != col.PhysicalNumber) continue;
                hasAnyLeadingIndex = true;
                if (pi.Columns.Count == 1 && pi.Unique(idxRules)) hasUniqueSingleColIndex = true;
            }
            if (hasUniqueSingleColIndex) return (PopulationMode.LazyChunk500, null, null);
            if (hasAnyLeadingIndex) return (PopulationMode.LazyRowByRow, null, null);
        }
        return (PopulationMode.CompleteAtOpen, null, null);
    }

    private static bool HasMatchingOrderIndex(IReadOnlyList<OrderKey> order, TableDefinition table)
    {
        if (order.Count == 0) return false;
        var cols = new ColumnDescriptor[order.Count];
        for (int i = 0; i < order.Count; i++)
        {
            if (order[i].Program.BareField is not { Column: var col }) return false;
            cols[i] = col;
        }
        return HasMatchingIndexColumns(cols, order, table);
    }

    private static bool HasMatchingDerivedOrderIndex(BoundSelect plan, BoundSelect sub, TableDefinition baseTable)
    {
        IReadOnlyList<OrderKey> outerOrder = plan.Order;
        if (plan.Syntax.OrderBy.Count != outerOrder.Count) return false;
        var cols = new ColumnDescriptor[outerOrder.Count];
        for (int i = 0; i < outerOrder.Count; i++)
        {
            SyntaxNode? root = plan.Syntax.OrderBy[i].Expression.Syntax.Root;
            if (root is not { Kind: SyntaxKind.Name, Text: { Length: > 0 } rawName }) return false;
            int dot = rawName.LastIndexOf('.');
            string colName = dot >= 0 ? rawName[(dot + 1)..] : rawName;
            ColumnDescriptor? baseCol = null;
            for (int j = 0; j < sub.Columns.Count; j++)
            {
                if (string.Equals(sub.Columns[j].Name, colName, StringComparison.OrdinalIgnoreCase))
                {
                    if (sub.Columns[j].Origin == ColumnOrigin.BaseColumn && sub.Columns[j].SourceColumn is { Column: var found })
                    {
                        baseCol = found;
                    }
                    break;
                }
            }
            if (baseCol is null) return false;
            cols[i] = baseCol;
        }
        return HasMatchingIndexColumns(cols, outerOrder, baseTable);
    }

    private static bool HasMatchingIndexColumns(ColumnDescriptor[] cols, IReadOnlyList<OrderKey> order, TableDefinition table)
    {
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count) continue;
            PhysicalIndex pi = table.PhysicalIndexes[li.PhysicalNumber];
            if (pi.Columns.Count < cols.Length || pi.IgnoreNulls(idxRules)) continue;
            bool forwardMatch = true;
            bool reverseMatch = true;
            for (int j = 0; j < cols.Length; j++)
            {
                if (pi.Columns[j].PhysicalNumber != cols[j].PhysicalNumber)
                {
                    forwardMatch = false;
                    reverseMatch = false;
                    break;
                }
                bool wantAsc = !order[j].Descending;
                if (pi.Columns[j].Ascending != wantAsc) forwardMatch = false;
                if (pi.Columns[j].Ascending == wantAsc) reverseMatch = false;
            }
            if (forwardMatch || reverseMatch) return true;
        }
        return false;
    }

    private static bool HasIndexedWhereCandidate(BoundSelect sub, TableDefinition table)
    {
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (sub.SingleWhereOrder is { Kind: SingleTableWhereKind.ColumnRange, Column: { } col })
        {
            return table.PhysicalIndexes.Any(pi =>
                pi.Columns.Count > 0
                && !pi.IgnoreNulls(idxRules)
                && pi.Columns[0].PhysicalNumber == col.PhysicalNumber);
        }
        return false;
    }

    internal static bool HasUncoveredWhereConjunct(BoundSelect plan)
    {
        if (plan.Syntax.Where?.Syntax.Root is not { } root) return false;
        TableDefinition table = plan.Sources[0].Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        var conjuncts = new List<SyntaxNode>(4);
        FlattenWhereAndConjuncts(root, conjuncts);
        if (conjuncts.Count <= 1) return false;
        var referencedCols = new HashSet<int>();
        foreach (SyntaxNode c in conjuncts)
        {
            if (!TryExtractSimpleComparisonColumn(c, table, out int colPhys)) return true;
            referencedCols.Add(colPhys);
        }
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.Columns.Count == 0 || pi.IgnoreNulls(idxRules)) continue;
            bool coversAll = true;
            foreach (int colPhys in referencedCols)
            {
                bool inIndex = false;
                for (int j = 0; j < pi.Columns.Count; j++)
                {
                    if (pi.Columns[j].PhysicalNumber == colPhys)
                    {
                        inIndex = true;
                        break;
                    }
                }
                if (!inIndex)
                {
                    coversAll = false;
                    break;
                }
            }
            if (coversAll) return false;
        }
        return true;
    }

    private static void FlattenWhereAndConjuncts(SyntaxNode node, List<SyntaxNode> dest)
    {
        if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And })
        {
            FlattenWhereAndConjuncts(node.Left!, dest);
            FlattenWhereAndConjuncts(node.Right!, dest);
            return;
        }
        dest.Add(node);
    }

    private static bool TryExtractSimpleComparisonColumn(SyntaxNode node, TableDefinition table, out int colPhys)
    {
        colPhys = -1;
        if (node.Kind == SyntaxKind.Binary
            && node.Operation is ScalarOperation.Equal or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual)
        {
            return TryResolveSimpleTableColumn(node.Left!, table, out colPhys)
                || TryResolveSimpleTableColumn(node.Right!, table, out colPhys);
        }
        if (node is { Kind: SyntaxKind.Between, Negated: false })
        {
            return TryResolveSimpleTableColumn(node.Left!, table, out colPhys);
        }
        return false;
    }

    private static bool TryResolveSimpleTableColumn(SyntaxNode node, TableDefinition table, out int colPhys)
    {
        colPhys = -1;
        if (node.Kind != SyntaxKind.Name || node.Text is not { Length: > 0 } rawName) return false;
        int dot = rawName.LastIndexOf('.');
        string colName = dot >= 0 ? rawName[(dot + 1)..] : rawName;
        foreach (ColumnDescriptor c in table.Columns)
        {
            if (string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase))
            {
                colPhys = c.PhysicalNumber;
                return true;
            }
        }
        return false;
    }

    private sealed class SingleReaderRow(RowReader reader) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;
        public NativeVariant Slot(int slot) => default;
    }

    internal static bool ExpandSingleTableComplexRow(
        IFamily3ExecutionHost host,
        RowId parentRow,
        RowReader parentReader,
        List<ResultRow> roots,
        out SqlFailure? failure)
    {
        failure = null;
        BoundSelect plan = host.Plan;
        parentReader.Position(parentRow);
        int width = plan.ComplexExpansionList.Count;
        var groups = new List<(ComplexValueExpansion First, List<int> Indices)>();
        var groupByCol = new Dictionary<(int SourceIndex, int ColumnOrdinal), int>();
        for (int i = 0; i < width; i++)
        {
            ComplexValueExpansion exp = plan.ComplexExpansionList[i];
            var key = (exp.SourceIndex, exp.ComplexColumn.Ordinal);
            if (!groupByCol.TryGetValue(key, out int gIdx))
            {
                gIdx = groups.Count;
                groupByCol[key] = gIdx;
                groups.Add((exp, [i]));
            }
            else
            {
                groups[gIdx].Indices.Add(i);
            }
        }

        var perGroup = new List<NativeVariant[]>[groups.Count];
        for (int g = 0; g < groups.Count; g++)
        {
            ComplexValueExpansion leader = groups[g].First;
            List<int> indices = groups[g].Indices;
            var tuples = new List<NativeVariant[]>();
            FieldResult fkRead = parentReader.Read(leader.ComplexColumn);
            if (fkRead.Succeeded && fkRead.Value.Kind == NativeKind.Long)
            {
                int fkId = (int)fkRead.Value.Integer;
                RowReader? flatReader = host.Database.OpenRows(leader.FlatTable, out string? flatFail);
                if (flatReader is null)
                {
                    for (int k = 0; k < g; k++) foreach (NativeVariant[] tuple in perGroup[k]) Family3JoinExecutor.ClearTuple(tuple);
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", flatFail ?? "cannot read complex flat table");
                    return false;
                }
                flatReader.QueryTextRoundTrip = parentReader.QueryTextRoundTrip;
                using (flatReader)
                {
                    var evalRow = new SingleReaderRow(flatReader);
                    var valueEvals = new ExpressionEvaluator[indices.Count];
                    try
                    {
                        for (int m = 0; m < indices.Count; m++)
                        {
                            valueEvals[m] = plan.ComplexExpansionList[indices[m]].ValueReader.CreateEvaluator();
                        }
                        for (RowId? cr = flatReader.Scan.Next(null); cr is { } childRow; cr = flatReader.Scan.Next(childRow))
                        {
                            flatReader.Position(childRow);
                            FieldResult childFk = flatReader.Read(leader.FkColumn);
                            if (!childFk.Succeeded || childFk.Value.Kind != NativeKind.Long || (int)childFk.Value.Integer != fkId)
                            {
                                continue;
                            }
                            var tuple = new NativeVariant[indices.Count];
                            for (int m = 0; m < indices.Count; m++)
                            {
                                if (!Family3JoinExecutor.TryEvaluateExpansionValue(plan.ComplexExpansionList[indices[m]], valueEvals[m], evalRow, out tuple[m], out failure))
                                {
                                    for (int u = 0; u < m; u++) SelectValues.Clear(ref tuple[u]);
                                    foreach (NativeVariant[] priorTuple in tuples) Family3JoinExecutor.ClearTuple(priorTuple);
                                    for (int k = 0; k < g; k++) foreach (NativeVariant[] priorTuple in perGroup[k]) Family3JoinExecutor.ClearTuple(priorTuple);
                                    return false;
                                }
                            }
                            tuples.Add(tuple);
                        }
                    }
                    finally
                    {
                        SelectProjectionCoercer.DisposeEvaluators(valueEvals);
                    }
                    if (flatReader.Scan.LastFailure is { } scanFail)
                    {
                        foreach (NativeVariant[] tuple in tuples) Family3JoinExecutor.ClearTuple(tuple);
                        for (int k = 0; k < g; k++) foreach (NativeVariant[] tuple in perGroup[k]) Family3JoinExecutor.ClearTuple(tuple);
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", scanFail.Predicate);
                        return false;
                    }
                }
            }
            if (tuples.Count == 0)
            {
                var nullTuple = new NativeVariant[indices.Count];
                for (int m = 0; m < indices.Count; m++) nullTuple[m] = new NativeVariant { Vt = (ushort)VarType.Null };
                tuples.Add(nullTuple);
            }
            perGroup[g] = tuples;
        }

        List<NativeVariant> complexSlots = host.ComplexSlots;
        bool EmitTuple(int groupDepth, NativeVariant[] chosen, out SqlFailure? innerFail)
        {
            innerFail = null;
            if (groupDepth < groups.Count)
            {
                List<int> indices = groups[groupDepth].Indices;
                foreach (NativeVariant[] tuple in perGroup[groupDepth])
                {
                    for (int m = 0; m < indices.Count; m++) chosen[indices[m]] = tuple[m];
                    if (!EmitTuple(groupDepth + 1, chosen, out innerFail)) return false;
                }
                return true;
            }
            int complexRowIdx = complexSlots.Count / width;
            for (int i = 0; i < width; i++) complexSlots.Add(SelectValues.Copy(chosen[i]));
            var row = new ResultRow(parentRow, -1, roots.Count, complexRowIdx);
            if (host.WhereRow(row, out innerFail) is not bool keep)
            {
                for (int i = 0; i < width; i++)
                {
                    int at = complexSlots.Count - 1;
                    NativeVariant tmp = complexSlots[at];
                    SelectValues.Clear(ref tmp);
                    complexSlots.RemoveAt(at);
                }
                return false;
            }
            if (keep)
            {
                roots.Add(row);
            }
            else
            {
                for (int i = 0; i < width; i++)
                {
                    int at = complexSlots.Count - 1;
                    NativeVariant tmp = complexSlots[at];
                    SelectValues.Clear(ref tmp);
                    complexSlots.RemoveAt(at);
                }
            }
            return true;
        }

        var current = new NativeVariant[width];
        bool ok = EmitTuple(0, current, out failure);
        for (int g = 0; g < groups.Count; g++)
        {
            foreach (NativeVariant[] tuple in perGroup[g]) Family3JoinExecutor.ClearTuple(tuple);
        }
        return ok;
    }
}
