using CalcDb.Foundation;

namespace CalcDb.Values.Scalar;

/// <summary>
/// CalcDb's scalar rules above oleaut32 (W-02/shared-scalar-services; II-10 §§5–9, 12; owner decision 2026-11-20,
/// docs/work/oleaut32-usage.md): ACE's result types, Null propagation, failure numbers and comparison context. oleaut32's
/// Var* functions compute where ACE's answer is theirs; the rules where ACE differs are written here, each with the
/// qualified.md note (R-EXPR-1) that establishes it. A case no record decides is a named <see cref="NotModelledCase"/>.
/// Operands are borrowed for the call; the outcome owns its value. Nothing is allocated on the path of a fixed-width
/// result, and failure text is built only on request (The Plan §3.2).
/// </summary>
public static unsafe partial class ScalarKernel
{
    /// <summary>VarCmp's VARCMP_EQ and VARCMP_NULL; VARCMP_LT and VARCMP_GT are one below and one above EQ.</summary>
    private const int VarCmpEqual = 1, VarCmpNull = 3;

    private const short True = -1, False = 0;

    /// <summary>A unary operator or one-argument function (Negate, Not, the conversions and functions).</summary>
    public static ScalarOutcome Apply(in ScalarDescriptor d, in NativeVariant operand, ExpressionContext context)
    {
        if (d.Arity != 1)
        {
            throw new ArgumentException("A one-operand descriptor is expected.", nameof(d));
        }
        fixed (NativeVariant* a = &operand)
        {
            return Dispatch(d, a, null, context);
        }
    }

    /// <summary>A binary operator or two-argument function.</summary>
    public static ScalarOutcome Apply(in ScalarDescriptor d, in NativeVariant left, in NativeVariant right, ExpressionContext context)
    {
        if (d.Arity != 2)
        {
            throw new ArgumentException("A two-operand descriptor is expected.", nameof(d));
        }
        fixed (NativeVariant* a = &left)
        fixed (NativeVariant* b = &right)
        {
            return Dispatch(d, a, b, context);
        }
    }

    /// <summary>A three-argument function (DateSerial).</summary>
    public static ScalarOutcome Apply(in ScalarDescriptor d, in NativeVariant first, in NativeVariant second, in NativeVariant third, ExpressionContext context)
    {
        if (d.Arity != 3)
        {
            throw new ArgumentException("A three-operand descriptor is expected.", nameof(d));
        }
        fixed (NativeVariant* a = &first)
        fixed (NativeVariant* b = &second)
        fixed (NativeVariant* t = &third)
        {
            return d.Operation switch
            {
                ScalarOperation.DateSerial => DateSerial(d, a, b, t, context),
                ScalarOperation.Mid => MidPart(d, a, b, t, context),
                _ => throw new ArgumentOutOfRangeException(nameof(d)),
            };
        }
    }

    private static ScalarOutcome Dispatch(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c) => d.Operation switch
    {
        ScalarOperation.Add or ScalarOperation.Subtract or ScalarOperation.Multiply or ScalarOperation.Divide
            or ScalarOperation.IntegerDivide or ScalarOperation.Modulo or ScalarOperation.Power => Arithmetic(d, a, b, c),
        ScalarOperation.Concatenate => Concatenate(d, a, b, c),
        ScalarOperation.Negate => Negate(d, a),
        >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual => Compare(d, a, b, c),
        >= ScalarOperation.Not and <= ScalarOperation.Imp => Logical(d, a, b, c),
        ScalarOperation.CBool => ToBoolean(d, a, c),
        ScalarOperation.CByte => ToByte(d, a, c),
        ScalarOperation.CInt => Convert(d, a, c, VarType.I2),
        ScalarOperation.CLng => Convert(d, a, c, VarType.I4),
        ScalarOperation.CSng => Convert(d, a, c, VarType.R4),
        ScalarOperation.CDbl => Convert(d, a, c, VarType.R8),
        ScalarOperation.CCur => Convert(d, a, c, VarType.Currency),
        ScalarOperation.CDate => ToDate(d, a, c),
        ScalarOperation.CStr => ToText(d, a, c),
        ScalarOperation.CVar => Identity(d, a),
        ScalarOperation.CDec => TwoArgCDec(d, a, c),
        ScalarOperation.Int or ScalarOperation.Fix or ScalarOperation.Abs => Numeric(d, a),
        ScalarOperation.Sgn => Sign(d, a, c),
        ScalarOperation.Round => Round(d, a, b, c),
        ScalarOperation.IsNull => Boolean(Tag(a) == VarType.Null),
        ScalarOperation.IsEmpty => Boolean(Tag(a) == VarType.Empty),
        ScalarOperation.IsError => Boolean(Tag(a) == VarType.Error),
        ScalarOperation.Nz => Nz(d, a, b),
        ScalarOperation.Len => Length(d, a, c),
        ScalarOperation.UCase => UpperCase(d, a, c),
        ScalarOperation.Chr => Character(d, a, c),
        ScalarOperation.Val => Value(d, a),
        ScalarOperation.Left or ScalarOperation.Right => EdgePart(d, a, b, c),
        ScalarOperation.Mid => MidPart(d, a, b, null, c),
        _ => throw new ArgumentOutOfRangeException(nameof(d)),
    };

