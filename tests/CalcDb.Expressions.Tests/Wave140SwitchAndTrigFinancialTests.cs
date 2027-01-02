using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 140 Track 2 expression tests covering <c>BUG-SMP-067</c>
/// (<c>evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb</c>, <c>380a351e88.a1</c>):
/// <list type="bullet">
/// <item><c>Switch</c> even arity 2..12 (1..6 pairs) in Query, keeping 14..38 and non-Query &gt;6 refused as
/// <c>NotModelled.SwitchArityLimit</c>, odd arity as 3075, and 40 args as 3075 Expression too complex.</item>
/// <item><c>Sin(x)</c>, <c>Cos(x)</c>, and <c>Tan(x)</c> in Query use the bit-exact MIT AMD <c>win-libm</c>
/// <see cref="TrigKernel"/> (<c>evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb</c>
/// <c>3a5e4a1b37.a1</c>, <c>evidence/r-expr-1b/num-sqr-exp-log-trig</c> <c>d02a976b9a.a1</c>,
/// <c>evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb</c> <c>380a351e88.a1</c>), match ACE 16
/// bit-for-bit including <c>Tan(1) = 0x3FF8EB245CBEE3A7</c>, enforce the exact 1-ULP range cutoff
/// <c>|x| &gt;= 9.223372E18</c> (<c>0x43DFFFFFFDDAD230</c>) -&gt; error 5, raise 3464 on <c>Null</c>/'bad', and
/// keep unprobed non-Query/CalculatedColumn contexts refused as <c>NotModelled.Function</c>.</item>
/// <item><c>FV</c>, <c>PV</c>, and <c>SLN</c> exact <c>VT_R8</c> values, <c>Null</c> -&gt; 3464,
/// and <c>SLN(..., 0)</c> -&gt; 5 (<c>Invalid procedure call</c>).</item>
/// </list>
/// </summary>
[Collection(AllocationBudgets.Name)]
public sealed class Wave140SwitchAndTrigFinancialTests
{
    private static TextCollation HostTextOrder(uint lcid) =>
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid);

    private static ExpressionContext MakeContext(ExpressionUse use) => new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        use,
        HostTextOrder(1033));

    private static readonly ExpressionContext QueryContext = MakeContext(ExpressionUse.Query);
    private static readonly ExpressionContext FindContext = MakeContext(ExpressionUse.Find);
    private static readonly ExpressionContext ValidationContext = MakeContext(ExpressionUse.ValidationRule);
    private static readonly ExpressionContext DefaultContext = MakeContext(ExpressionUse.DefaultValue);
    private static readonly EmptySchema Schema = new();

    [Fact]
    public void Switch_query_admits_even_arity_2_to_12_and_refuses_boundaries()
    {
        // evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb (380a351e88.a1 calls 17..28):
        // 4, 5, and 6 pairs (8, 10, 12 arguments) succeed in Query and return Null when no condition matches.
        AssertText("Switch(1500 >= 1000, 'Gold', 1500 >= 100, 'Silver', 1500 > 0, 'Bronze', True, 'Zero')", "Gold");
        AssertText("Switch(250 >= 1000, 'Gold', 250 >= 100, 'Silver', 250 > 0, 'Bronze', True, 'Zero')", "Silver");
        AssertText("Switch(25 >= 1000, 'Gold', 25 >= 100, 'Silver', 25 > 0, 'Bronze', True, 'Zero')", "Bronze");
        AssertText("Switch(0 >= 1000, 'Gold', 0 >= 100, 'Silver', 0 > 0, 'Bronze', True, 'Zero')", "Zero");
        AssertText("Switch(Null >= 1000, 'Gold', Null >= 100, 'Silver', Null > 0, 'Bronze', True, 'Zero')", "Zero");
        AssertNull("Switch(0 >= 1000, 'Gold', 0 >= 100, 'Silver', 0 > 0, 'Bronze', 0 < 0, 'Neg')");
        AssertNull("Switch(Null >= 1000, 'Gold', Null >= 100, 'Silver', Null > 0, 'Bronze', Null < 0, 'Neg')");

        // 10 args (5 pairs) and 12 args (6 pairs):
        AssertText("Switch(False, 'P1', False, 'P2', False, 'P3', False, 'P4', True, 'P5')", "P5");
        AssertNull("Switch(False, 'P1', False, 'P2', False, 'P3', False, 'P4', False, 'P5')");
        AssertText("Switch(False, 'S1', False, 'S2', False, 'S3', False, 'S4', False, 'S5', True, 'S6')", "S6");
        AssertNull("Switch(False, 'S1', False, 'S2', False, 'S3', False, 'S4', False, 'S5', False, 'S6')");

        // Eager evaluation still surfaces errors in later unselected arms for 8..12 args.
        AssertEvalAce("Switch(True, 'ok', False, 'b', False, 'c', False, 1 / 0)", 11);

        // Odd arity keeps 3075 Wrong number of arguments; 0 args keeps 5 at eval.
        AssertBindAce("Switch(False, 1, False, 2, False, 3, True)", 3075);
        AssertBindAce("Switch(False, 1, False, 2, False, 3, False, 4, False, 5, False, 6, True)", 3075);
        AssertEvalAce("Switch()", 5);

        // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 calls 90..105):
        // Switch in Query admits up to 14 pairs (28 args) and fails 3075 Expression too complex at >= 15 pairs (30+ args).
        string switch28 = "Switch(" + string.Join(", ", Enumerable.Range(1, 13).Select(i => $"False, 'S{i}'")) + ", True, 'S14')";
        string switch30 = "Switch(" + string.Join(", ", Enumerable.Range(1, 15).Select(i => $"False, {i}")) + ")";
        string switch40 = "Switch(" + string.Join(", ", Enumerable.Range(1, 20).Select(i => $"False, {i}")) + ")";
        AssertText(switch28, "S14");
        AssertBindAce(switch30, 3075, QueryContext, ExpressionMessages.ExpressionTooComplex);
        AssertBindAce(switch40, 3075, QueryContext, ExpressionMessages.ExpressionTooComplex);

        // Negative boundary (Entry 101): non-Query contexts (Find/ValidationRule/DefaultValue) stay capped at 6 args
        // (NotModelled.SwitchArityLimit); CalculatedColumn fails ACE 3859 (evidence/r-q108-ready-gate/
        // expr-functions-contexts-and-complex-edges-accdb-mdb 1e75b79cd3.a1 call 355).
        string switch8 = "Switch(False, 1, False, 2, False, 3, True, 4)";
        AssertBindOpen(switch8, "NotModelled.SwitchArityLimit", FindContext);
        AssertBindOpen(switch8, "NotModelled.SwitchArityLimit", ValidationContext);
        AssertBindOpen(switch8, "NotModelled.SwitchArityLimit", DefaultContext);
        using BoundExpression? calcSwitch = BoundExpression.CompileCalculated(switch8, Schema, ValidationContext, out ExpressionFailure? calcSwitchFail);
        Assert.Null(calcSwitch);
        Assert.NotNull(calcSwitchFail);
        Assert.False(calcSwitchFail!.IsNotModelled);
        Assert.Equal(3859, calcSwitchFail.Number);
        using BoundExpression? calcSwitchQueryCtx = BoundExpression.CompileCalculated(switch8, Schema, QueryContext, out ExpressionFailure? calcSwitchQueryFail);
        Assert.Null(calcSwitchQueryCtx);
        Assert.NotNull(calcSwitchQueryFail);
        Assert.False(calcSwitchQueryFail!.IsNotModelled);
        Assert.Equal(3859, calcSwitchQueryFail.Number);
    }

    [Fact]
    public void Sin_Cos_Tan_query_bit_exact_range_cutoff_and_negative_boundaries()
    {
        // evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb (380a351e88.a1 calls 31..40),
        // evidence/r-expr-1b/num-sqr-exp-log-trig (d02a976b9a.a1 calls 87..159),
        // evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb (3a5e4a1b37.a1 calls 13..76).
        AssertDoubleRawBits("Sin(0)", 0x0000_0000_0000_0000UL);
        AssertDoubleRawBits("Cos(0)", 0x3FF0_0000_0000_0000UL);
        AssertDoubleRawBits("Tan(0)", 0x0000_0000_0000_0000UL);
        AssertDoubleRawBits("Sin(0.5)", 0x3FDE_AEE8_744B_05F0UL);
        AssertDoubleRawBits("Cos(0.5)", 0x3FEC_1528_065B_7D50UL);
        AssertDoubleRawBits("Tan(0.5)", 0x3FE1_7B4F_5BF3_474AUL);
        AssertDoubleBits("Round(Tan(0.5), 6)", 0.546302);
        AssertDoubleRawBits("Sin(0.7853981633974483)", 0x3FE6_A09E_667F_3BCCUL);
        AssertDoubleRawBits("Cos(0.7853981633974483)", 0x3FE6_A09E_667F_3BCDUL);
        AssertDoubleRawBits("Tan(0.7853981633974483)", 0x3FEF_FFFF_FFFF_FFFFUL);
        AssertDoubleRawBits("Sin(1)", 0x3FEA_ED54_8F09_0CEEUL);
        AssertDoubleRawBits("Cos(1)", 0x3FE1_4A28_0FB5_068BUL);
        AssertDoubleRawBits("Tan(1)", 0x3FF8_EB24_5CBE_E3A7UL);
        AssertDoubleRawBits("Sin(-1)", 0xBFEA_ED54_8F09_0CEEUL);
        AssertDoubleRawBits("Cos(-1)", 0x3FE1_4A28_0FB5_068BUL);
        AssertDoubleRawBits("Tan(-1)", 0xBFF8_EB24_5CBE_E3A7UL);
        AssertDoubleRawBits("Cos(True)", 0x3FE1_4A28_0FB5_068BUL);
        AssertDoubleRawBits("Sin('1')", 0x3FEA_ED54_8F09_0CEEUL);
        AssertDoubleRawBits("Sin(CCur(1))", 0x3FEA_ED54_8F09_0CEEUL);
        AssertDoubleRawBits("Sin(CSng(1))", 0x3FEA_ED54_8F09_0CEEUL);
        AssertDoubleRawBits("Sin(1.5707963267948966)", 0x3FF0_0000_0000_0000UL);
        AssertDoubleRawBits("Cos(1.5707963267948966)", 0x3C91_A626_3314_5C07UL);
        AssertDoubleRawBits("Tan(1.5707963267948966)", 0x434D_0296_7C31_CDB5UL);
        AssertDoubleRawBits("Sin(3.141592653589793)", 0x3CA1_A626_3314_5C07UL);
        AssertDoubleRawBits("Cos(3.141592653589793)", 0xBFF0_0000_0000_0000UL);
        AssertDoubleRawBits("Tan(3.141592653589793)", 0xBCA1_A626_3314_5C07UL);
        AssertDoubleRawBits("Sin(500000)", 0x3FC6_C32C_3D5D_59F3UL);
        AssertDoubleRawBits("Cos(500000)", 0xBFEF_7D6D_81D1_C85DUL);
        AssertDoubleRawBits("Tan(500000)", 0xBFC7_218E_7465_B38BUL);

        // Exact 1-ULP range boundary (r-q85 calls 43..72): +/-9.223371999999999E18 passes; +/-9.223372E18 fails 5.
        AssertDoubleRawBits("Sin(9.223371999999999E18)", 0xBFE4_E91C_5272_8338UL);
        AssertDoubleRawBits("Cos(9.223371999999999E18)", 0x3FE8_390D_D218_7AA7UL);
        AssertDoubleRawBits("Tan(9.223371999999999E18)", 0xBFEB_9FCF_A312_6521UL);
        AssertDoubleRawBits("Sin(-9.223371999999999E18)", 0x3FE4_E91C_5272_8338UL);
        AssertDoubleRawBits("Cos(-9.223371999999999E18)", 0x3FE8_390D_D218_7AA7UL);
        AssertDoubleRawBits("Tan(-9.223371999999999E18)", 0x3FEB_9FCF_A312_6521UL);

        foreach (string arg in new[]
        {
            "9.223372E18", "-9.223372E18", "9.2233720368547748E18",
            "9.2233720368547758E18", "-9.2233720368547758E18",
            "9.2233721E18", "1E19", "1E22", "1E300",
        })
        {
            AssertEvalAce($"Sin({arg})", 5);
            AssertEvalAce($"Cos({arg})", 5);
            AssertEvalAce($"Tan({arg})", 5);
        }

        // Literal -0.0 parses as VT_I4 0 -> +0.0, while true IEEE -0.0 preserves sign in Sin/Tan (r-q85 call 15).
        AssertDoubleRawBits("Sin(-0.0)", 0x0000_0000_0000_0000UL);
        AssertDoubleRawBits("Cos(-0.0)", 0x3FF0_0000_0000_0000UL);
        AssertDoubleRawBits("Tan(-0.0)", 0x0000_0000_0000_0000UL);
        var slotSchema = new SingleSlotSchema("X", VarType.R8, StaticType.Value);
        var negZeroRow = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.R8, Double = BitConverter.UInt64BitsToDouble(0x8000_0000_0000_0000UL) });
        AssertDoubleRawBitsWithRow("Sin(X)", slotSchema, negZeroRow, 0x8000_0000_0000_0000UL);
        AssertDoubleRawBitsWithRow("Cos(X)", slotSchema, negZeroRow, 0x3FF0_0000_0000_0000UL);
        AssertDoubleRawBitsWithRow("Tan(X)", slotSchema, negZeroRow, 0x8000_0000_0000_0000UL);

        // Null and non-numeric strings -> 3464 (r-q85 calls 73..76, r-q84 calls 37..40).
        foreach (string call in new[] { "Sin(Null)", "Cos(Null)", "Tan(Null)", "Sin('bad')", "Cos('bad')", "Tan('bad')" })
        {
            AssertEvalAce(call, 3464);
        }

        // Non-finite Double inputs have no retained ACE record -> NotModelled.TrigNonFiniteInput.
        foreach (double nonFinite in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var nfRow = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.R8, Double = nonFinite });
            foreach (string fn in new[] { "Sin", "Cos", "Tan" })
            {
                using BoundExpression expr = Bind($"{fn}(X)", QueryContext, slotSchema);
                Assert.False(expr.Evaluate(nfRow));
                Assert.Equal("NotModelled.TrigNonFiniteInput", expr.LastFailure?.NotModelled);
            }
        }

        // Wrong arity in Query -> ACE 3075.
        foreach (string badArity in new[] { "Sin()", "Cos()", "Tan()", "Sin(1, 2)", "Cos(1, 2)", "Tan(1, 2)" })
        {
            AssertBindAce(badArity, 3075);
        }

        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1):
        // Sin admits Query, Find, ValidationRule, DefaultValue, and CalculatedColumn;
        // Cos/Tan admit Query and Find, while ValidationRule, DefaultValue, and CalculatedColumn stay NotModelled.Function.
        foreach (ExpressionContext ctx in new[] { FindContext, ValidationContext, DefaultContext })
        {
            using BoundExpression? sinBound = BoundExpression.Compile("Sin(0.5)", Schema, ctx, out ExpressionFailure? sinFail);
            Assert.Null(sinFail);
            Assert.NotNull(sinBound);
        }
        using (BoundExpression? sinCalc = BoundExpression.CompileCalculated("Sin(0.5)", Schema, ValidationContext, out ExpressionFailure? sinCalcFail))
        {
            Assert.Null(sinCalcFail);
            Assert.NotNull(sinCalc);
        }
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (vr_cos, vr_tan, dv_cos, dv_tan, cc_cos, cc_tan):
        // Cos and Tan are admitted across Query, Find, ValidationRule, DefaultValue, and CalculatedColumn.
        foreach (string call in new[] { "Cos(0.5)", "Tan(0.5)" })
        {
            foreach (ExpressionContext ctx in new[] { FindContext, ValidationContext, DefaultContext })
            {
                using BoundExpression? b = BoundExpression.Compile(call, Schema, ctx, out ExpressionFailure? f);
                Assert.Null(f);
                Assert.NotNull(b);
            }
            using BoundExpression? calcVal = BoundExpression.CompileCalculated(call, Schema, ValidationContext, out ExpressionFailure? calcValFail);
            Assert.Null(calcValFail);
            Assert.NotNull(calcVal);
            using BoundExpression? calcQuery = BoundExpression.CompileCalculated(call, Schema, QueryContext, out ExpressionFailure? calcQueryFail);
            Assert.Null(calcQueryFail);
            Assert.NotNull(calcQuery);
        }
    }

    [Fact]
    public void Financial_FV_PV_SLN_match_r84_exact_bits_and_error_codes()
    {
        // evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb (380a351e88.a1 calls 44..77):
        AssertDoubleBits("FV(0.05 / 12, 12, -100)", 1227.8855491615914);
        AssertDoubleBits("Round(FV(0.05 / 12, 12, -100), 4)", 1227.8855);
        AssertDoubleBits("Round(FV(0.05 / 12, 12, -100, -500, 1), 4)", 1758.5827);
        AssertDoubleBits("Round(FV(0, 12, -100, -500, 0), 4)", 1700.0);
        AssertEvalAce("FV(Null, 12, -100)", 3464);

        AssertDoubleBits("PV(0.05 / 12, 12, -100)", 1168.1222004298158);
        AssertDoubleBits("Round(PV(0.05 / 12, 12, -100), 4)", 1168.1222);
        AssertDoubleBits("Round(PV(0.05 / 12, 12, -100, 500, 1), 4)", 697.3253);
        AssertDoubleBits("Round(PV(0, 12, -100, 500, 0), 4)", 700.0);
        AssertEvalAce("PV(Null, 12, -100)", 3464);

        AssertDoubleBits("SLN(1000, 100, 9)", 100.0);
        AssertDoubleBits("SLN(1000, 100, 4)", 225.0);
        AssertEvalAce("SLN(1000, 100, 0)", 5);
        AssertEvalAce("SLN(Null, 100, 9)", 3464);
    }

    private static BoundExpression Bind(string text, ExpressionContext? context = null, ExpressionSchema? schema = null)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        BoundExpression? expr = BoundExpression.Bind(syntax, schema ?? Schema, context ?? QueryContext, out ExpressionFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(expr);
        return expr!;
    }

    private static void AssertText(string text, string expected)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Bstr, expr.Value.Vt);
        Assert.Equal(expected, Bstrs.Chars(expr.Value.Pointer).ToString());
    }

    private static void AssertNull(string text)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Null, expr.Value.Vt);
    }

    private static void AssertDoubleBits(string text, double expected)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.R8, expr.Value.Vt);
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(expr.Value.Double));
    }

    private static void AssertDoubleRawBits(string text, ulong expectedBits)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.R8, expr.Value.Vt);
        Assert.Equal(expectedBits, BitConverter.DoubleToUInt64Bits(expr.Value.Double));
    }

    private static void AssertDoubleRawBitsWithRow(string text, ExpressionSchema schema, IExpressionRow row, ulong expectedBits)
    {
        using BoundExpression expr = Bind(text, QueryContext, schema);
        Assert.True(expr.Evaluate(row), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.R8, expr.Value.Vt);
        Assert.Equal(expectedBits, BitConverter.DoubleToUInt64Bits(expr.Value.Double));
    }

    private static void AssertEvalAce(string text, int expectedError)
    {
        using BoundExpression expr = Bind(text);
        Assert.False(expr.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.False(expr.LastFailure!.IsNotModelled);
        Assert.Equal(expectedError, expr.LastFailure.Number);
    }

    private static void AssertBindAce(string text, int expectedError, ExpressionContext? context = null, string? expectedMessage = null)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        using BoundExpression? expr = BoundExpression.Bind(syntax, Schema, context ?? QueryContext, out ExpressionFailure? failure);
        Assert.Null(expr);
        Assert.NotNull(failure);
        Assert.False(failure!.IsNotModelled);
        Assert.Equal(expectedError, failure.Number);
        if (expectedMessage is not null)
        {
            Assert.Equal(expectedMessage, failure.Message);
        }
    }

    private static void AssertBindOpen(string text, string expectedOpen, ExpressionContext context)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        using BoundExpression? expr = BoundExpression.Bind(syntax, Schema, context, out ExpressionFailure? failure);
        Assert.Null(expr);
        Assert.NotNull(failure);
        Assert.True(failure!.IsNotModelled);
        Assert.Equal(expectedOpen, failure.NotModelled);
    }

    private sealed class EmptySchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3070, ExpressionMessages.UnknownName(name));
            return null;
        }
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();

        public CalcDb.Isam.IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SingleSlotSchema(string name, VarType declared, StaticType type) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && node.Text!.Equals(name, StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, declared, type)
                : null;
    }

    private sealed class SingleSlotRow(NativeVariant value) : IExpressionRow
    {
        public CalcDb.Isam.IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => value;
    }
}
