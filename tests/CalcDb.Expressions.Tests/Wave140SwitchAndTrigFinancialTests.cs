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
/// <item><c>Tan(x)</c> stays honestly refused as <c>NotModelled.Function</c> alongside <c>Sin</c>/<c>Cos</c>
/// pending an explicit owner decision on the 1-ULP IEEE-754 CRT difference in
/// <c>evidence/r-expr-1b/num-sqr-exp-log-trig</c> #301 (<c>Tan(1)</c>: ACE <c>0x3FF8EB245CBEE3A7</c> vs
/// .NET/UCRT/MSVCRT <c>0x3FF8EB245CBEE3A6</c>).</item>
/// <item><c>FV</c>, <c>PV</c>, and <c>SLN</c> exact <c>VT_R8</c> values, <c>Null</c> -&gt; 3464,
/// and <c>SLN(..., 0)</c> -&gt; 5 (<c>Invalid procedure call</c>).</item>
/// </list>
/// </summary>
[Collection(AllocationBudgets.Name)]
public sealed class Wave140SwitchAndTrigFinancialTests
{
    private static TextCollation? HostTextOrder(uint lcid) =>
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : null;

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

        // 14..38 args in Query keep NotModelled.SwitchArityLimit; 40 args keeps 3075 Expression too complex.
        string switch14 = "Switch(" + string.Join(", ", Enumerable.Range(1, 7).Select(i => $"False, {i}")) + ")";
        string switch38 = "Switch(" + string.Join(", ", Enumerable.Range(1, 19).Select(i => $"False, {i}")) + ")";
        string switch40 = "Switch(" + string.Join(", ", Enumerable.Range(1, 20).Select(i => $"False, {i}")) + ")";
        AssertBindOpen(switch14, "NotModelled.SwitchArityLimit", QueryContext);
        AssertBindOpen(switch38, "NotModelled.SwitchArityLimit", QueryContext);
        AssertBindAce(switch40, 3075, QueryContext, ExpressionMessages.ExpressionTooComplex);

        // Negative boundary (Entry 101): non-Query contexts (Find/ValidationRule/DefaultValue) and CalculatedColumn
        // stay capped at 6 args (NotModelled.SwitchArityLimit).
        string switch8 = "Switch(False, 1, False, 2, False, 3, True, 4)";
        AssertBindOpen(switch8, "NotModelled.SwitchArityLimit", FindContext);
        AssertBindOpen(switch8, "NotModelled.SwitchArityLimit", ValidationContext);
        AssertBindOpen(switch8, "NotModelled.SwitchArityLimit", DefaultContext);
        using BoundExpression? calcSwitch = BoundExpression.CompileCalculated(switch8, Schema, ValidationContext, out ExpressionFailure? calcSwitchFail);
        Assert.Null(calcSwitch);
        Assert.Equal("NotModelled.SwitchArityLimit", calcSwitchFail?.NotModelled);
        using BoundExpression? calcSwitchQueryCtx = BoundExpression.CompileCalculated(switch8, Schema, QueryContext, out ExpressionFailure? calcSwitchQueryFail);
        Assert.Null(calcSwitchQueryCtx);
        Assert.Equal("NotModelled.SwitchArityLimit", calcSwitchQueryFail?.NotModelled);
    }

    [Fact]
    public void Tan_stays_honestly_refused_alongside_Sin_and_Cos_pending_1ulp_owner_decision()
    {
        // evidence/r-expr-1b/num-sqr-exp-log-trig (d02a976b9a.a1 #301): Tan(1) is 0x3FF8EB245CBEE3A7 in ACE vs
        // 0x3FF8EB245CBEE3A6 in IEEE-754 libm (.NET/UCRT/MSVCRT). Keep Tan honestly refused as NotModelled.Function
        // alongside Sin and Cos across all contexts until an explicit owner-approved 1-ULP rule exists.
        foreach (string call in new[] { "Tan(0.5)", "Tan(0)", "Tan(1)", "Tan(Null)", "Sin(0.5)", "Cos(0.5)" })
        {
            AssertBindOpen(call, "NotModelled.Function", QueryContext);
        }
        AssertBindOpen("Tan(0.5)", "NotModelled.Function", FindContext);
        AssertBindOpen("Tan(0.5)", "NotModelled.Function", ValidationContext);
        AssertBindOpen("Tan(0.5)", "NotModelled.Function", DefaultContext);
        using BoundExpression? calcTan = BoundExpression.CompileCalculated("Tan(0.5)", Schema, ValidationContext, out ExpressionFailure? calcTanFail);
        Assert.Null(calcTan);
        Assert.Equal("NotModelled.Function", calcTanFail?.NotModelled);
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

    private static BoundExpression Bind(string text, ExpressionContext? context = null)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        BoundExpression? expr = BoundExpression.Bind(syntax, Schema, context ?? QueryContext, out ExpressionFailure? failure);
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
}