    // ---- Arithmetic -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// + - * / \ Mod ^ through oleaut32's Var* (qualified.md "R-EXPR-1 Branch B"): its result types are ACE's inner types
    /// (Byte+Byte → Integer, Integer overflow → Long, Single/Single → Single, Currency+Double → Currency, Date+Decimal →
    /// Decimal, text+text concatenates, numeric text adds as Double, Null propagates). ACE differs in one place: a Long
    /// result that overflows widens to Double only when both operands are literals (<c>2147483647 + 1</c>); with a typed
    /// source (<c>CLng(2147483647) + CLng(1)</c>, a stored Long) it fails with 6. A constant folded at open
    /// (<see cref="ExpressionContext.FoldsAtOpen"/>) keeps oleaut32's widening (qualified.md R-EXPR-1 EXPR-STAGE,
    /// r-q3-sql/constant-phase-2: <c>Abs(CLng(2147483647)+CLng(1))</c> reads 2147483648).
    /// </summary>
    private static ScalarOutcome Arithmetic(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c)
    {
        if (Admit(d, a) is { } refusedLeft)
        {
            return refusedLeft;
        }
        if (Admit(d, b) is { } refusedRight)
        {
            return refusedRight;
        }
        VarType ta = Tag(a), tb = Tag(b);
        bool scaled = d.Operation <= ScalarOperation.Divide;
        if (scaled && ((ta == VarType.Decimal && !d.First.Origin.IsComputed()) || (tb == VarType.Decimal && !d.Second.Origin.IsComputed()))
            && !IsAdmittedStoredDecimalArithmetic(d, a, b, ta, tb))
        {
            return Open(d, NotModelledCase.StoredDecimalArithmetic);
        }
        if ((ta == VarType.I8 && tb == VarType.Decimal) || (ta == VarType.Decimal && tb == VarType.I8))
        {
            // evidence/r-fix-expr-sql/bigint-stored-arith (39720af343.a1 calls 639..655, 999..1015, 1359..1375, 1719..1735) &
            // evidence/r-expr-1/b-integer-widening (f50cf473da.a1 calls 349..378): BigInt + DecimalLiteral evaluates via
            // oleaut32 VarAdd to exact VT_DECIMAL (VarType = 14); other operators or stored DECIMAL + BIGINT stay refused.
            bool admittedBigIntPlusDecimalLiteral = d.Operation == ScalarOperation.Add
                && ta == VarType.I8
                && d.First.Origin != OperandOrigin.Parameter
                && d.Second.Origin == OperandOrigin.Literal;
            if (!admittedBigIntPlusDecimalLiteral)
            {
                return Open(d, NotModelledCase.BigIntWithDecimal);
            }
        }
        NativeVariant r = default;
        int hr = d.Operation switch
        {
            ScalarOperation.Add => OleAut.VarAdd(a, b, &r),
            ScalarOperation.Subtract => OleAut.VarSub(a, b, &r),
            ScalarOperation.Multiply => OleAut.VarMul(a, b, &r),
            ScalarOperation.Divide => OleAut.VarDiv(a, b, &r),
            ScalarOperation.IntegerDivide => OleAut.VarIdiv(a, b, &r),
            ScalarOperation.Modulo => OleAut.VarMod(a, b, &r),
            _ => OleAut.VarPow(a, b, &r),
        };
        if (hr < 0)
        {
            // num-power-operator: 0 ^ -1 and (-2) ^ 0.5, where VarPow answers E_INVALIDARG, fail 440.
            return d.Operation == ScalarOperation.Power && hr == OleAut.E_INVALIDARG ? Fail(d, AceError.AutomationError) : Failure(d, hr);
        }
        if (d.Operation <= ScalarOperation.Multiply && Tag(&r) == VarType.R8 && IsIntegral(ta) && IsIntegral(tb))
        {
            // oleaut32 widened a Long overflow to Double (arith-overflow-promotion, b-integer-widening).
            if (c.FoldsAtOpen || (d.First.Origin == OperandOrigin.Literal && d.Second.Origin == OperandOrigin.Literal))
            {
                return ScalarOutcome.Of(r);
            }
            return d.First.IsTypedSource || d.Second.IsTypedSource ? Fail(d, AceError.Overflow) : Open(d, NotModelledCase.LongOverflowOfExpression);
        }
        // evidence/r-def-expr-sql/expr-bigint-stored-arith: oleaut32 widens VT_I8 +, -, *, / to VT_R8 on overflow
        // (or always for '/'), so inner VarType(...) sees 5 (Double) while SQL projection to Field.Type = 16 converts
        // back to VT_I8 and raises 6 (Overflow) when out of 64-bit range (SelectCursor.TryProjectValue).
        return ScalarOutcome.Of(r);
    }

    private static unsafe bool IsAdmittedStoredDecimalArithmetic(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, VarType ta, VarType tb)
    {
        bool firstStored = ta == VarType.Decimal && !d.First.Origin.IsComputed();
        bool secondStored = tb == VarType.Decimal && !d.Second.Origin.IsComputed();
        if ((firstStored && d.First.Origin != OperandOrigin.Field)
            || (secondStored && d.Second.Origin != OperandOrigin.Field))
        {
            return false;
        }
        if (firstStored && secondStored)
        {
            // fields-meta-decimal-expressions (N + N), create-fdec-dao-put & create-fdec-sql-literal (FDecS + FDecS),
            // dec-scale-compare (c + c, a + b, a * b, a - b).
            if (!OwnedVariant.TryReadDecimal(*a, out DecimalValue decA, out _)
                || !OwnedVariant.TryReadDecimal(*b, out DecimalValue decB, out _))
            {
                return false;
            }
            byte sa = decA.Scale;
            byte sb = decB.Scale;
            bool mismatchedPair = (sa == 4 && sb == 20) || (sa == 20 && sb == 4);
            return d.Operation switch
            {
                ScalarOperation.Add => sa == sb || mismatchedPair,
                ScalarOperation.Subtract or ScalarOperation.Multiply => mismatchedPair,
                _ => false,
            };
        }
        VarType other = firstStored ? tb : ta;
        if (other == VarType.Null)
        {
            return d.Operation switch
            {
                ScalarOperation.Add => firstStored || d.First.Declared is VarType.Currency or VarType.R8,
                ScalarOperation.Multiply or ScalarOperation.Divide => firstStored,
                _ => false,
            };
        }
        return d.Operation switch
        {
            // fields-meta-decimal-expressions (N + 1), create-fdec-dao-put & create-fdec-sql-literal (FDecS + 1, FDecI + 1),
            // dec-fixed-point-fidelity (M + 0, M + C, M + D), dec-mixed-precedence (M + L, M + C, C + M, M + D, D + M).
            ScalarOperation.Add => (firstStored && other == VarType.I4) || other is VarType.Currency or VarType.R8,
            // fields-meta-decimal-expressions (N * 1.5), create-fdec-dao-put & create-fdec-sql-literal (FDecS * 3, FDecI * 2),
            // dec-fixed-point-fidelity (M * 1, M * C), dec-mixed-precedence (M * L), dec-scale-compare (c * 1).
            ScalarOperation.Multiply => firstStored && (other is VarType.I4 or VarType.Currency || (other == VarType.Decimal && d.Second.Origin == OperandOrigin.Literal)),
            // fields-meta-decimal-expressions (N / 2), create-fdec-dao-put & create-fdec-sql-literal (FDecS / 3, FDecI / 7),
            // dec-fixed-point-fidelity (M / 1).
            ScalarOperation.Divide => firstStored && other == VarType.I4,
            _ => false,
        };
    }

    /// <summary>
    /// Unary minus through VarNeg (arith-overflow-promotion: <c>-CByte(1)</c> is Integer -1, <c>-'3'</c> Double -3). VarNeg
    /// widens Integer -32768 to Long and Long -2147483648 to Double; ACE fails both with 6 (<c>-CInt(-32768)</c>,
    /// <c>-CLng(-2147483648)</c>). For VT_I8 -9223372036854775808, VarNeg widens to VT_R8 so VarType(-B) is 5 and
    /// SQL projection to Field.Type = 16 raises 6 (evidence/r-def-expr-sql/expr-bigint-stored-arith).
    /// </summary>
    private static ScalarOutcome Negate(in ScalarDescriptor d, NativeVariant* a)
    {
        if (Admit(d, a) is { } refused)
        {
            return refused;
        }
        VarType ta = Tag(a);
        NativeVariant r = default;
        int hr = OleAut.VarNeg(a, &r);
        if (hr < 0)
        {
            return Failure(d, hr);
        }
        if ((ta == VarType.I2 || ta == VarType.I4) && Tag(&r) != ta)
        {
            OleAut.VariantClear(&r);
            return d.First.IsTypedSource ? Fail(d, AceError.Overflow) : Open(d, NotModelledCase.NegateOverflowOfLiteral);
        }
        return ScalarOutcome.Of(r);
    }

