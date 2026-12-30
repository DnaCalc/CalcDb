using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Live runtime resolver converting <see cref="SargableBoundSpec"/>s (<see cref="SargableBoundKind.Literal"/>,
/// <see cref="SargableBoundKind.ParameterSlot"/>, <see cref="SargableBoundKind.PureExpression"/>) into byte-exact
/// <see cref="IndexKeys"/> B-tree seek/range/multi-seek bounds at <see cref="IPhysicalOperator.Open"/>
/// (Book v1.3 II-11 §3, W-14 C-3, Master Plan §5.3).
/// Works identically on live and cache-detached <see cref="PhysicalPlan"/>s using immutable
/// <see cref="ConstantEntry"/> / <see cref="ExpressionProgram"/> payloads with zero unmanaged handles.
/// </summary>
internal static unsafe class SargableBoundResolver
{
    private const byte AscNonNullMarker = 0x7F;
    private const byte DescNonNullMarker = 0x80;

    internal readonly record struct ResolvedSeekRange(
        bool Resolved,
        bool AlwaysEmpty,
        byte[]? StartKey,
        bool StartExclusive,
        byte[]? StopKey,
        bool StopExclusive,
        bool AllBoundsEnforced = false);

    private readonly record struct ResolvedAtom(
        KeyValue Value,
        byte[] AscBytes,
        bool IsFloatZero);

    private sealed class ColumnResolvedBounds(ColumnDescriptor col, FieldKeyCodec ascCodec)
    {
        public ColumnDescriptor Column { get; } = col;
        public FieldKeyCodec AscCodec { get; } = ascCodec;
        public List<ResolvedAtom> Equalities { get; } = [];
        public List<(ResolvedAtom Atom, bool Exclusive)> Lowers { get; } = [];
        public List<(ResolvedAtom Atom, bool Exclusive)> Uppers { get; } = [];
    }

    /// <summary>
    /// Resolves a composite prefix-equality + trailing-range B-tree seek over <paramref name="index"/> from
    /// <paramref name="bounds"/> and <paramref name="context"/>.
    /// </summary>
    public static ResolvedSeekRange TryResolveRange(
        TableDefinition table,
        PhysicalIndex index,
        ImmutableArray<SargableBoundSpec> bounds,
        PhysicalExecutionContext context)
    {
        if (bounds.IsDefaultOrEmpty || index.Columns.Count == 0)
        {
            return default;
        }

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (index.IgnoreNulls(idxRules))
        {
            return default;
        }

        var byCol = new Dictionary<int, ColumnResolvedBounds>();
        Dictionary<(int ColPhys, int BetweenGroupId), ResolvedAtom>? pendingBetween = null;
        int totalNonInBounds = 0;
        bool anySkipped = false;
        for (int i = 0; i < bounds.Length; i++)
        {
            SargableBoundSpec spec = bounds[i];
            if (spec.Operator == SargableBoundOperator.InListElement)
            {
                continue;
            }
            totalNonInBounds++;
            ColumnDescriptor? col = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, spec.ColumnPhysicalNumber);
            if (col is null)
            {
                anySkipped = true;
                continue;
            }
            if (!byCol.TryGetValue(col.PhysicalNumber, out ColumnResolvedBounds? colBounds))
            {
                if (IndexKeys.CodecFor(col, out KeyCodecRefusal refu, ascending: true) is not { } ascCodec
                    || refu != KeyCodecRefusal.None)
                {
                    anySkipped = true;
                    continue;
                }
                colBounds = new ColumnResolvedBounds(col, ascCodec);
                byCol[col.PhysicalNumber] = colBounds;
            }

            if (!TryResolveBoundAtom(spec, col, colBounds.AscCodec, context, out ResolvedAtom atom, out bool isNull, out bool provablyEmpty))
            {
                anySkipped = true;
                continue;
            }
            if (isNull || provablyEmpty)
            {
                return new ResolvedSeekRange(Resolved: true, AlwaysEmpty: true, null, false, null, false, AllBoundsEnforced: true);
            }

            if (spec.BetweenGroupId > 0)
            {
                // Access BETWEEN is symmetric: BETWEEN 100 AND 1 equals BETWEEN 1 AND 100 (qualified.md R-EXPR-1 Branch D).
                pendingBetween ??= new Dictionary<(int, int), ResolvedAtom>();
                var bKey = (col.PhysicalNumber, spec.BetweenGroupId);
                if (!pendingBetween.Remove(bKey, out ResolvedAtom first))
                {
                    pendingBetween[bKey] = atom;
                }
                else
                {
                    bool swapped = first.AscBytes.AsSpan().SequenceCompareTo(atom.AscBytes) > 0;
                    ResolvedAtom lo = swapped ? atom : first;
                    ResolvedAtom hi = swapped ? first : atom;
                    colBounds.Lowers.Add((lo, Exclusive: false));
                    colBounds.Uppers.Add((hi, Exclusive: false));
                }
                continue;
            }

            switch (spec.Operator)
            {
                case SargableBoundOperator.Equal:
                    colBounds.Equalities.Add(atom);
                    break;
                case SargableBoundOperator.GreaterThan:
                    colBounds.Lowers.Add((atom, Exclusive: true));
                    break;
                case SargableBoundOperator.GreaterThanOrEqual:
                    colBounds.Lowers.Add((atom, Exclusive: false));
                    break;
                case SargableBoundOperator.LessThan:
                    colBounds.Uppers.Add((atom, Exclusive: true));
                    break;
                case SargableBoundOperator.LessThanOrEqual:
                    colBounds.Uppers.Add((atom, Exclusive: false));
                    break;
            }
        }

        if (pendingBetween is { Count: > 0 })
        {
            anySkipped = true;
        }

        if (byCol.Count == 0)
        {
            return default;
        }

        var prefixBytes = new List<byte>(32);
        int eqCount = 0;
        int rangeSides = 0;
        int consumedBounds = 0;
        byte[]? startKey = null;
        bool startExcl = false;
        byte[]? stopKey = null;
        bool stopExcl = false;

        for (int i = 0; i < index.Columns.Count; i++)
        {
            IndexColumn ic = index.Columns[i];
            if (!byCol.TryGetValue(ic.PhysicalNumber, out ColumnResolvedBounds? preds))
            {
                break;
            }
            if (IndexKeys.CodecFor(preds.Column, out KeyCodecRefusal refu, ascending: ic.Ascending) is not { } codec
                || refu != KeyCodecRefusal.None)
            {
                anySkipped = true;
                break;
            }

            // Equality prefix (skip float 0.0 so it widens safely to [-0.0 .. +0.0] in the range branch below).
            ResolvedAtom? eqAtom = null;
            bool hasFloatZeroEq = false;
            for (int e = 0; e < preds.Equalities.Count; e++)
            {
                if (!preds.Equalities[e].IsFloatZero)
                {
                    if (eqAtom is null)
                    {
                        eqAtom = preds.Equalities[e];
                    }
                    else if (!eqAtom.Value.AscBytes.AsSpan().SequenceEqual(preds.Equalities[e].AscBytes))
                    {
                        // Contradictory equalities on the same column -> provably empty!
                        return new ResolvedSeekRange(Resolved: true, AlwaysEmpty: true, null, false, null, false, AllBoundsEnforced: true);
                    }
                }
                else
                {
                    hasFloatZeroEq = true;
                }
            }

            if (eqAtom is { } eq)
            {
                if (!TryEncodeField(codec, ic.Ascending, eq.Value, out byte[] encoded))
                {
                    anySkipped = true;
                    break;
                }
                if (prefixBytes.Count + encoded.Length > IndexKeys.RetainedPrefix)
                {
                    anySkipped = true;
                    break;
                }
                prefixBytes.AddRange(encoded);
                eqCount++;
                // Only count as fully enforced when this column has no additional unconsumed range/float-zero bounds.
                if (!hasFloatZeroEq && preds.Lowers.Count == 0 && preds.Uppers.Count == 0)
                {
                    consumedBounds += preds.Equalities.Count;
                }
                else
                {
                    anySkipped = true;
                }
                continue;
            }

            // Trailing range bound on column i.
            if (!TrySelectTightestRange(preds, out KeyValue? lowVal, out bool lowExcl, out byte[]? lowAsc, out KeyValue? highVal, out bool highExcl, out byte[]? highAsc))
            {
                anySkipped = true;
                break;
            }

            if (lowAsc is not null && highAsc is not null)
            {
                int cmp = lowAsc.AsSpan().SequenceCompareTo(highAsc);
                if (cmp > 0 || (cmp == 0 && (lowExcl || highExcl)))
                {
                    return new ResolvedSeekRange(Resolved: true, AlwaysEmpty: true, null, false, null, false, AllBoundsEnforced: true);
                }
            }

            rangeSides = (lowVal is not null ? 1 : 0) + (highVal is not null ? 1 : 0);
            if (ic.Ascending)
            {
                if (lowVal is { } lv)
                {
                    if (!TryEncodeField(codec, ascending: true, lv, out byte[] loBytes))
                    {
                        return default;
                    }
                    startKey = Concat(prefixBytes, loBytes);
                    startExcl = lowExcl;
                }
                else
                {
                    startKey = ConcatMarker(prefixBytes, AscNonNullMarker);
                    startExcl = false;
                }

                if (highVal is { } hv)
                {
                    if (!TryEncodeField(codec, ascending: true, hv, out byte[] hiBytes))
                    {
                        return default;
                    }
                    stopKey = Concat(prefixBytes, hiBytes);
                    stopExcl = highExcl;
                }
                else
                {
                    stopKey = ConcatMarker(prefixBytes, AscNonNullMarker);
                    stopExcl = false;
                }
            }
            else
            {
                if (highVal is { } hv)
                {
                    if (!TryEncodeField(codec, ascending: false, hv, out byte[] hiBytes))
                    {
                        return default;
                    }
                    startKey = Concat(prefixBytes, hiBytes);
                    startExcl = highExcl;
                }
                else
                {
                    startKey = ConcatMarker(prefixBytes, DescNonNullMarker);
                    startExcl = false;
                }

                if (lowVal is { } lv)
                {
                    if (!TryEncodeField(codec, ascending: false, lv, out byte[] loBytes))
                    {
                        return default;
                    }
                    stopKey = Concat(prefixBytes, loBytes);
                    stopExcl = lowExcl;
                }
                else
                {
                    stopKey = ConcatMarker(prefixBytes, DescNonNullMarker);
                    stopExcl = false;
                }
            }
            consumedBounds += preds.Equalities.Count + preds.Lowers.Count + preds.Uppers.Count;
            break;
        }

        if (eqCount == 0 && rangeSides == 0)
        {
            return default;
        }

        if (rangeSides == 0)
        {
            byte[] prefixArr = [.. prefixBytes];
            startKey = prefixArr;
            startExcl = false;
            stopKey = prefixArr;
            stopExcl = false;
        }

        if (startKey!.Length > IndexKeys.RetainedPrefix || stopKey!.Length > IndexKeys.RetainedPrefix)
        {
            return default;
        }

        bool allEnforced = !anySkipped && totalNonInBounds > 0 && consumedBounds == totalNonInBounds;
        return new ResolvedSeekRange(
            Resolved: true,
            AlwaysEmpty: false,
            StartKey: startKey,
            StartExclusive: startExcl,
            StopKey: stopKey,
            StopExclusive: stopExcl,
            AllBoundsEnforced: allEnforced);
    }

    /// <summary>
    /// Resolves distinct encoded keys for <see cref="MultiIndexSeekOp"/> (<c>IN (...)</c> or <c>col = v1 OR col = v2</c>),
    /// supporting literal, parameterized, and pure-expression elements while skipping <c>NULL</c> elements cleanly.
    /// </summary>
    public static bool TryResolveMultiSeekKeys(
        TableDefinition table,
        PhysicalIndex index,
        ImmutableArray<SargableBoundSpec> bounds,
        PhysicalExecutionContext context,
        out List<byte[]>? encodedKeys)
    {
        encodedKeys = null;
        if (bounds.IsDefaultOrEmpty || index.Columns.Count == 0)
        {
            return false;
        }

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (index.IgnoreNulls(idxRules))
        {
            return false;
        }

        IndexColumn leadIc = index.Columns[0];
        ColumnDescriptor? leadCol = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, leadIc.PhysicalNumber);
        if (leadCol is null
            || IndexKeys.CodecFor(leadCol, out KeyCodecRefusal refu, ascending: leadIc.Ascending) is not { } codec
            || refu != KeyCodecRefusal.None
            || IndexKeys.CodecFor(leadCol, out KeyCodecRefusal ascRefu, ascending: true) is not { } ascCodec
            || ascRefu != KeyCodecRefusal.None)
        {
            return false;
        }

        var keys = new List<byte[]>(bounds.Length);
        var seenHex = new HashSet<string>(StringComparer.Ordinal);
        Span<byte> buf = stackalloc byte[520];

        for (int i = 0; i < bounds.Length; i++)
        {
            SargableBoundSpec spec = bounds[i];
            if (spec.ColumnPhysicalNumber != leadCol.PhysicalNumber)
            {
                return false;
            }
            if (!TryResolveBoundAtom(spec, leadCol, ascCodec, context, out ResolvedAtom atom, out bool isNull, out bool provablyEmpty))
            {
                return false;
            }
            if (isNull || provablyEmpty)
            {
                continue; // IN (1, Null) or out-of-domain literal skips cleanly.
            }
            if (atom.IsFloatZero)
            {
                // Float 0.0 must match both -0.0 and +0.0!
                KeyValue negZero = NegZeroKeyValue(leadCol.TypeCode);
                KeyValue posZero = PosZeroKeyValue(leadCol.TypeCode);
                if (!IndexKeys.TryWriteField(buf, codec, leadIc.Ascending, negZero, out int wNeg)
                    || wNeg > IndexKeys.RetainedPrefix)
                {
                    return false;
                }
                AddDistinctKey(buf[..wNeg], keys, seenHex);
                if (!IndexKeys.TryWriteField(buf, codec, leadIc.Ascending, posZero, out int wPos)
                    || wPos > IndexKeys.RetainedPrefix)
                {
                    return false;
                }
                AddDistinctKey(buf[..wPos], keys, seenHex);
                continue;
            }

            bool ok = IndexKeys.IsText(leadCol.TypeCode)
                ? IndexKeys.TryWriteField(buf, codec, leadIc.Ascending, atom.Value, out int written, TextKeyExtent.WholeSeekArgument)
                : IndexKeys.TryWriteField(buf, codec, leadIc.Ascending, atom.Value, out written);
            if (!ok || written > IndexKeys.RetainedPrefix)
            {
                return false;
            }
            AddDistinctKey(buf[..written], keys, seenHex);
        }

        encodedKeys = keys;
        return true;
    }

    /// <summary>
    /// Builds an immutable, zero-unmanaged-handle <see cref="ConstantEntry"/> from a literal <see cref="SyntaxNode"/>
    /// (including negated numeric literals) so detached cached plans can resolve literal bounds without syntax trees.
    /// </summary>
    public static ConstantEntry? TryCreateLiteralConstant(SyntaxNode node)
    {
        if (node.Kind == SyntaxKind.Literal)
        {
            return node.Literal switch
            {
                LiteralKind.Null => ConstantEntry.Null,
                LiteralKind.Boolean => ConstantEntry.FromScalar(new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = node.Value.Int64 != 0 ? -1 : 0 }),
                LiteralKind.Date when node.Value.Vt == (ushort)VarType.Date => ConstantEntry.FromScalar(node.Value),
                LiteralKind.Text when node.Text is not null => ConstantEntry.FromText(node.Text.AsSpan()),
                LiteralKind.Number => TryCreateNumericConstant(node, negated: false),
                _ => null,
            };
        }
        if (node.Kind == SyntaxKind.Unary
            && node.Operation == ScalarOperation.Negate
            && node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } inner)
        {
            return TryCreateNumericConstant(inner, negated: true);
        }
        return null;
    }

    private static ConstantEntry? TryCreateNumericConstant(SyntaxNode numNode, bool negated)
    {
        if (MultiIndexSeekOp.TryReadInt64Literal(numNode, out long i64))
        {
            if (negated)
            {
                if (i64 == long.MinValue)
                {
                    return null;
                }
                i64 = -i64;
            }
            return ConstantEntry.FromScalar(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = i64 });
        }
        if (numNode.Text is not null
            && double.TryParse(numNode.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            if (negated)
            {
                d = -d;
            }
            return ConstantEntry.FromScalar(new NativeVariant { Vt = (ushort)VarType.R8, Double = d });
        }
        return null;
    }

    private static void AddDistinctKey(ReadOnlySpan<byte> keySlice, List<byte[]> keys, HashSet<string> seenHex)
    {
        byte[] copy = keySlice.ToArray();
        if (seenHex.Add(Convert.ToHexString(copy)))
        {
            keys.Add(copy);
        }
    }

    private static bool TryResolveBoundAtom(
        SargableBoundSpec spec,
        ColumnDescriptor col,
        FieldKeyCodec ascCodec,
        PhysicalExecutionContext context,
        out ResolvedAtom atom,
        out bool isNull,
        out bool provablyEmpty)
    {
        atom = default;
        isNull = false;
        provablyEmpty = false;

        switch (spec.Kind)
        {
            case SargableBoundKind.ParameterSlot:
            {
                if ((uint)spec.ParameterIndex >= (uint)context.Parameters.Length)
                {
                    return false;
                }
                NativeVariant paramVal = context.Parameters[spec.ParameterIndex];
                return TryVariantToAtom(paramVal, col, ascCodec, spec.Operator, out atom, out isNull, out provablyEmpty);
            }

            case SargableBoundKind.Literal:
            {
                if (spec.LiteralConstant is { } ce)
                {
                    return TryConstantEntryToAtom(ce, col, ascCodec, spec.Operator, out atom, out isNull, out provablyEmpty);
                }
                if (spec.ValueSyntax is { } syn)
                {
                    if (syn.Kind == SyntaxKind.Literal && syn.Literal == LiteralKind.Null)
                    {
                        isNull = true;
                        return true;
                    }
                    ConstantEntry? extracted = TryCreateLiteralConstant(syn);
                    if (extracted is { } c)
                    {
                        return TryConstantEntryToAtom(c, col, ascCodec, spec.Operator, out atom, out isNull, out provablyEmpty);
                    }
                    // Fallback to direct syntax encoding for Currency/Decimal literals.
                    Span<byte> buf = stackalloc byte[520];
                    if (MultiIndexSeekOp.TryEncodeLiteralKey(syn, col, ascCodec, ascending: true, buf, out int written))
                    {
                        // Re-decode or build KeyValue from syntax for ASC/DESC re-encoding.
                        if (TrySyntaxToKeyValue(syn, col, out KeyValue kv, out bool isFloatZero))
                        {
                            atom = new ResolvedAtom(kv, buf[..written].ToArray(), isFloatZero);
                            return true;
                        }
                    }
                }
                return false;
            }

            case SargableBoundKind.PureExpression:
            {
                ExpressionProgram? prog = spec.CompiledExpression ?? spec.PureExpression?.Program;
                if (prog is null)
                {
                    return false;
                }
                using ExpressionEvaluator eval = prog.CreateEvaluator();
                var evalRow = new OperatorExpressionRow(context);
                if (!eval.Evaluate(evalRow))
                {
                    return false;
                }
                return TryVariantToAtom(eval.Value, col, ascCodec, spec.Operator, out atom, out isNull, out provablyEmpty);
            }

            default:
                return false;
        }
    }

    private const decimal MinCurrencyDecimal = -922_337_203_685_477.5808m;
    private const decimal MaxCurrencyDecimal = 922_337_203_685_477.5807m;

    private static bool TrySyntaxToKeyValue(SyntaxNode syn, ColumnDescriptor col, out KeyValue kv, out bool isFloatZero)
    {
        kv = default;
        isFloatZero = false;
        if (col.TypeCode == NativeTypes.Currency
            && syn.Kind == SyntaxKind.Literal
            && syn.Text is not null
            && decimal.TryParse(syn.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal dec)
            && dec >= MinCurrencyDecimal
            && dec <= MaxCurrencyDecimal)
        {
            decimal scaled = dec * 10000m;
            if (scaled == Math.Truncate(scaled))
            {
                kv = new KeyValue(KeyValueKind.ScaledCurrency, Integer: (long)scaled);
                return true;
            }
        }
        return false;
    }

    private static bool TryConstantEntryToAtom(
        ConstantEntry ce,
        ColumnDescriptor col,
        FieldKeyCodec ascCodec,
        SargableBoundOperator op,
        out ResolvedAtom atom,
        out bool isNull,
        out bool provablyEmpty)
    {
        atom = default;
        isNull = false;
        provablyEmpty = false;

        if (ce.VarType is VarType.Null or VarType.Empty)
        {
            isNull = true;
            return true;
        }

        if (ce.VarType == VarType.Bstr)
        {
            if (ce.IsNullBstr)
            {
                isNull = true;
                return true;
            }
            string text = ce.Bytes.IsEmpty
                ? ""
                : new string(MemoryMarshal.Cast<byte, char>(ce.Bytes.Span));
            return TryStringToAtom(text, col, ascCodec, op, out atom, out provablyEmpty);
        }

        return TryVariantToAtom(ce.Scalar, col, ascCodec, op, out atom, out isNull, out provablyEmpty);
    }

    private static bool TryStringToAtom(
        string text,
        ColumnDescriptor col,
        FieldKeyCodec ascCodec,
        SargableBoundOperator op,
        out ResolvedAtom atom,
        out bool provablyEmpty)
    {
        atom = default;
        provablyEmpty = false;
        if (IndexKeys.IsText(col.TypeCode))
        {
            if (text.Length > 255)
            {
                return false;
            }
            KeyValue kv = KeyValue.OfText(text.AsMemory());
            Span<byte> buf = stackalloc byte[520];
            if (!IndexKeys.TryWriteField(buf, ascCodec, ascending: true, kv, out int written, TextKeyExtent.WholeSeekArgument)
                || written > IndexKeys.RetainedPrefix)
            {
                return false;
            }
            atom = new ResolvedAtom(kv, buf[..written].ToArray(), IsFloatZero: false);
            return true;
        }
        if (col.TypeCode == NativeTypes.Guid && op is SargableBoundOperator.Equal or SargableBoundOperator.InListElement)
        {
            ReadOnlySpan<char> span = text.AsSpan().Trim();
            if (span.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) && span.EndsWith('}'))
            {
                span = span[6..^1].Trim();
            }
            if (Guid.TryParse(span, out Guid g))
            {
                KeyValue kv = KeyValue.OfBytes(g.ToByteArray());
                if (TryEncodeField(ascCodec, ascending: true, kv, out byte[] ascBytes))
                {
                    atom = new ResolvedAtom(kv, ascBytes, IsFloatZero: false);
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryVariantToAtom(
        in NativeVariant val,
        ColumnDescriptor col,
        FieldKeyCodec ascCodec,
        SargableBoundOperator op,
        out ResolvedAtom atom,
        out bool isNull,
        out bool provablyEmpty)
    {
        atom = default;
        isNull = false;
        provablyEmpty = false;

        if (val.Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
        {
            isNull = true;
            return true;
        }

        if (val.Vt == (ushort)VarType.Bstr)
        {
            if (val.Pointer == 0)
            {
                return TryStringToAtom("", col, ascCodec, op, out atom, out provablyEmpty);
            }
            string text = new string(Bstrs.Chars(val.Pointer));
            return TryStringToAtom(text, col, ascCodec, op, out atom, out provablyEmpty);
        }

        KeyValue kv;
        bool isFloatZero = false;

        switch (col.TypeCode)
        {
            case NativeTypes.Byte:
            case NativeTypes.Integer:
            case NativeTypes.Long:
            case NativeTypes.BigInt:
            {
                if (!TryReadIntegral(val, out long v))
                {
                    return false;
                }
                (long minVal, long maxVal) = col.TypeCode switch
                {
                    NativeTypes.Byte => (byte.MinValue, byte.MaxValue),
                    NativeTypes.Integer => (short.MinValue, short.MaxValue),
                    NativeTypes.Long => (int.MinValue, int.MaxValue),
                    _ => (long.MinValue, long.MaxValue),
                };
                if (v < minVal || v > maxVal)
                {
                    if (op is SargableBoundOperator.Equal or SargableBoundOperator.InListElement)
                    {
                        provablyEmpty = true;
                        return true;
                    }
                    return false;
                }
                kv = new KeyValue(KeyValueKind.Integer, Integer: v);
                break;
            }

            case NativeTypes.Currency:
            {
                long scaled;
                if (val.Vt == (ushort)VarType.Currency)
                {
                    scaled = val.Int64;
                }
                else if (TryReadIntegral(val, out long iv))
                {
                    try
                    {
                        scaled = checked(iv * 10000L);
                    }
                    catch (OverflowException)
                    {
                        return false;
                    }
                }
                else if (val.Vt == (ushort)VarType.Decimal)
                {
                    decimal rawDec;
                    try
                    {
                        rawDec = OwnedVariant.ReadDecimal(val).ToDecimal();
                    }
                    catch (OverflowException)
                    {
                        return false;
                    }
                    if (rawDec < MinCurrencyDecimal || rawDec > MaxCurrencyDecimal)
                    {
                        if (op is SargableBoundOperator.Equal or SargableBoundOperator.InListElement)
                        {
                            provablyEmpty = true;
                            return true;
                        }
                        return false;
                    }
                    decimal d = rawDec * 10000m;
                    if (d != Math.Truncate(d))
                    {
                        return false;
                    }
                    scaled = (long)d;
                }
                else
                {
                    return false;
                }
                kv = new KeyValue(KeyValueKind.ScaledCurrency, Integer: scaled);
                break;
            }

            case NativeTypes.Single:
            {
                if (!TryReadExactDouble(val, out double d) || double.IsNaN(d))
                {
                    return false;
                }
                float f = (float)d;
                // Gate 4 B-4: require exact round-trip representation into IEEE-754 Single so inexact Double/Long bounds
                // never narrow or round a range/equality predicate!
                if ((double)f != d)
                {
                    return false;
                }
                isFloatZero = f == 0.0f;
                uint bits = isFloatZero ? 0u : unchecked((uint)BitConverter.SingleToInt32Bits(f));
                kv = new KeyValue(KeyValueKind.FloatBits, Bits: bits);
                break;
            }

            case NativeTypes.Double:
            {
                if (!TryReadExactDouble(val, out double d) || double.IsNaN(d))
                {
                    return false;
                }
                isFloatZero = d == 0.0;
                ulong bits = isFloatZero ? 0ul : unchecked((ulong)BitConverter.DoubleToInt64Bits(d));
                kv = new KeyValue(KeyValueKind.FloatBits, Bits: bits);
                break;
            }

            case NativeTypes.DateTime:
            {
                if (val.Vt != (ushort)VarType.Date || double.IsNaN(val.Double))
                {
                    return false;
                }
                double d = val.Double;
                ulong bits = d == 0.0 ? 0ul : unchecked((ulong)BitConverter.DoubleToInt64Bits(d));
                kv = new KeyValue(KeyValueKind.FloatBits, Bits: bits);
                break;
            }

            case NativeTypes.Boolean:
            {
                bool b;
                if (val.Vt == (ushort)VarType.Bool)
                {
                    b = (short)val.Int64 != 0;
                }
                else if (TryReadIntegral(val, out long iv))
                {
                    // Gate 4 B-4: stored Access Yes/No values are numerically 0 (False) and -1 (True).
                    // Only exact 0 or -1 map to a Boolean index key; other integers (e.g. 5) never equal a Yes/No value
                    // and MUST NOT coerce to True (-1) on range predicates like `Active <= 5`!
                    if (iv is 0 or -1)
                    {
                        b = iv != 0;
                    }
                    else if (op is SargableBoundOperator.Equal or SargableBoundOperator.InListElement)
                    {
                        provablyEmpty = true;
                        return true;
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
                kv = new KeyValue(KeyValueKind.Boolean, Boolean: b);
                break;
            }

            default:
                return false;
        }

        if (!TryEncodeField(ascCodec, ascending: true, kv, out byte[] ascBytes))
        {
            return false;
        }
        atom = new ResolvedAtom(kv, ascBytes, isFloatZero);
        return true;
    }

    private static bool TryReadIntegral(in NativeVariant v, out long value)
    {
        switch ((VarType)v.Vt)
        {
            case VarType.UI1:
                value = (byte)v.Int64;
                return true;
            case VarType.I2:
                value = (short)v.Int64;
                return true;
            case VarType.I4:
                value = (int)v.Int64;
                return true;
            case VarType.I8:
                value = v.Int64;
                return true;
            case VarType.Bool:
                value = (short)v.Int64;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryReadExactDouble(in NativeVariant v, out double value)
    {
        switch ((VarType)v.Vt)
        {
            case VarType.R8:
                value = v.Double;
                return true;
            case VarType.R4:
                value = BitConverter.Int32BitsToSingle((int)v.Int64);
                return true;
            case VarType.UI1:
                value = (byte)v.Int64;
                return true;
            case VarType.I2:
                value = (short)v.Int64;
                return true;
            case VarType.I4:
                value = (int)v.Int64;
                return true;
            case VarType.I8:
            {
                // Gate 4 B-4: reject 64-bit integers outside IEEE-754 Double exact-integer precision!
                double d = v.Int64;
                if ((long)d != v.Int64)
                {
                    value = 0;
                    return false;
                }
                value = d;
                return true;
            }
            default:
                value = 0;
                return false;
        }
    }

    private static bool TrySelectTightestRange(
        ColumnResolvedBounds preds,
        out KeyValue? lowVal,
        out bool lowExcl,
        out byte[]? lowAsc,
        out KeyValue? highVal,
        out bool highExcl,
        out byte[]? highAsc)
    {
        lowVal = null;
        lowExcl = false;
        lowAsc = null;
        highVal = null;
        highExcl = false;
        highAsc = null;
        bool any = false;

        foreach (ResolvedAtom eq in preds.Equalities)
        {
            if (!eq.IsFloatZero)
            {
                continue;
            }
            any = true;
            KeyValue negZero = NegZeroKeyValue(preds.Column.TypeCode);
            KeyValue posZero = PosZeroKeyValue(preds.Column.TypeCode);
            if (!TryEncodeField(preds.AscCodec, ascending: true, negZero, out byte[] negAsc)
                || !TryEncodeField(preds.AscCodec, ascending: true, posZero, out byte[] posAsc))
            {
                return false;
            }
            TightenLower(ref lowVal, ref lowAsc, ref lowExcl, negZero, negAsc, exclusive: false);
            TightenUpper(ref highVal, ref highAsc, ref highExcl, posZero, posAsc, exclusive: false);
        }

        foreach ((ResolvedAtom atom, bool excl) in preds.Lowers)
        {
            any = true;
            KeyValue val = atom.Value;
            byte[] asc = atom.AscBytes;
            if (atom.IsFloatZero)
            {
                val = excl ? PosZeroKeyValue(preds.Column.TypeCode) : NegZeroKeyValue(preds.Column.TypeCode);
                if (!TryEncodeField(preds.AscCodec, ascending: true, val, out asc))
                {
                    return false;
                }
            }
            TightenLower(ref lowVal, ref lowAsc, ref lowExcl, val, asc, excl);
        }

        foreach ((ResolvedAtom atom, bool excl) in preds.Uppers)
        {
            any = true;
            KeyValue val = atom.Value;
            byte[] asc = atom.AscBytes;
            if (atom.IsFloatZero)
            {
                val = excl ? NegZeroKeyValue(preds.Column.TypeCode) : PosZeroKeyValue(preds.Column.TypeCode);
                if (!TryEncodeField(preds.AscCodec, ascending: true, val, out asc))
                {
                    return false;
                }
            }
            TightenUpper(ref highVal, ref highAsc, ref highExcl, val, asc, excl);
        }

        return any;
    }

    private static void TightenLower(ref KeyValue? current, ref byte[]? currentAsc, ref bool currentExcl, KeyValue candidate, byte[] candAsc, bool exclusive)
    {
        if (current is null)
        {
            current = candidate;
            currentAsc = candAsc;
            currentExcl = exclusive;
            return;
        }
        int cmp = candAsc.AsSpan().SequenceCompareTo(currentAsc);
        if (cmp > 0 || (cmp == 0 && exclusive))
        {
            current = candidate;
            currentAsc = candAsc;
            currentExcl = exclusive;
        }
    }

    private static void TightenUpper(ref KeyValue? current, ref byte[]? currentAsc, ref bool currentExcl, KeyValue candidate, byte[] candAsc, bool exclusive)
    {
        if (current is null)
        {
            current = candidate;
            currentAsc = candAsc;
            currentExcl = exclusive;
            return;
        }
        int cmp = candAsc.AsSpan().SequenceCompareTo(currentAsc);
        if (cmp < 0 || (cmp == 0 && exclusive))
        {
            current = candidate;
            currentAsc = candAsc;
            currentExcl = exclusive;
        }
    }

    private static bool TryEncodeField(FieldKeyCodec codec, bool ascending, KeyValue value, out byte[] encoded)
    {
        Span<byte> buf = stackalloc byte[520];
        bool ok = value.Kind == KeyValueKind.Text
            ? IndexKeys.TryWriteField(buf, codec, ascending, value, out int written, TextKeyExtent.WholeSeekArgument)
            : IndexKeys.TryWriteField(buf, codec, ascending, value, out written);
        if (!ok || written <= 0 || written > IndexKeys.RetainedPrefix)
        {
            encoded = [];
            return false;
        }
        encoded = buf[..written].ToArray();
        return true;
    }

    private static KeyValue NegZeroKeyValue(byte typeCode) => typeCode == NativeTypes.Single
        ? new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((uint)BitConverter.SingleToInt32Bits(-0.0f)))
        : new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(-0.0)));

    private static KeyValue PosZeroKeyValue(byte typeCode) => typeCode == NativeTypes.Single
        ? new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((uint)BitConverter.SingleToInt32Bits(0.0f)))
        : new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(0.0)));

    private static byte[] Concat(List<byte> prefix, byte[] suffix)
    {
        var arr = new byte[prefix.Count + suffix.Length];
        prefix.CopyTo(arr, 0);
        suffix.CopyTo(arr, prefix.Count);
        return arr;
    }

    private static byte[] ConcatMarker(List<byte> prefix, byte marker)
    {
        var arr = new byte[prefix.Count + 1];
        prefix.CopyTo(arr, 0);
        arr[prefix.Count] = marker;
        return arr;
    }
}
