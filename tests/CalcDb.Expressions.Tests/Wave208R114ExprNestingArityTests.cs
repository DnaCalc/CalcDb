using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 208 Track 2 expression tests covering <c>evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb</c>
/// (<c>97bcd163cb.a1</c>):
/// <list type="bullet">
/// <item><c>IIf</c> nesting in SQL Query admits up to depth 14 and fails ACE 3075 (<c>Expression too complex</c>) at depth &gt;= 15; non-Query contexts stay capped at 10 (<c>NotModelled.IIfNestingDepth</c>).</item>
/// <item><c>Switch</c> in SQL Query admits up to 14 pairs (28 args), fails ACE 3075 on odd arity or &gt;= 15 pairs (30+ args), evaluates eagerly (<c>1/0</c> in non-winning branch fails error 11), and keeps non-Query &gt;6 refused as <c>NotModelled.SwitchArityLimit</c>.</item>
/// <item><c>Choose</c> in SQL Query admits up to 28 choices (29 args), fails ACE 3075 at &gt;= 29 choices (30+ args), evaluates eagerly (<c>1/0</c> in non-winning choice fails error 11), fails 3464 on <c>Null</c> index, and keeps non-Query &gt;21 refused as <c>NotModelled.ChooseArityLimit</c>.</item>
/// </list>
/// </summary>
[Collection(AllocationBudgets.Name)]
public sealed class Wave208R114ExprNestingArityTests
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
    private static readonly EmptySchema Schema = new();

    [Theory]
    [InlineData(7)]
    [InlineData(13)]
    [InlineData(14)]
    public void IIf_nesting_up_to_14_succeeds_in_query(int depth)
    {
        string expr = BuildNestedIIf(depth, matchAt: depth);
        using BoundExpression? compiled = BoundExpression.Compile(expr, Schema, QueryContext, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(compiled);
        Assert.True(compiled!.Evaluate(EmptyRow.Instance), compiled.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I4, compiled.Value.Vt);
        Assert.Equal(depth, (int)compiled.Value.Int64);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    public void IIf_nesting_15_and_above_fails_3075_in_query_and_stays_not_modelled_in_criteria(int depth)
    {
        string expr = BuildNestedIIf(depth, matchAt: depth);
        using BoundExpression? q = BoundExpression.Compile(expr, Schema, QueryContext, out ExpressionFailure? qFail);
        Assert.Null(q);
        Assert.NotNull(qFail);
        Assert.False(qFail!.IsNotModelled);
        Assert.Equal(3075, qFail.Number);
        Assert.Equal(ExpressionMessages.ExpressionTooComplex, qFail.Message);

        // Non-Query contexts stay capped at 10 -> NotModelled.IIfNestingDepth.
        using BoundExpression? f = BoundExpression.Compile(BuildNestedIIf(11, matchAt: 11), Schema, FindContext, out ExpressionFailure? fFail);
        Assert.Null(f);
        Assert.NotNull(fFail);
        Assert.True(fFail!.IsNotModelled);
        Assert.Equal("NotModelled.IIfNestingDepth", fFail.NotModelled);
    }

    [Fact]
    public void Switch_14_pairs_admitted_15_pairs_and_odd_arity_fail_3075_and_eager_div0_fails_11()
    {
        // 14 pairs (28 args) -> succeeds, matching 97bcd163cb.a1 call 90.
        string sw14 = "Switch(" + string.Join(", ", Enumerable.Range(1, 13).Select(i => $"False, {i}")) + ", True, 14)";
        using (BoundExpression? c14 = BoundExpression.Compile(sw14, Schema, QueryContext, out ExpressionFailure? f14))
        {
            Assert.Null(f14);
            Assert.True(c14!.Evaluate(EmptyRow.Instance), c14.LastFailure?.ToString());
            Assert.Equal(14, (int)c14.Value.Int64);
        }

        // 15 pairs (30 args) -> 3075 Expression too complex (97bcd163cb.a1 call 98).
        string sw15 = "Switch(" + string.Join(", ", Enumerable.Range(1, 14).Select(i => $"False, {i}")) + ", True, 15)";
        using (BoundExpression? c15 = BoundExpression.Compile(sw15, Schema, QueryContext, out ExpressionFailure? f15))
        {
            Assert.Null(c15);
            Assert.NotNull(f15);
            Assert.False(f15!.IsNotModelled);
            Assert.Equal(3075, f15.Number);
            Assert.Equal(ExpressionMessages.ExpressionTooComplex, f15.Message);
        }

        // Odd arg count -> 3075 Wrong number of arguments (97bcd163cb.a1 call 82).
        using (BoundExpression? odd = BoundExpression.Compile("Switch(True, 1, False)", Schema, QueryContext, out ExpressionFailure? fOdd))
        {
            Assert.Null(odd);
            Assert.NotNull(fOdd);
            Assert.Equal(3075, fOdd!.Number);
        }

        // Eager evaluation: 1/0 in non-winning arm fails 11 (97bcd163cb.a1 call 55).
        using (BoundExpression? div0 = BoundExpression.Compile("Switch(True, 10, False, 1 / 0)", Schema, QueryContext, out ExpressionFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.False(div0!.Evaluate(EmptyRow.Instance));
            Assert.Equal(AceError.DivisionByZero, div0.LastFailure!.Number);
        }

        // Negative boundary: Find / ValidationRule stays capped at 6 args (3 pairs).
        using (BoundExpression? f8 = BoundExpression.Compile("Switch(False, 1, False, 2, False, 3, True, 4)", Schema, ValidationContext, out ExpressionFailure? f8Fail))
        {
            Assert.Null(f8);
            Assert.Equal("NotModelled.SwitchArityLimit", f8Fail!.NotModelled);
        }
    }

    [Fact]
    public void Choose_28_choices_admitted_29_choices_fails_3075_and_eager_div0_fails_11()
    {
        // 28 choices (29 args) -> succeeds, matching 97bcd163cb.a1 call 74.
        string ch28 = "Choose(28, " + string.Join(", ", Enumerable.Range(1, 28)) + ")";
        using (BoundExpression? c28 = BoundExpression.Compile(ch28, Schema, QueryContext, out ExpressionFailure? f28))
        {
            Assert.Null(f28);
            Assert.True(c28!.Evaluate(EmptyRow.Instance), c28.LastFailure?.ToString());
            Assert.Equal(28, (int)c28.Value.Int64);
        }

        // 29 choices (30 args) -> 3075 Expression too complex (97bcd163cb.a1 call 106).
        string ch29 = "Choose(15, " + string.Join(", ", Enumerable.Range(1, 29)) + ")";
        using (BoundExpression? c29 = BoundExpression.Compile(ch29, Schema, QueryContext, out ExpressionFailure? f29))
        {
            Assert.Null(c29);
            Assert.NotNull(f29);
            Assert.False(f29!.IsNotModelled);
            Assert.Equal(3075, f29.Number);
            Assert.Equal(ExpressionMessages.ExpressionTooComplex, f29.Message);
        }

        // Eager evaluation: 1/0 in non-winning choice fails 11 (97bcd163cb.a1 call 60).
        using (BoundExpression? div0 = BoundExpression.Compile("Choose(1, 10, 1 / 0)", Schema, QueryContext, out ExpressionFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.False(div0!.Evaluate(EmptyRow.Instance));
            Assert.Equal(AceError.DivisionByZero, div0.LastFailure!.Number);
        }

        // Null index -> 3464 (97bcd163cb.a1 call 46).
        using (BoundExpression? nullIdx = BoundExpression.Compile("Choose(Null, 'a', 'b')", Schema, QueryContext, out ExpressionFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.False(nullIdx!.Evaluate(EmptyRow.Instance));
            Assert.Equal(3464, nullIdx.LastFailure!.Number);
        }

        // Negative boundary: Find criteria >21 args stays NotModelled.ChooseArityLimit.
        string ch22 = "Choose(21, " + string.Join(", ", Enumerable.Range(1, 21)) + ")";
        using (BoundExpression? f22 = BoundExpression.Compile(ch22, Schema, FindContext, out ExpressionFailure? f22Fail))
        {
            Assert.Null(f22);
            Assert.Equal("NotModelled.ChooseArityLimit", f22Fail!.NotModelled);
        }
    }

    private static string BuildNestedIIf(int depth, int matchAt)
    {
        string inner = "0";
        for (int i = depth; i >= 1; i--)
        {
            string cond = i == matchAt ? "True" : "False";
            inner = $"IIf({cond}, {i}, {inner})";
        }
        return inner;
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