    /// <summary>
    /// <c>&amp;</c> (b-plus-versus-concat, op-concat-number-forms): each operand's text under the context's locale,
    /// Null as empty text; Null &amp; Null is Null. Numbers and dates take oleaut32's text form (VariantChangeTypeEx with
    /// the context's LCID, not VarCat, which uses the thread's locale).
    /// </summary>
    private static ScalarOutcome Concatenate(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c)
    {
        if (Tag(a) == VarType.Null && Tag(b) == VarType.Null)
        {
            return Null();
        }
        NativeVariant ta = default, tb = default;
        try
        {
            if (TextOf(d, a, c, &ta) is { } refusedLeft)
            {
                return refusedLeft;
            }
            if (TextOf(d, b, c, &tb) is { } refusedRight)
            {
                return refusedRight;
            }
            var parts = new TextPair(Text(a, &ta), Text(b, &tb));
            nint bstr = Bstrs.FromUnits(parts.Left.Length + parts.Right.Length, parts, static (span, p) =>
            {
                p.Left.CopyTo(span);
                p.Right.CopyTo(span[p.Left.Length..]);
            });
            return Bstr(bstr);
        }
        finally
        {
            OleAut.VariantClear(&ta);
            OleAut.VariantClear(&tb);
        }
    }

    private readonly ref struct TextPair(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        public ReadOnlySpan<char> Left { get; } = left;

        public ReadOnlySpan<char> Right { get; } = right;
    }

    /// <summary>The text of a BSTR operand itself, or of its converted form in <paramref name="converted"/>; Null is empty.</summary>
    private static ReadOnlySpan<char> Text(NativeVariant* operand, NativeVariant* converted) => Tag(operand) switch
    {
        VarType.Null => default,
        VarType.Bstr => Bstrs.Chars(operand->Pointer),
        _ => Bstrs.Chars(converted->Pointer),
    };

    /// <summary>Convert a non-text, non-Null operand to text into <paramref name="text"/>; null when it needs none or succeeded.</summary>
    private static ScalarOutcome? TextOf(in ScalarDescriptor d, NativeVariant* operand, ExpressionContext c, NativeVariant* text)
    {
        VarType t = Tag(operand);
        if (t is VarType.Null or VarType.Bstr)
        {
            return null;
        }
        if (t == VarType.Bool)
        {
            return Open(d, NotModelledCase.BooleanToText);
        }
        if (Admit(d, operand) is { } refused)
        {
            return refused;
        }
        int hr = OleAut.VariantChangeTypeEx(text, operand, c.Lcid, 0, (ushort)VarType.Bstr);
        return hr < 0 ? Failure(d, hr) : null;
    }

    // ---- Comparison -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// = &lt;&gt; &lt; &lt;= &gt; &gt;= (qualified.md "text against number comparison", "Boolean comparisons by operand origin and operator";
    /// cmp-cross-types, r-q43-schema-lval-index/bool-cmp-*): VT_I2 -1 or 0, or Null when an operand is Null.
    /// <list type="bullet">
    /// <item>Stored <c>YESNO</c> column (<c>OperandOrigin.Field</c>): compares numerically as -1/0 against numbers; always fails
    /// 3464 against text (all 6 operators); vs Date/Time stays refused by name (<see cref="NotModelledCase.BooleanComparison"/>).</item>
    /// <item><c>True</c>/<c>False</c> literal with <c>=</c>/<c>&lt;&gt;</c>: coerces the other non-Null operand by SQL predicate
    /// truthiness (<c>0</c>, <c>#12/30/1899#</c>, <c>'0'</c> are False; other numbers, dates, and strings including <c>''</c>,
    /// <c>'False'</c>, <c>'x'</c>, <c>' '</c> are True; unrecorded zero-like text spellings such as <c>'0.0'</c> stay named),
    /// symmetric in operand order.</item>
    /// <item><c>True</c>/<c>False</c> literal with <c>&lt;</c>/<c>&lt;=</c>/<c>&gt;</c>/<c>&gt;=</c>: compares numerically as -1/0
    /// against Boolean/number/date; against text, <c>True</c> fails 3464 in both orders while <c>False</c> compares as <c>"0"</c>
    /// in Database (General) collation.</item>
    /// <item>Computed <c>VT_I2</c> Boolean expression (<c>(1=1)</c>, <c>(S &lt;&gt; 'a')</c>, <c>CBool(…)</c>): compares numerically
    /// -1/0 against numbers; against text (all 6 operators) stringifies to <c>"-1"</c>/<c>"0"</c> and compares in Database (General)
    /// collation; vs Date/Time stays named. <c>CInt(-1) = '-1'</c> and <c>CInt(0) = '0'</c> (<c>bool-cmp-text-disc-accdb</c> calls 105, 109)
    /// stringify the same way while plain integer literals (<c>0 = '0'</c>, <c>-1 &lt; 'a'</c>) fail 3464.</item>
    /// </list>
    /// Two texts compare under the context's mode; a number against text fails 3464; a date literal or computed date against
    /// text compares as less than any text (<c>#2024-03-05# = '2024-03-05'</c> is 0, <c>&lt; 'abc'</c> is -1), while a stored Date
    /// field against text fails 3464 (Find <c>D = '1/15/2020'</c>, r-cursor-1b/find-date-forms). Numbers compare through VarCmp,
    /// except Single/Double against Decimal: ACE converts the floating operand to Decimal (<c>VarDecFromR4</c>/<c>VarDecFromR8</c>)
    /// and compares as Decimal, falling back to Double (<c>VarR8FromDec</c>) on Decimal overflow
    /// (<c>r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb</c>, <c>r-expr-1b/num-sqr-exp-log-trig</c>).
    /// </summary>
    private static ScalarOutcome Compare(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c)
    {
        VarType ta = Tag(a), tb = Tag(b);
        if (ta == VarType.Null || tb == VarType.Null)
        {
            return Null();
        }
        if (Admit(d, a) is { } refusedLeft)
        {
            return refusedLeft;
        }
        if (Admit(d, b) is { } refusedRight)
        {
            return refusedRight;
        }
        BooleanOrigin originA = ClassifyBoolean(ta, d.First);
        BooleanOrigin originB = ClassifyBoolean(tb, d.Second);
        if (originA != BooleanOrigin.None || originB != BooleanOrigin.None)
        {
            if (originA == BooleanOrigin.InvalidRuntimeTag || originB == BooleanOrigin.InvalidRuntimeTag)
            {
                return Open(d, NotModelledCase.BooleanComparison);
            }
            if (originA != BooleanOrigin.None && originB != BooleanOrigin.None)
            {
                if (!IsAdmittedBooleanPair(d.Operation, originA, originB))
                {
                    return Open(d, NotModelledCase.BooleanComparison);
                }
                return CompareNumeric(d, a, b, c);
            }
            return CompareMixedBoolean(d, a, b, ta, tb, originA, originB, c);
        }
        int order;
        if (ta == VarType.Bstr && tb == VarType.Bstr)
        {
            if (TextOrder(d, a, b, c, out order) is { } open)
            {
                return open;
            }
        }
        else if (ta == VarType.Bstr || tb == VarType.Bstr)
        {
            bool textLeft = ta == VarType.Bstr;
            NativeVariant* other = textLeft ? b : a;
            NativeVariant* textOp = textLeft ? a : b;
            OperandContract otherContract = textLeft ? d.Second : d.First;
            VarType number = textLeft ? tb : ta;
            if (number == VarType.I2 && otherContract == OperandContract.CIntFunctionResult)
            {
                // r-q43-schema-lval-index/bool-cmp-text-disc-accdb calls 105, 109: CInt(-1) = '-1' and CInt(0) = '0'
                // stringify to "-1"/"0" and compare in Database (General) collation. Other CInt values or operators
                // against text have no retained record and stay refused by name rather than guessing 3464.
                short val = *(short*)&other->Int64;
                if (d.Operation == ScalarOperation.Equal && val is -1 or 0)
                {
                    return CompareStringifiedBoolean(d, val == -1 ? "-1" : "0", textOp, boolIsLeft: !textLeft, c);
                }
                return Open(d, NotModelledCase.BooleanComparison);
            }
            if (number != VarType.Date)
            {
                return Fail(d, AceError.TypeMismatch);
            }
            if (otherContract.Origin == OperandOrigin.Field)
            {
                return Fail(d, AceError.TypeMismatch);
            }
            if (otherContract.Origin is OperandOrigin.Parameter or OperandOrigin.FunctionResult or OperandOrigin.Derived)
            {
                return Open(d, NotModelledCase.DateAgainstText);
            }
            order = ta == VarType.Date ? -1 : 1;
        }
        else
        {
            int cmp = NumericOrder(d, a, b, c, out ScalarOutcome? failed);
            if (failed is { } f)
            {
                return f;
            }
            order = cmp - VarCmpEqual;
        }
        return Boolean(Holds(d.Operation, order));
    }

