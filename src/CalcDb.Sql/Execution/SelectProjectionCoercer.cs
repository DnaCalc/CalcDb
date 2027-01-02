using System.Buffers.Binary;
using System.Globalization;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Single source of truth for ACE SQL SELECT-list evaluation and projection coercion rules shared by
/// <see cref="ProjectOp"/> and <see cref="SelectCursor"/> (Master Plan §5.3, Book v1.3 II-11, C-8).
/// Encapsulates <see cref="IIfProjectionPlan"/> (<c>ConditionalPlan</c>), <c>Switch -&gt; dbBinary</c>, odd-byte
/// <c>BSTR</c> truncation, <c>DATETIME2</c> formatting, <c>GUID</c> wrapping, <c>Bit</c> parameter
/// <c>VT_I2 -&gt; VT_BOOL</c>, <c>BigInt</c> projection conversion, and <c>Decimal(38)</c> DAO/ADO read rules.
/// </summary>
internal static unsafe class SelectProjectionCoercer
{
    /// <summary>
    /// Owned per-operator evaluator bundle for a <see cref="ResultColumn"/>'s <see cref="IIfProjectionPlan"/>
    /// so <see cref="ProjectOp"/> executes without mutating shared <see cref="ExpressionProgram"/> instances.
    /// </summary>
    internal sealed class ConditionalEvaluators : IDisposable
    {
        public ConditionalEvaluators(IIfProjectionPlan plan)
        {
            Condition = plan.Condition?.CreateEvaluator();
            IsNullTarget = plan.IsNullTarget?.CreateEvaluator();
            TrueBranch = plan.TrueBranch.CreateEvaluator();
            FalseBranch = plan.FalseBranch.CreateEvaluator();
        }

        public ExpressionEvaluator? Condition { get; }
        public ExpressionEvaluator? IsNullTarget { get; }
        public ExpressionEvaluator TrueBranch { get; }
        public ExpressionEvaluator FalseBranch { get; }

        public void Dispose()
        {
            Condition?.Dispose();
            IsNullTarget?.Dispose();
            TrueBranch.Dispose();
            FalseBranch.Dispose();
        }
    }

    /// <summary>
    /// Lazily-populated, disposable per-execution cache of <see cref="ExpressionEvaluator"/> and
    /// <see cref="ConditionalEvaluators"/> instances indexed by output column ordinal.
    /// </summary>
    internal sealed class ColumnEvaluatorSet(IReadOnlyList<ResultColumn> columns) : IDisposable
    {
        private readonly ExpressionEvaluator?[] _evaluators = new ExpressionEvaluator?[columns.Count];
        private readonly ConditionalEvaluators?[] _conditionals = new ConditionalEvaluators?[columns.Count];

        public bool TryEvaluate(
            int columnIndex,
            IExpressionRow source,
            ExpressionContext context,
            SqlPhase phase,
            string sqlSource,
            out NativeVariant value,
            out ColumnSemanticFlags flags,
            out SqlFailure? failure)
        {
            ResultColumn col = columns[columnIndex];
            if (col.ConditionalPlan is { } cp)
            {
                ConditionalEvaluators ce = _conditionals[columnIndex] ??= new ConditionalEvaluators(cp);
                return TryEvaluateWithEvaluator(null, ce, source, context, phase, sqlSource, out value, out flags, out failure);
            }
            ExpressionEvaluator eval = _evaluators[columnIndex] ??= col.Program.CreateEvaluator();
            return TryEvaluateWithEvaluator(eval, null, source, context, phase, sqlSource, out value, out flags, out failure);
        }

        public void Dispose()
        {
            for (int i = 0; i < _evaluators.Length; i++)
            {
                _evaluators[i]?.Dispose();
                _evaluators[i] = null;
            }
            for (int i = 0; i < _conditionals.Length; i++)
            {
                _conditionals[i]?.Dispose();
                _conditionals[i] = null;
            }
        }
    }