    private enum BooleanOrigin : byte
    {
        None,
        StoredField,
        Literal,
        Computed,
        Parameter,
        Derived,
        InvalidRuntimeTag,
    }

    private static bool IsAdmittedBooleanPair(ScalarOperation op, BooleanOrigin a, BooleanOrigin b)
    {
        if (a == BooleanOrigin.Derived || b == BooleanOrigin.Derived)
        {
            return false;
        }
        if (a == BooleanOrigin.Parameter || b == BooleanOrigin.Parameter)
        {
            // Recorded in r-oledb-odbc (Y = pY), r-q75 (Active = pFlag), and BooleanComparisonSqlTests (pY = True):
            // equality/inequality of a Bit parameter against a stored YESNO field or Boolean literal.
            if (op is not (ScalarOperation.Equal or ScalarOperation.NotEqual))
            {
                return false;
            }
            BooleanOrigin other = a == BooleanOrigin.Parameter ? b : a;
            return other is BooleanOrigin.StoredField or BooleanOrigin.Literal;
        }
        return true;
    }

    private static BooleanOrigin ClassifyBoolean(VarType tag, OperandContract contract)
    {
        if (contract.Origin == OperandOrigin.Literal && contract.Declared == VarType.Bool)
        {
            return tag is VarType.Bool or VarType.I2 ? BooleanOrigin.Literal : BooleanOrigin.InvalidRuntimeTag;
        }
        if (tag != VarType.Bool && contract.Declared != VarType.Bool)
        {
            return BooleanOrigin.None;
        }
        return contract.Origin switch
        {
            OperandOrigin.Field => tag == VarType.Bool ? BooleanOrigin.StoredField : BooleanOrigin.InvalidRuntimeTag,
            OperandOrigin.Parameter => tag is VarType.Bool or VarType.I2 ? BooleanOrigin.Parameter : BooleanOrigin.InvalidRuntimeTag,
            OperandOrigin.Derived => tag is VarType.Bool or VarType.I2 ? BooleanOrigin.Derived : BooleanOrigin.InvalidRuntimeTag,
            OperandOrigin.Expression or OperandOrigin.FunctionResult => tag is VarType.Bool or VarType.I2
                ? BooleanOrigin.Computed
                : BooleanOrigin.InvalidRuntimeTag,
            _ => BooleanOrigin.None,
        };
    }

    private static ScalarOutcome CompareMixedBoolean(
        in ScalarDescriptor d,
        NativeVariant* a,
        NativeVariant* b,
        VarType ta,
        VarType tb,
        BooleanOrigin originA,
        BooleanOrigin originB,
        ExpressionContext c)
    {
        bool boolLeft = originA != BooleanOrigin.None;
        BooleanOrigin origin = boolLeft ? originA : originB;
        NativeVariant* boolOp = boolLeft ? a : b;
        NativeVariant* otherOp = boolLeft ? b : a;
        VarType otherTag = boolLeft ? tb : ta;
        bool boolVal = *(short*)&boolOp->Int64 != 0;

        switch (origin)
        {
            case BooleanOrigin.StoredField:
                // r-q43-schema-lval-index/bool-cmp-origin-accdb: stored YESNO fails 3464 against text (all 6 ops) and
                // compares numerically -1/0 against numbers.
                // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 159-160 bc_dt,
                // 187-188 bc_w4): stored YESNO also compares numerically -1/0 against DateTime across all 6 operators.
                if (otherTag == VarType.Bstr)
                {
                    return Fail(d, AceError.TypeMismatch);
                }
                return CompareNumeric(d, a, b, c);

            case BooleanOrigin.Literal:
                if (d.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual)
                {
                    // r-q43-schema-lval-index/bool-cmp-eq-ne-accdb, r-q43-schema-lval-index/bool-cmp-eq-ne-mdb,
                    // r-q43-schema-lval-index/bool-cmp-text-disc-accdb call 125, r-expr-1b/cmp-cross-types:
                    // True/False literal with = / <> coerces non-Null operand by SQL predicate truthiness
                    // (0, #12/30/1899#, '0' -> False; all other numbers, dates, and strings including '',
                    // 'False', 'x', ' ' -> True), symmetric in operand order.
                    if (PredicateTruth(d, otherOp, otherTag, c, out bool otherTruth) is { } openTruth)
                    {
                        return openTruth;
                    }
                    return Boolean(d.Operation == ScalarOperation.Equal ? boolVal == otherTruth : boolVal != otherTruth);
                }
                // r-q43-schema-lval-index/bool-cmp-order-accdb, r-q43-schema-lval-index/bool-cmp-order-mdb,
                // r-q43-schema-lval-index/bool-cmp-text-disc-accdb calls 53-82, 129, 133:
                // True/False literal with <, <=, >, >= compares numerically (-1/0) against number/date; against text,
                // True fails 3464 in both orders while False compares as "0" in Database (General) collation.
                if (otherTag == VarType.Bstr)
                {
                    return boolVal
                        ? Fail(d, AceError.TypeMismatch)
                        : CompareStringifiedBoolean(d, "0", otherOp, boolLeft, c);
                }
                return CompareNumeric(d, a, b, c);

            case BooleanOrigin.Computed:
                // r-q43-schema-lval-index/bool-cmp-origin-accdb, bool-cmp-text-disc-accdb, r-q42-field-rule-and/edge-forms-*:
                // computed VT_I2 Boolean ((1=1), (S <> 'a'), CBool(...)) compares numerically -1/0 against numbers;
                // against text (all 6 ops) stringifies to "-1"/"0" in Database (General) collation; vs Date/Time is open.
                if (otherTag == VarType.Bstr)
                {
                    return CompareStringifiedBoolean(d, boolVal ? "-1" : "0", otherOp, boolLeft, c);
                }
                if (otherTag == VarType.Date)
                {
                    return Open(d, NotModelledCase.BooleanComparison);
                }
                return CompareNumeric(d, a, b, c);

            default:
                // Boolean parameter or derived/UNION Boolean column against non-Boolean has no retained record.
                return Open(d, NotModelledCase.BooleanComparison);
        }
    }

    private static ScalarOutcome CompareNumeric(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c)
    {
        int cmp = NumericOrder(d, a, b, c, out ScalarOutcome? failed);
        if (failed is { } f)
        {
            return f;
        }
        return Boolean(Holds(d.Operation, cmp - VarCmpEqual));
    }

    private static ScalarOutcome CompareStringifiedBoolean(
        in ScalarDescriptor d,
        ReadOnlySpan<char> boolText,
        NativeVariant* textOp,
        bool boolIsLeft,
        ExpressionContext c)
    {
        if (c.Compare != TextCompareMode.Database)
        {
            return Open(d, NotModelledCase.BooleanComparison);
        }
        if (c.DatabaseOrder is not { } order0)
        {
            return Open(d, NotModelledCase.DatabaseCollationMissing);
        }
        ReadOnlySpan<char> otherText = Bstrs.Chars(textOp->Pointer);
        bool compared = boolIsLeft
            ? order0.TryCompare(boolText, otherText, out int rawOrder)
            : order0.TryCompare(otherText, boolText, out rawOrder);
        if (!compared)
        {
            return Open(d, NotModelledCase.SortOrder);
        }
        int order = Math.Sign(rawOrder);
        return Boolean(Holds(d.Operation, order));
    }

    private static ScalarOutcome? PredicateTruth(in ScalarDescriptor d, NativeVariant* v, VarType tag, ExpressionContext c, out bool truth)
    {
        if (tag == VarType.Bstr)
        {
            ReadOnlySpan<char> s = Bstrs.Chars(v->Pointer);
            if (s.SequenceEqual("0"))
            {
                truth = false;
                return null;
            }
            NativeVariant num = default;
            int hr = OleAut.VariantChangeTypeEx(&num, v, c.Lcid, 0, (ushort)VarType.R8);
            if (hr >= 0 && num.Double == 0.0)
            {
                // Unrecorded zero-like spellings other than '0' (e.g. '0.0', '00', ' 0 ', '-0').
                truth = false;
                return Open(d, NotModelledCase.BooleanComparison);
            }
            truth = true;
            return null;
        }
        if (tag == VarType.Date)
        {
            truth = v->Double != 0.0;
            return null;
        }
        truth = !IsZero(v);
        return null;
    }

    private static bool Holds(ScalarOperation op, int order) => op switch
    {
        ScalarOperation.Equal => order == 0,
        ScalarOperation.NotEqual => order != 0,
        ScalarOperation.Less => order < 0,
        ScalarOperation.LessOrEqual => order <= 0,
        ScalarOperation.Greater => order > 0,
        _ => order >= 0,
    };

    private static ScalarOutcome? TextOrder(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c, out int order)
    {
        order = 0;
        ReadOnlySpan<char> left = Bstrs.Chars(a->Pointer), right = Bstrs.Chars(b->Pointer);
        switch (c.Compare)
        {
            case TextCompareMode.Binary:
                order = Math.Sign(left.SequenceCompareTo(right));
                return null;
            case TextCompareMode.Database when c.DatabaseOrder is { } order0:
                if (!order0.TryCompare(left, right, out int rawDbOrder))
                {
                    return Open(d, NotModelledCase.SortOrder);
                }
                order = Math.Sign(rawDbOrder);
                return null;
            case TextCompareMode.Database:
                return Open(d, NotModelledCase.DatabaseCollationMissing);
            case TextCompareMode.Text when c.TextOrder is { } textOrder:
                if (!textOrder.TryCompare(left, right, out int rawTextOrder))
                {
                    return Open(d, NotModelledCase.SortOrder);
                }
                order = Math.Sign(rawTextOrder);
                return null;
            default:
                return Open(d, NotModelledCase.TextCompareMode);
        }
    }