    internal static void DisposeEvaluators(ExpressionEvaluator?[]? evaluators)
    {
        if (evaluators is null)
        {
            return;
        }
        for (int i = 0; i < evaluators.Length; i++)
        {
            evaluators[i]?.Dispose();
            evaluators[i] = null;
        }
    }

    /// <summary>
    /// Returns true when reading a bare stored <c>Decimal</c> column (or non-Count aggregate over one) with
    /// precision &gt; 28 whose value is non-Null
    /// (r-dec-read/accdb-daofield-sql-literal #73/#74/#116, r-ado-1b/param-decimal-scale #29,
    /// r-q126/agg-mixed-and-edge-types a42..a46).
    /// </summary>
    public static bool IsBarePrecision38DecimalRead(ResultColumn col, in NativeVariant value) =>
        value.Vt != (ushort)VarType.Null
        && ((col.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey
                && col.SourceColumn is { Column: { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: > 28 } })
            || (col.Origin == ColumnOrigin.Aggregate
                && col.Aggregate is not (ResultAggregateKind.Count or ResultAggregateKind.CountRows)
                && col.AggregateColumn is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: > 28 }));

    public static SqlFailure CreateBarePrecision38DecimalFailure(ResultColumn col, SqlPhase phase) =>
        col.Origin == ColumnOrigin.Aggregate
            ? SqlFailure.Open(
                phase,
                "NotModelled.AggregateArgumentType",
                $"reading non-Null {col.Aggregate} aggregate over Decimal column '{col.AggregateColumn!.Name}' of precision {col.AggregateColumn.NumericPrecision} > 28")
            : SqlFailure.Open(
                phase,
                "NotModelled.FieldType",
                $"reading bare Decimal column '{col.SourceColumn!.Column.Name}' of precision {col.SourceColumn.Column.NumericPrecision} > 28");

    /// <summary>
    /// Evaluates one column using owned <see cref="ExpressionEvaluator"/> / <see cref="ConditionalEvaluators"/>
    /// (zero shared mutable state across concurrent executions of a cached <see cref="ExpressionProgram"/>).
    /// </summary>
    public static bool TryEvaluateWithEvaluator(
        ExpressionEvaluator? evaluator,
        ConditionalEvaluators? conditionalEvaluators,
        IExpressionRow source,
        ExpressionContext context,
        SqlPhase phase,
        string sqlSource,
        out NativeVariant value,
        out ColumnSemanticFlags flags,
        out SqlFailure? failure)
    {
        value = default;
        flags = ColumnSemanticFlags.None;
        failure = null;
        if (conditionalEvaluators is { } ce)
        {
            bool condTrue;
            if (ce.IsNullTarget is { } target)
            {
                if (!target.Evaluate(source))
                {
                    failure = SqlFailure.Of(target.LastFailure!, phase, sqlSource, 0, sqlSource.Length);
                    return false;
                }
                condTrue = target.Value.Vt == (ushort)VarType.Null;
            }
            else
            {
                ExpressionEvaluator cond = ce.Condition!;
                if (!cond.Evaluate(source))
                {
                    failure = SqlFailure.Of(cond.LastFailure!, phase, sqlSource, 0, sqlSource.Length);
                    return false;
                }
                if (!TryCoerceConditionToBool(cond.Value, context, phase, out condTrue, out failure))
                {
                    return false;
                }
            }
            ExpressionEvaluator branch = condTrue ? ce.TrueBranch : ce.FalseBranch;
            if (!branch.Evaluate(source))
            {
                failure = SqlFailure.Of(branch.LastFailure!, phase, sqlSource, 0, sqlSource.Length);
                return false;
            }
            value = branch.Value;
            flags = branch.ValueFlags;
            return true;
        }

        if (!evaluator!.Evaluate(source))
        {
            failure = SqlFailure.Of(evaluator.LastFailure!, phase, sqlSource, 0, sqlSource.Length);
            return false;
        }
        value = evaluator.Value;
        flags = evaluator.ValueFlags;
        return true;
    }

    public static bool TryCoerceConditionToBool(
        in NativeVariant cv,
        ExpressionContext context,
        SqlPhase phase,
        out bool condTrue,
        out SqlFailure? failure)
    {
        failure = null;
        switch ((VarType)cv.Vt)
        {
            case VarType.Null:
            case VarType.Empty:
                condTrue = false;
                return true;
            case VarType.Bool:
                condTrue = (short)cv.Int64 != 0;
                return true;
            case VarType.UI1:
            case VarType.I2:
            case VarType.I4:
            case VarType.I8:
                condTrue = cv.Int64 != 0;
                return true;
            case VarType.R4:
            case VarType.R8:
                condTrue = cv.Double != 0.0;
                return true;
            default:
                ScalarOutcome asNum = ScalarKernel.Apply(
                    ScalarDescriptor.Unary(ScalarOperation.CDbl, 0, OperandContract.Expression),
                    cv,
                    context);
                if (!asNum.Succeeded)
                {
                    ScalarFailure sf = asNum.Failure;
                    failure = sf.Kind == ScalarFailureKind.NotModelled
                        ? SqlFailure.Open(phase, $"NotModelled.{sf.Case}", sf.Describe())
                        : SqlFailure.Ace(phase, sf.Number, AceError.Describe(sf.Number));
                    condTrue = false;
                    return false;
                }
                condTrue = asNum.Value.Double != 0.0;
                NativeVariant tmp = asNum.Value;
                SelectValues.Clear(ref tmp);
                return true;
        }
    }

    /// <summary>
    /// Converts a non-Null bare parameter value to its DAO Field.Value representation where it differs from
    /// Parameter.Value (r-sql-13b/params-values-other #22..#118: a Bit parameter holds VT_I2 on Parameter.Value and
    /// projects VT_BOOL -1/0 on Field.Value, preserving VT_NULL).
    /// </summary>
    public static bool TryProjectParameterValue(in NativeVariant source, int? fieldType, out NativeVariant converted)
    {
        if (fieldType == 1 && source.Vt == (ushort)VarType.I2)
        {
            converted = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = (short)source.Int64 != 0 ? -1 : 0 };
            return true;
        }
        converted = default;
        return false;
    }

    /// <summary>
    /// Converts a non-Null projected expression value to the column's static DAO Field.Type where its inner VarType
    /// differs (qualified.md "the DAO Field.Type of a projected column": e.g. IIf(True, 1, 'a') projects VT_I4 as
    /// VT_BSTR "1", Switch(1 = 1, 1.5) projects VT_DECIMAL as VT_R8 1.5, CSng(1) projects VT_R4 as VT_R8 1).
    /// Returns false when no conversion was needed (caller uses <paramref name="source"/> directly) or on failure
    /// (with <paramref name="failure"/> set); returns true with an owned <paramref name="converted"/> on conversion.
    /// </summary>
    public static bool TryProjectValue(
        in NativeVariant source,
        int? fieldType,
        ExpressionContext context,
        SqlPhase phase,
        out NativeVariant converted,
        out SqlFailure? failure,
        bool valueIsExtendedDateTime = false,
        bool isExtendedDateTimeIIf = false,
        bool allowDomainExtendedDateTimeText = false,
        bool valueIsGuid = false)
    {
        converted = default;
        failure = null;
        if (fieldType is not int ft)
        {
            return false;
        }
        if (valueIsExtendedDateTime && ft != 26)
        {
            if (ft == 10 && allowDomainExtendedDateTimeText)
            {
                if (source.Vt is (ushort)VarType.Null or (ushort)VarType.Empty || source.Vt == (ushort)VarType.Bstr)
                {
                    return false;
                }
                if (RelationalOrder.TryReadExtendedDateTimePayload(source, out ExtendedDateTimeValue dt2))
                {
                    // evidence/r-access-udf-context/domain-functions-complex-and-types-accdb (b2-domain-complex-types) and
                    // evidence/r-q126-order-agg-union/mixed-order-group-distinct-accdb (m48: IIf(Id<=2, CDt2, CTxt)):
                    // DATETIME2 projected as Text (Field.Type = 10) formats as "MM/dd/yyyy HH:mm:ss.fffffff".
                    dt2.ToComponents(out int y, out int m, out int d, out int h, out int min, out int s, out int frac7);
                    string formatted = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{m:D2}/{d:D2}/{y:D4} {h:D2}:{min:D2}:{s:D2}.{frac7:D7}");
                    nint bstr = Bstrs.FromUnits(formatted.Length, formatted, static (dest, str) => str.AsSpan().CopyTo(dest));
                    converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
                    return true;
                }
            }
            failure = SqlFailure.Open(
                phase,
                "NotModelled.ExtendedDateTimeProjection",
                $"projecting a DATETIME2 expression result as DAO Field.Type {ft} is not recorded");
            return false;
        }
        if (source.Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
        {
            return false;
        }
        if (isExtendedDateTimeIIf && valueIsExtendedDateTime && ft == 26 && source.Vt == (ushort)(VarType.Array | VarType.UI1))
        {
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 call 253):
            // IIf(ID = 1, D2, Null) projects Field.Type 26, Size 42 returning VT_BSTR "MM/dd/yyyy HH:mm:ss.0000000" (subseconds zeroed).
            if (source.Pointer != 0)
            {
                (int Lower, int Count)[] shape = SafeArrays.Shape(source.Pointer);
                if (shape.Length == 1 && shape[0].Count == ExtendedDateTimeCodec.PayloadBytes)
                {
                    ReadOnlySpan<byte> payload = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(source.Pointer, shape[0].Lower), shape[0].Count);
                    if (ExtendedDateTimeCodec.TryDecode(payload, out ExtendedDateTimeValue dt2))
                    {
                        dt2.ToComponents(out int y, out int m, out int d, out int h, out int min, out int s, out _);
                        string formatted = string.Create(
                            CultureInfo.InvariantCulture,
                            $"{m:D2}/{d:D2}/{y:D4} {h:D2}:{min:D2}:{s:D2}.0000000");
                        nint bstr = Bstrs.FromUnits(formatted.Length, formatted, static (dest, str) => str.AsSpan().CopyTo(dest));
                        converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
                        return true;
                    }
                }
            }
            return false;
        }
        if (ft == 15 && source.Vt == (ushort)VarType.Bstr)
        {
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 call 280):
            // IIf(IsNull(G), {00000000-0000-0000-0000-000000000000}, G) projects literal {guid} as "{guid {00000000-...}}".
            ReadOnlySpan<char> chars = Bstrs.Chars(source.Pointer);
            if (!chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) && Guid.TryParse(chars, out Guid g))
            {
                string wrapped = "{guid {" + g.ToString("D").ToUpperInvariant() + "}}";
                nint bstr = Bstrs.FromUnits(wrapped.Length, wrapped, static (dest, str) => str.AsSpan().CopyTo(dest));
                converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
                return true;
            }
            return false;
        }
        if (ft == 9 && source.Vt != (ushort)(VarType.Array | VarType.UI1))
        {
            // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 89-106 mo4, mo4b):
            // Switch with a Null value arm alongside non-Text arms projects Field.Type = 9 (dbBinary) carrying raw VARIANT
            // payload bytes: VT_BOOL -> 2-byte LE Int16, VT_I4 -> 4-byte LE Int32, VT_DATE -> 8-byte LE IEEE-754 double,
            // VT_DECIMAL -> UTF-16LE bytes of the stringified decimal (e.g. 2.5 -> 32002e003500).
            Span<byte> stackBuf = stackalloc byte[8];
            int len;
            switch ((VarType)source.Vt)
            {
                // SQL True/False literals in Switch arms (mo4 call 182: Switch(..., ID=5, True) -> ffff) evaluate to
                // VT_I2 (-1 / 0) in ExpressionEvaluator; non-boolean VT_I2 values remain unrecorded and stay refused below.
                case VarType.Bool:
                case VarType.I2 when (short)source.Int64 is -1 or 0:
                    BinaryPrimitives.WriteInt16LittleEndian(stackBuf, (short)source.Int64);
                    len = 2;
                    break;
                case VarType.I4:
                    BinaryPrimitives.WriteInt32LittleEndian(stackBuf, (int)source.Int64);
                    len = 4;
                    break;
                case VarType.Date:
                    BinaryPrimitives.WriteInt64LittleEndian(stackBuf, BitConverter.DoubleToInt64Bits(source.Double));
                    len = 8;
                    break;
                case VarType.Decimal:
                    {
                        ScalarOutcome asStr = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CStr, 0, OperandContract.Expression), source, context);
                        if (!asStr.Succeeded || asStr.Value.Vt != (ushort)VarType.Bstr)
                        {
                            failure = SqlFailure.Open(phase, "NotModelled.BinaryVariantProjection", "converting VT_DECIMAL to dbBinary UTF-16LE bytes failed");
                            return false;
                        }
                        try
                        {
                            ReadOnlySpan<byte> bstrBytes = Bstrs.Bytes(asStr.Value.Pointer);
                            nint arr = SafeArrays.Create(VarType.UI1, (0, bstrBytes.Length));
                            if (bstrBytes.Length > 0)
                            {
                                bstrBytes.CopyTo(new Span<byte>((byte*)SafeArrays.ElementPointer(arr, 0), bstrBytes.Length));
                            }
                            converted = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };
                            return true;
                        }
                        finally
                        {
                            NativeVariant tmp = asStr.Value;
                            SelectValues.Clear(ref tmp);
                        }
                    }
                default:
                    failure = SqlFailure.Open(phase, "NotModelled.BinaryVariantProjection", $"projecting VarType {source.Type} into dbBinary (9) is not recorded");
                    return false;
            }
            nint bytesArr = SafeArrays.Create(VarType.UI1, (0, len));
            stackBuf[..len].CopyTo(new Span<byte>((byte*)SafeArrays.ElementPointer(bytesArr, 0), len));
            converted = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = bytesArr };
            return true;
        }
        if (ft == 10 && source.Vt == (ushort)VarType.Bstr)
        {
            ReadOnlySpan<byte> rawBytes = Bstrs.Bytes(source.Pointer);
            if ((rawBytes.Length & 1) != 0)
            {
                // evidence/r-expr-1/inv-string-functions (#130 MidB('abcd', 2): 7B -> 6B 006200630064),
                // evidence/r-expr-1b/str-strconv-modes (#178 StrConv('abc', 128): 3B -> 2B 6162):
                // projecting an odd-byte BSTR to a DAO Text (Field.Type = 10) column truncates the trailing odd byte
                // to whole UTF-16 code units.
                nint evenBstr = Bstrs.FromBytes(rawBytes[..(rawBytes.Length & ~1)]);
                converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = evenBstr };
                return true;
            }
            if (valueIsGuid)
            {
                ReadOnlySpan<char> chars = Bstrs.Chars(source.Pointer);
                if (chars.Length >= 8
                    && chars[0] == '{'
                    && chars[^1] == '}'
                    && chars.StartsWith("{guid {", StringComparison.OrdinalIgnoreCase)
                    && chars[^2] == '}')
                {
                    // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m29, m31, m33):
                    // GUID column projected through a Text (Field.Type = 10) expression strips the "{guid ...}" wrapper -> "{...}".
                    ReadOnlySpan<char> unwrapped = chars[6..^1];
                    nint unwrappedBstr = Bstrs.FromUnits(unwrapped.Length, unwrapped, static (dest, s) => s.CopyTo(dest));
                    converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = unwrappedBstr };
                    return true;
                }
            }
            return false;
        }
        if (ft == 10 && source.Vt == (ushort)(VarType.Array | VarType.UI1))
        {
            // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m28, m29):
            // Binary column projected through a Text (Field.Type = 10) expression reinterprets its raw bytes as UTF-16LE.
            if (source.Pointer == 0)
            {
                return false;
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(source.Pointer);
            if (shape.Length != 1)
            {
                return false;
            }
            int evenLen = shape[0].Count & ~1;
            nint binBstr = evenLen == 0
                ? Bstrs.FromUnits(0, 0, static (_, _) => { })
                : Bstrs.FromBytes(new ReadOnlySpan<byte>(SafeArrays.ElementPointer(source.Pointer, shape[0].Lower), evenLen));
            converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = binBstr };
            return true;
        }
        if (ft == 10 && source.Vt == (ushort)VarType.Bool)
        {
            // r-q52-ddl-make-domain/domain-all-scalar-dao-* (#74 DLookup('Active', 'Items')),
            // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m09, m25):
            // Yes/No projected through a Text column formats as "-1" / "0", not "True" / "False".
            string text = (short)source.Int64 != 0 ? "-1" : "0";
            nint bstr = Bstrs.FromUnits(text.Length, text, static (dest, s) => s.AsSpan().CopyTo(dest));
            converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
            return true;
        }
        if (ft == 10 && source.Vt == (ushort)VarType.I8)
        {
            // evidence/r-q126-order-agg-union/mixed-order-group-distinct-accdb (m45): BigInt -> Text formats as invariant integer text.
            string text = source.Int64.ToString(CultureInfo.InvariantCulture);
            nint bstr = Bstrs.FromUnits(text.Length, text, static (dest, s) => s.AsSpan().CopyTo(dest));
            converted = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
            return true;
        }
        if (ft == 4 && source.Vt == (ushort)VarType.Bool)
        {
            // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m23, m24): Yes/No -> Long is -1 / 0.
            converted = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)(short)source.Int64 };
            return true;
        }
        if (ft == 8 && source.Vt == (ushort)VarType.Bool)
        {
            // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m22): Yes/No -> Date is -1.0 / 0.0.
            converted = new NativeVariant { Vt = (ushort)VarType.Date, Double = (short)source.Int64 };
            return true;
        }
        if (ft == 16)
        {
            if (source.Vt == (ushort)VarType.I8)
            {
                return false;
            }
            if (source.Vt == (ushort)VarType.Decimal)
            {
                // evidence/r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1 calls 51..84),
                // evidence/r-fix-expr-sql/bigint-stored-arith (39720af343.a1 calls 654, 1014, 1374, 1734),
                // evidence/r-expr-1/b-integer-widening (f50cf473da.a1 calls 361, 376):
                // VT_DECIMAL -> BigInt (16) requires hi32 == 0, uses banker's rounding, and fails 3464 on overflow / hi32 != 0.
                if (OwnedVariant.ReadDecimal(source).TryToAceBigInt(out long decBigInt))
                {
                    converted = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = decBigInt };
                    return true;
                }
                failure = SqlFailure.Ace(phase, AceError.TypeMismatch, AceError.Describe(AceError.TypeMismatch));
                return false;
            }
            // evidence/r-def-expr-sql/expr-bigint-stored-arith, evidence/r-q47-bigint-expr-edges/bi-select-arith-*:
            // Projected dbBigInt (16) converts inner expression values (e.g. VT_R8 from '/', overflowed '+', '-', '*', '-B')
            // to VT_I8 via VariantChangeTypeEx; out-of-range fails 6 (Overflow), mismatch fails 3464.
            NativeVariant src = source;
            if (OwnedVariant.TryChangeScalar(&src, VarType.I8, context.Lcid, out converted, out int hr))
            {
                return true;
            }
            const int DispETypeMismatch = unchecked((int)0x80020005);
            const int DispEOverflow = unchecked((int)0x8002000A);
            failure = hr switch
            {
                DispEOverflow => SqlFailure.Ace(phase, AceError.Overflow, AceError.Describe(AceError.Overflow)),
                DispETypeMismatch => SqlFailure.Ace(phase, AceError.TypeMismatch, AceError.Describe(AceError.TypeMismatch)),
                _ => SqlFailure.Open(phase, "NotModelled.BigIntProjection", $"projecting VarType {source.Type} into BigInt (hr 0x{hr:X8})"),
            };
            return false;
        }
        (VarType target, ScalarOperation op) = ft switch
        {
            3 => (VarType.I2, ScalarOperation.CInt),
            4 => (VarType.I4, ScalarOperation.CLng),
            5 => (VarType.Currency, ScalarOperation.CCur),
            7 => (VarType.R8, ScalarOperation.CDbl),
            8 => (VarType.Date, ScalarOperation.CDate),
            10 => (VarType.Bstr, ScalarOperation.CStr),
            _ => (VarType.Empty, default),
        };
        if (target == VarType.Empty || source.Vt == (ushort)target)
        {
            return false;
        }
        ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(op, 0, OperandContract.Expression), source, context);
        if (!r.Succeeded)
        {
            ScalarFailure f = r.Failure;
            failure = f.Kind == ScalarFailureKind.NotModelled
                ? SqlFailure.Open(phase, $"NotModelled.{f.Case}", f.Describe())
                : SqlFailure.Ace(phase, f.Number, AceError.Describe(f.Number));
            return false;
        }
        converted = r.Value;
        return true;
    }

    /// <summary>
    /// Applies full SELECT-list projection coercion for <paramref name="col"/> over an evaluated raw value + flags,
    /// returning an owned <paramref name="owned"/> variant and updated <paramref name="flags"/>.
    /// </summary>
    public static bool TryCoerceProjectedColumn(
        ResultColumn col,
        int? effectiveFieldType,
        in NativeVariant rawValue,
        ColumnSemanticFlags rawFlags,
        BoundSelect plan,
        SqlPhase phase,
        bool allowDomainExtendedDateTimeText,
        out NativeVariant owned,
        out ColumnSemanticFlags resultFlags,
        out SqlFailure? failure)
    {
        owned = default;
        resultFlags = rawFlags;
        failure = null;

        if (IsBarePrecision38DecimalRead(col, rawValue))
        {
            // r-dec-read/accdb-daofield-sql-literal #73/#74/#116, r-ado-1b/param-decimal-scale #29,
            // r-q126/agg-mixed-and-edge-types a42..a46:
            // Precision-38 Decimal values evaluate in SQL expressions (WHERE N = ?, CStr(N), CDbl(N)) and ADO
            // reads, while non-Null bare DAO Field.Value / non-Count aggregate reads refuse cleanly.
            failure = CreateBarePrecision38DecimalFailure(col, phase);
            return false;
        }

        if (col.Origin == ColumnOrigin.Expression
            && !(plan.SuppressUnboundExpressionProjection && col.TypeRule != ColumnTypeRule.Bound))
        {
            bool rawIsExtDt = (rawFlags & ColumnSemanticFlags.ExtendedDateTime) != 0;
            bool rawIsGuid = (rawFlags & ColumnSemanticFlags.Guid) != 0;
            bool allowDt2Text = allowDomainExtendedDateTimeText || !col.IsDomainFunctionCall;
            if (TryProjectValue(
                rawValue,
                effectiveFieldType,
                plan.Context,
                phase,
                out NativeVariant projected,
                out SqlFailure? projFailure,
                rawIsExtDt,
                col.IsExtendedDateTimeIIf,
                allowDomainExtendedDateTimeText: allowDt2Text,
                valueIsGuid: rawIsGuid))
            {
                owned = projected;
                if (effectiveFieldType == 15)
                {
                    resultFlags |= ColumnSemanticFlags.Guid;
                }
                return true;
            }
            if (projFailure is not null)
            {
                failure = projFailure;
                return false;
            }
        }
        else if (col.Origin == ColumnOrigin.Parameter
            && TryProjectParameterValue(rawValue, effectiveFieldType, out NativeVariant paramProjected))
        {
            owned = paramProjected;
            resultFlags |= ColumnSemanticFlags.Boolean;
            return true;
        }

        if (effectiveFieldType == 15 && rawValue.Vt != (ushort)VarType.Null && rawValue.Vt != (ushort)VarType.Empty)
        {
            resultFlags |= ColumnSemanticFlags.Guid;
        }
        owned = SelectValues.Copy(rawValue);
        return true;
    }
}