    private static bool TryReadIntegral64(NativeVariant* v, out long value)
    {
        switch (Tag(v))
        {
            case VarType.UI1:
                value = (byte)v->Int64;
                return true;
            case VarType.I2 or VarType.Bool:
                value = (short)v->Int64;
                return true;
            case VarType.I4:
                value = (int)v->Int64;
                return true;
            case VarType.I8:
                value = v->Int64;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    /// <summary>VarCmp's answer (VARCMP_LT/EQ/GT) for two numbers, with ACE's Single/Double-against-Decimal rule.</summary>
    private static int NumericOrder(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c, out ScalarOutcome? failed)
    {
        failed = null;
        VarType ta = Tag(a), tb = Tag(b);
        if (ta == VarType.I8 || tb == VarType.I8
            || (ta == VarType.Bool && tb == VarType.UI1)
            || (ta == VarType.UI1 && tb == VarType.Bool))
        {
            // evidence/r-q47-bigint-expr-edges/bi-select-compare-accdb: exact 64-bit comparison for BigInt against
            // integral values and Decimal literals (e.g., B > 9223372036854775806 distinguishes Int64.MaxValue).
            // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 131-132 bc_b):
            // ACE compares YESNO (-1/0) numerically against Byte (0..255) as signed integers (-1 < 0), whereas
            // oleaut32 VarCmp(VT_BOOL -1, VT_UI1 0) disagrees on signedness.
            if (TryReadIntegral64(a, out long ax) && TryReadIntegral64(b, out long by))
            {
                int ord = ax.CompareTo(by);
                return ord < 0 ? 0 : ord > 0 ? 2 : 1;
            }
            if (ta == VarType.I8 && tb == VarType.Decimal)
            {
                if (!OwnedVariant.TryReadDecimal(*b, out DecimalValue decB, out _))
                {
                    failed = Failure(d, OleAut.E_INVALIDARG);
                    return 0;
                }
                int ord = ((decimal)a->Int64).CompareTo(decB.ToDecimal());
                return ord < 0 ? 0 : ord > 0 ? 2 : 1;
            }
            if (tb == VarType.I8 && ta == VarType.Decimal)
            {
                if (!OwnedVariant.TryReadDecimal(*a, out DecimalValue decA, out _))
                {
                    failed = Failure(d, OleAut.E_INVALIDARG);
                    return 0;
                }
                int ord = decA.ToDecimal().CompareTo((decimal)b->Int64);
                return ord < 0 ? 0 : ord > 0 ? 2 : 1;
            }
        }
        bool decimalAgainstFloating = (ta == VarType.Decimal && tb is VarType.R4 or VarType.R8) || (tb == VarType.Decimal && ta is VarType.R4 or VarType.R8);
        if (!decimalAgainstFloating)
        {
            int cmp = OleAut.VarCmp(a, b, c.Lcid, 0);
            if (cmp < 0 || cmp == VarCmpNull)
            {
                failed = cmp < 0 ? Failure(d, cmp) : Null();
            }
            return cmp;
        }
        // evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb (753b8196ea.a1 calls 57..70)
        // and evidence/r-expr-1b/num-sqr-exp-log-trig (d02a976b9a.a1 call 195):
        // ACE converts Single/Double to Decimal via VarDecFromR4 / VarDecFromR8 (7 / 15 significant digits; |x| < 0.5E-28
        // flushes to 0) and compares as Decimal; on Decimal overflow (DISP_E_OVERFLOW), ACE falls back to VarR8FromDec
        // and compares as Double. Non-finite floats (NaN, +/-Infinity) against Decimal are unprobed and stay refused by name.
        if (IsNonFiniteFloating(a, ta) || IsNonFiniteFloating(b, tb))
        {
            failed = Open(d, NotModelledCase.FloatingAgainstDecimalCompare);
            return 0;
        }
        int floatDecCmp = CompareAs(a, b, VarType.Decimal, c);
        if (floatDecCmp == OleAut.DISP_E_OVERFLOW)
        {
            floatDecCmp = CompareAs(a, b, VarType.R8, c);
        }
        if (floatDecCmp < 0 || floatDecCmp == VarCmpNull)
        {
            failed = floatDecCmp < 0 ? Failure(d, floatDecCmp) : Null();
        }
        return floatDecCmp;
    }

    private static bool IsNonFiniteFloating(NativeVariant* v, VarType tag) => tag switch
    {
        VarType.R4 => !float.IsFinite(*(float*)&v->Int64),
        VarType.R8 => !double.IsFinite(v->Double),
        _ => false,
    };

    /// <summary>VarCmp after converting both operands to <paramref name="type"/>; a negative HRESULT when a conversion fails.</summary>
    private static int CompareAs(NativeVariant* a, NativeVariant* b, VarType type, ExpressionContext c)
    {
        NativeVariant ca = default, cb = default;
        int hr = OleAut.VariantChangeTypeEx(&ca, a, c.Lcid, 0, (ushort)type);
        if (hr < 0)
        {
            return hr;
        }
        hr = OleAut.VariantChangeTypeEx(&cb, b, c.Lcid, 0, (ushort)type);
        return hr < 0 ? hr : OleAut.VarCmp(&ca, &cb, c.Lcid, 0);
    }

    // ---- Logical --------------------------------------------------------------------------------------------------------

    /// <summary>Three-valued truth: False, True or Null.</summary>
    private enum Truth : byte
    {
        False,
        True,
        Null,
    }

    /// <summary>
    /// Not And Or Xor Eqv Imp (qualified.md "logical and bitwise operators"; d-logical-bitwise): logical on every operand,
    /// not bitwise as VarAnd and VarOr are (<c>6 And 3</c> is -1, <c>Not 6</c> is 0), with the Kleene tables over Null and a
    /// VT_I2 -1/0 result.
    /// </summary>
    private static ScalarOutcome Logical(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c)
    {
        if (TruthOf(d, a, c, out Truth x) is { } refusedLeft)
        {
            return refusedLeft;
        }
        if (d.Operation == ScalarOperation.Not)
        {
            return x == Truth.Null ? Null() : Boolean(x == Truth.False);
        }
        if (TruthOf(d, b, c, out Truth y) is { } refusedRight)
        {
            return refusedRight;
        }
        Truth result = d.Operation switch
        {
            ScalarOperation.And => x == Truth.False || y == Truth.False ? Truth.False : x == Truth.Null || y == Truth.Null ? Truth.Null : Truth.True,
            ScalarOperation.Or => x == Truth.True || y == Truth.True ? Truth.True : x == Truth.Null || y == Truth.Null ? Truth.Null : Truth.False,
            ScalarOperation.Xor => x == Truth.Null || y == Truth.Null ? Truth.Null : x != y ? Truth.True : Truth.False,
            ScalarOperation.Eqv => x == Truth.Null || y == Truth.Null ? Truth.Null : x == y ? Truth.True : Truth.False,
            _ => x == Truth.False || y == Truth.True ? Truth.True : x == Truth.Null || y == Truth.Null ? Truth.Null : Truth.False,
        };
        return result == Truth.Null ? Null() : Boolean(result == Truth.True);
    }

    /// <summary>
    /// A logical operand's truth: a number is true when non-zero (<c>2.5 And 3</c>, <c>CByte(6) And CLng(3)</c>); text that
    /// is not a number is true (<c>'x' And True</c>) and numeric text by its value (<c>'6' And 3</c>).
    /// </summary>
    private static ScalarOutcome? TruthOf(in ScalarDescriptor d, NativeVariant* v, ExpressionContext c, out Truth truth)
    {
        truth = Truth.Null;
        VarType t = Tag(v);
        switch (t)
        {
            case VarType.Null:
                return null;
            case VarType.Bstr:
                {
                    NativeVariant n = default;
                    int hr = OleAut.VariantChangeTypeEx(&n, v, c.Lcid, 0, (ushort)VarType.R8);
                    if (hr == OleAut.DISP_E_TYPEMISMATCH && Bstrs.Chars(v->Pointer).Length > 0)
                    {
                        truth = Truth.True;
                        return null;
                    }
                    if (hr >= 0 && n.Double != 0)
                    {
                        truth = Truth.True;
                        return null;
                    }
                    // '' and text equal to zero are not recorded as logical operands (the WHERE consumer admits '' and
                    // rejects '0', but acceptance is a separate policy, II-10 §9).
                    return Open(d, NotModelledCase.TextTruthValue);
                }
            case VarType.Date:
                return Open(d, NotModelledCase.DateTruthValue);
        }
        if (Admit(d, v) is { } refused)
        {
            return refused;
        }
        truth = IsZero(v) ? Truth.False : Truth.True;
        return null;
    }

    private static bool IsZero(NativeVariant* v) => Tag(v) switch
    {
        VarType.UI1 => *(byte*)&v->Int64 == 0,
        VarType.I2 or VarType.Bool => *(short*)&v->Int64 == 0,
        VarType.I4 => *(int*)&v->Int64 == 0,
        VarType.R4 => *(float*)&v->Int64 == 0,
        VarType.R8 => v->Double == 0,
        VarType.Currency or VarType.I8 => v->Int64 == 0,
        _ => DecimalIsZero(v),
    };

    /// <summary>A DECIMAL whose 96-bit magnitude is zero (any scale, either sign).</summary>
    private static bool DecimalIsZero(NativeVariant* v)
    {
        byte* p = (byte*)v;
        DecimalLayout layout = TargetDeclarations.WindowsX64.Decimal;
        return *(uint*)(p + layout.High32Offset) == 0 && *(ulong*)(p + layout.Low64Offset) == 0;
    }

    // ---- Conversions ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// CInt CLng CSng CDbl CCur CDate through VariantChangeTypeEx under the context's locale (qualified.md "rounding in
    /// integer conversion" and "text to number conversion grammar"): halves round to even, out of range fails 6, text
    /// that is not a number fails 3464, Null fails 94.
    /// </summary>
    private static ScalarOutcome Convert(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c, VarType target)
    {
        if (Tag(a) == VarType.Null)
        {
            return Fail(d, AceError.InvalidUseOfNull);
        }
        if (Admit(d, a) is { } refused)
        {
            return refused;
        }
        NativeVariant r = default;
        int hr = OleAut.VariantChangeTypeEx(&r, a, c.Lcid, 0, (ushort)target);
        return hr < 0 ? Failure(d, hr) : ScalarOutcome.Of(r);
    }

    /// <summary>
    /// 2-arg SQL <c>CDec(arg1, arg2)</c> without a VBA host (<c>r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg</c>
    /// <c>1482e5369b.a1</c> calls 88..99; <c>r-fix-expr-sql/cdec-argument-forms</c> <c>952cd70a13.a1</c> call 29):
    /// validates <paramref name="a"/> as numeric (<c>Null</c> -&gt; 94 <c>Invalid use of Null</c>, non-numeric -&gt; 3464
    /// <c>Data type mismatch</c>), ignores the second argument of any type, and returns <c>VT_I4 0</c>.
    /// </summary>
    private static ScalarOutcome TwoArgCDec(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        ScalarOutcome check = Convert(d, a, c, VarType.Decimal);
        if (check.Succeeded)
        {
            return Long(0);
        }
        if (check.Failure.Kind == ScalarFailureKind.Failed && check.Failure.Number == AceError.Overflow)
        {
            return Open(d, NotModelledCase.UnmappedAutomationFailure);
        }
        return check;
    }

    /// <summary>CByte: Byte's range and rounding (<c>CByte(255.5)</c> and <c>CByte(-0.6)</c> fail 6), as an Integer value (CVar(CByte(1)) is Integer).</summary>
    private static ScalarOutcome ToByte(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        ScalarOutcome b = Convert(d, a, c, VarType.UI1);
        if (!b.Succeeded)
        {
            return b;
        }
        NativeVariant v = b.Value;
        return Integer(*(byte*)&v.Int64);
    }

    /// <summary>CBool: VARIANT_BOOL's rules ('false', 'TRUE', '0', '-1'; 'x' and '' fail 3464), as VT_I2 -1/0 (conv-cbool-cvar).</summary>
    private static ScalarOutcome ToBoolean(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        ScalarOutcome b = Convert(d, a, c, VarType.Bool);
        return b.Succeeded ? Boolean(b.Value.Int64 != 0) : b;
    }

    /// <summary>
    /// CDate (conv-cdate-forms): VarDateFromStr's grammar under the context's locale, and a numeric text as that number of
    /// days, which VarDateFromStr refuses (<c>CDate('45000')</c> is 45000, <c>CDate('0')</c> is 0). A text both readings
    /// accept with different answers is not recorded.
    /// </summary>
    private static ScalarOutcome ToDate(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        ScalarOutcome date = Convert(d, a, c, VarType.Date);
        if (Tag(a) != VarType.Bstr)
        {
            // A number beyond the date range fails 3464, where VariantChangeType overflows (CDate(-657435), CDate(2958466):
            // r-expr-1/c-date-text-and-literals, r-wire/expr-conversion-tags).
            return !date.Succeeded && date.Failure.Number == AceError.Overflow ? Fail(d, AceError.TypeMismatch) : date;
        }
        NativeVariant number = default;
        if (OleAut.VariantChangeTypeEx(&number, a, c.Lcid, 0, (ushort)VarType.R8) < 0)
        {
            return date;
        }
        NativeVariant asDate = default;
        if (OleAut.VariantChangeTypeEx(&asDate, &number, c.Lcid, 0, (ushort)VarType.Date) < 0)
        {
            return date;
        }
        if (!date.Succeeded)
        {
            return date.Failure.Number == AceError.TypeMismatch ? ScalarOutcome.Of(asDate) : date;
        }
        return date.Value.Int64 == asDate.Int64 ? date : Open(d, NotModelledCase.DateOrNumberText);
    }

    /// <summary>CStr (conv-cstr-forms, r-q47-bigint-expr-edges/bi-select-conversions-dao-ado-accdb): oleaut32's text form under the context's locale ("2024/03/05" in en-ZA); Null fails 94 (Invalid use of Null).</summary>
    private static ScalarOutcome ToText(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        VarType t = Tag(a);
        if (t == VarType.Null)
        {
            return Fail(d, AceError.InvalidUseOfNull);
        }
        if (t == VarType.Bool)
        {
            return Open(d, NotModelledCase.BooleanToText);
        }
        return Convert(d, a, c, VarType.Bstr);
    }

    /// <summary>CVar: the value itself (conv-cbool-cvar: VarType(CVar(1)) is Long, CVar(Null) is Null).</summary>
    private static ScalarOutcome Identity(in ScalarDescriptor d, NativeVariant* a)
    {
        if (Tag(a) != VarType.Null && Admit(d, a) is { } refused)
        {
            return refused;
        }
        NativeVariant r = default;
        int hr = OleAut.VariantCopy(&r, a);
        return hr < 0 ? Failure(d, hr) : ScalarOutcome.Of(r);
    }

    // ---- Functions ------------------------------------------------------------------------------------------------------

    /// <summary>Int, Fix, Abs through VarInt, VarFix, VarAbs (num-abs-sgn-int-fix): the operand's type is kept, text gives Double, Null gives Null.</summary>
    private static ScalarOutcome Numeric(in ScalarDescriptor d, NativeVariant* a)
    {
        if (Tag(a) != VarType.Null && Admit(d, a) is { } refused)
        {
            return refused;
        }
        NativeVariant r = default;
        int hr = d.Operation switch
        {
            ScalarOperation.Int => OleAut.VarInt(a, &r),
            ScalarOperation.Fix => OleAut.VarFix(a, &r),
            _ => OleAut.VarAbs(a, &r),
        };
        return hr < 0 ? Failure(d, hr) : ScalarOutcome.Of(r);
    }

    /// <summary>Sgn (num-abs-sgn-int-fix; r-expr-1/inv-number-conversion-financial #21): Null gives Null; an Integer -1, 0 or 1 for any number, numeric text or date; -0 gives 0.</summary>
    private static ScalarOutcome Sign(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        if (Tag(a) == VarType.Null)
        {
            return Null();
        }
        ScalarOutcome n = Convert(d, a, c, VarType.R8);
        if (!n.Succeeded)
        {
            return n;
        }
        if (double.IsNaN(n.Value.Double))
        {
            return Open(d, NotModelledCase.FloatingPointNaN);
        }
        return Integer((short)Math.Sign(n.Value.Double));
    }

    /// <summary>
    /// Round (conv-round-function-digits): digits convert as a Long (half to even, 2147483648 fails 6), Null digits fail
    /// 3464, negative digits fail 5; then VarRound keeps the operand's type and rounds half to even.
    /// </summary>
    private static ScalarOutcome Round(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b, ExpressionContext c)
    {
        int digits = 0;
        if (d.Arity == 2)
        {
            if (Tag(b) == VarType.Null)
            {
                return Fail(d, AceError.TypeMismatch);
            }
            if (Admit(d, b) is { } refusedDigits)
            {
                return refusedDigits;
            }
            NativeVariant n = default;
            int hrDigits = OleAut.VariantChangeTypeEx(&n, b, c.Lcid, 0, (ushort)VarType.I4);
            if (hrDigits < 0)
            {
                return Failure(d, hrDigits);
            }
            digits = *(int*)&n.Int64;
            if (digits < 0)
            {
                return Fail(d, AceError.InvalidProcedureCall);
            }
        }
        if (Tag(a) == VarType.Null)
        {
            return Null();
        }
        if (Admit(d, a) is { } refused)
        {
            return refused;
        }
        NativeVariant r = default;
        int hr = OleAut.VarRound(a, digits, &r);
        return hr < 0 ? Failure(d, hr) : ScalarOutcome.Of(r);
    }

    /// <summary>Nz (r-access-host eval-context: <c>Nz(Null, 5)</c> is Long 5): the replacement for Null, else the value. Not available in standalone ACE (3085).</summary>
    private static ScalarOutcome Nz(in ScalarDescriptor d, NativeVariant* a, NativeVariant* b)
    {
        if (Tag(a) == VarType.Null)
        {
            return d.Arity == 2 ? Identity(d, b) : Open(d, NotModelledCase.NzOmittedReplacement);
        }
        return Identity(d, a);
    }

    /// <summary>Len (str-len-lenb-forms): UTF-16 units of the text, or of a number's or date's text form; Null gives Null; a Long.</summary>
    private static ScalarOutcome Length(in ScalarDescriptor d, NativeVariant* a, ExpressionContext c)
    {
        VarType t = Tag(a);
        if (t == VarType.Null)
        {
            return Null();
        }
        if (t == VarType.Bstr)
        {
            return Long(Bstrs.Chars(a->Pointer).Length);
        }
        NativeVariant text = default;
        if (TextOf(d, a, c, &text) is { } refused)
        {
            return refused;
        }
        int units = Bstrs.Chars(text.Pointer).Length;
        OleAut.VariantClear(&text);
        return Long(units);
    }

    // ---- Shared ---------------------------------------------------------------------------------------------------------

    private static VarType Tag(NativeVariant* v) => (VarType)v->Vt;

    /// <summary>Byte, Integer, Long and Boolean: the family whose overflow oleaut32 widens.</summary>
    private static bool IsIntegral(VarType t) => t is VarType.UI1 or VarType.I2 or VarType.I4 or VarType.Bool;

    /// <summary>
    /// The operand tags ACE's expressions produce: Null, text and the numeric family. VT_EMPTY and the rest (Error,
    /// objects, arrays, by-reference) are named not-modelled cases; null when admitted.
    /// </summary>
    private static ScalarOutcome? Admit(in ScalarDescriptor d, NativeVariant* v) => Tag(v) switch
    {
        VarType.Null or VarType.Bstr or VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8 or VarType.R4 or VarType.R8
            or VarType.Currency or VarType.Decimal or VarType.Date or VarType.Bool => null,
        VarType.Empty => Open(d, NotModelledCase.EmptyOperand),
        _ => Open(d, NotModelledCase.UnsupportedOperandType),
    };

    /// <summary>ACE's number for an oleaut32 failure (R-EXPR-1: mismatch 3464, overflow 6, division by zero 11).</summary>
    private static ScalarOutcome Failure(in ScalarDescriptor d, int hr) => hr switch
    {
        OleAut.DISP_E_TYPEMISMATCH => Fail(d, AceError.TypeMismatch),
        OleAut.DISP_E_OVERFLOW => Fail(d, AceError.Overflow),
        OleAut.DISP_E_DIVBYZERO => Fail(d, AceError.DivisionByZero),
        _ => Open(d, NotModelledCase.UnmappedAutomationFailure),
    };

    private static ScalarOutcome Fail(in ScalarDescriptor d, int number) => ScalarOutcome.Fail(ScalarFailure.Ace(number, d.Site, d.Operation));

    private static ScalarOutcome Open(in ScalarDescriptor d, NotModelledCase @case) => ScalarOutcome.Fail(ScalarFailure.Open(@case, d.Site, d.Operation));

    private static ScalarOutcome Null() => ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });

    /// <summary>ACE's truth value: VT_I2 -1 or 0, never VT_BOOL (meta-conversion-field-types: True, CBool(1), comparisons).</summary>
    private static ScalarOutcome Boolean(bool value) => Integer(value ? True : False);

    private static ScalarOutcome Integer(short value)
    {
        var r = new NativeVariant { Vt = (ushort)VarType.I2 };
        *(short*)&r.Int64 = value;
        return ScalarOutcome.Of(r);
    }

    private static ScalarOutcome Long(int value)
    {
        var r = new NativeVariant { Vt = (ushort)VarType.I4 };
        *(int*)&r.Int64 = value;
        return ScalarOutcome.Of(r);
    }

    private static ScalarOutcome Bstr(nint bstr) => ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr });
}

/// <summary>Origin helpers.</summary>
internal static class OperandOrigins
{
    /// <summary>A literal or an operator's result: not a stored, bound or function-typed source.</summary>
    public static bool IsComputed(this OperandOrigin origin) => origin is OperandOrigin.Literal or OperandOrigin.Expression or OperandOrigin.FunctionResult;
}
