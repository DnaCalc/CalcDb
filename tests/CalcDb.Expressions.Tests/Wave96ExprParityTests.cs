using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 96 Track 1 ACE 16 expression parity tests (<c>W-05/W-06/R-EXPR-1</c>):
/// <list type="bullet">
///   <item><c>evidence/r-fix-expr-sql/array-functions-split-only</c> (<c>0b22e64004.a1</c> #51, #62, #73, #95, #216, #227, #238)
///     &amp; <c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb</c> (<c>b4ce3ced09.a1</c> #147..#149):
///     query 3085 for <c>LBound</c>, <c>IRR</c>, <c>NPV</c>, <c>MIRR</c>, Find 3072 for <c>IRR</c>, <c>NPV</c>, <c>MIRR</c>
///     (unprobed <c>LBound</c> stays <c>NotModelled.Function</c>), and 3075 for <c>Split('a,b', ',')(1)</c> / <c>(2)</c>.</item>
///   <item><c>evidence/r-fix-expr-sql/cdec-argument-forms</c> (<c>952cd70a13.a1</c> #29, #128, #139, #150, #271, #282)
///     &amp; <c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb</c> (<c>b4ce3ced09.a1</c> #150..#153, #160..#170):
///     standalone 2-arg <c>CDec(1, 2)</c> returns <c>VT_I4 0</c> in Query and Find, wrong arities fail 3075, DefaultValue/ValidationRule
///     stay <c>NotModelled.Function</c>, and recorded bracketed/qualified names (<c>[CDec]</c>, <c>VBA.CDec</c>, <c>[VBA].[CDec]</c>,
///     <c>VBA.CCur</c>, <c>[VBA].[CDbl]</c>) fail 3085 with exact raw spelling while unprobed neighbours stay <c>NotModelled.Function</c>.</item>
/// </list>
/// </summary>
public sealed class Wave96ExprParityTests
{
    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033) : PortableTextCollation.For(1033));

    private static readonly ExpressionContext FindContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Find,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033) : PortableTextCollation.For(1033));

    private sealed class EmptySchema : ExpressionSchema
    {
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    [Theory]
    [InlineData("LBound(Split('a,b', ','))", "LBound")]
    [InlineData("LBound('a')", "LBound")]
    [InlineData("IRR(Split('-100,50,60', ','))", "IRR")]
    [InlineData("NPV(0.1, Split('10,20', ','))", "NPV")]
    [InlineData("MIRR(Split('-100,50,60', ','), 0.1, 0.1)", "MIRR")]
    public void Query_array_and_financial_functions_fail_3085_and_recorded_find_names_fail_3072(string expression, string expectedName)
    {
        // evidence/r-fix-expr-sql/array-functions-split-only (0b22e64004.a1 #51, #95, #216, #227, #238).
        var schema = new EmptySchema();
        using BoundExpression? q = BoundExpression.Compile(expression, schema, QueryContext, out ExpressionFailure? qFail);
        Assert.Null(q);
        Assert.NotNull(qFail);
        Assert.False(qFail!.IsNotModelled, qFail.ToString());
        Assert.Equal(3085, qFail.Number);
        Assert.Equal($"Undefined function '{expectedName}' in expression.", qFail.Message);

        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 147..149) &
        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 call 360):
        // LBound, IRR, NPV, and MIRR in FindFirst all fail 3072 "Unknown function name".
        using BoundExpression? f = BoundExpression.Compile(expression, schema, FindContext, out ExpressionFailure? fFail);
        Assert.Null(f);
        Assert.NotNull(fFail);
        Assert.False(fFail!.IsNotModelled, fFail.ToString());
        Assert.Equal(3072, fFail.Number);
        Assert.Equal(ExpressionMessages.UnknownFunction, fFail.Message);
    }

    [Theory]
    [InlineData("Split('a,b', ',')(1)")]
    [InlineData("Split('a,b', ',')(2)")]
    public void Indexed_call_syntax_fails_with_invalid_qualifier(string expression)
    {
        // evidence/r-fix-expr-sql/array-functions-split-only (0b22e64004.a1 #62, #73):
        // ExpressionParser reports SyntaxError 3077 InvalidQualifier, which SqlBinder maps to 3075 in queries.
        var schema = new EmptySchema();
        using BoundExpression? expr = BoundExpression.Compile(expression, schema, QueryContext, out ExpressionFailure? fail);
        Assert.Null(expr);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3077, fail.Number);
        Assert.Equal(ExpressionMessages.InvalidQualifier, fail.Message);
    }

    [Fact]
    public void Standalone_two_arg_cdec_numeric_literals_returns_zero_and_neighbours_stay_guarded()
    {
        // evidence/r-fix-expr-sql/cdec-argument-forms (952cd70a13.a1 #29): SELECT CDec(1, 2) -> VT_I4 0.
        var schema = new EmptySchema();
        using (BoundExpression? expr = BoundExpression.Compile("CDec(1, 2)", schema, QueryContext, out ExpressionFailure? fail))
        {
            Assert.Null(fail);
            Assert.NotNull(expr);
            Assert.True(expr!.Evaluate(new EmptyRow()), expr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I4, expr.Value.Vt);
            Assert.Equal(0L, expr.Value.Int64);
        }

        // Wrong arities (0, 1, 3) fail 3075 WrongArity (#7, #18, #40).
        foreach (string badArity in new[] { "CDec()", "CDec(1)", "CDec(1, 2, 3)" })
        {
            using BoundExpression? expr = BoundExpression.Compile(badArity, schema, QueryContext, out ExpressionFailure? fail);
            Assert.Null(expr);
            Assert.NotNull(fail);
            Assert.False(fail!.IsNotModelled, fail.ToString());
            Assert.Equal(3075, fail.Number);
            Assert.Contains("Wrong number of arguments", fail.Message);
        }

        // evidence/r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1 calls 88..99)
        // & evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 150..153):
        // standalone 2-arg CDec in Query and Find validates arg1 numeric (Null -> 94, non-numeric -> 3464), ignores arg2, returns VT_I4 0.
        foreach (string validTwoArg in new[] { "CDec(5, 3)", "CDec('123.45', 2)", "CDec(5, Null)", "CDec(5, 'abc')" })
        {
            using BoundExpression? other = BoundExpression.Compile(validTwoArg, schema, QueryContext, out ExpressionFailure? otherFail);
            Assert.Null(otherFail);
            Assert.NotNull(other);
            Assert.True(other!.Evaluate(new EmptyRow()), other.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I4, other.Value.Vt);
            Assert.Equal(0L, other.Value.Int64);
        }
        using (BoundExpression? nullArg1 = BoundExpression.Compile("CDec(Null, 2)", schema, QueryContext, out ExpressionFailure? nullBindFail))
        {
            Assert.Null(nullBindFail);
            Assert.False(nullArg1!.Evaluate(new EmptyRow()));
            Assert.Equal(94, nullArg1.LastFailure?.Number);
        }
        using (BoundExpression? badArg1 = BoundExpression.Compile("CDec('abc', 2)", schema, QueryContext, out ExpressionFailure? badBindFail))
        {
            Assert.Null(badBindFail);
            Assert.False(badArg1!.Evaluate(new EmptyRow()));
            Assert.Equal(3464, badArg1.LastFailure?.Number);
        }
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 150..153):
        // 2-arg CDec in FindFirst returns VT_I4 0; unprobed DefaultValue/ValidationRule stay NotModelled.Function.
        using (BoundExpression? findExpr = BoundExpression.Compile("CDec(1, 2)", schema, FindContext, out ExpressionFailure? findFail))
        {
            Assert.Null(findFail);
            Assert.NotNull(findExpr);
            Assert.True(findExpr!.Evaluate(new EmptyRow()), findExpr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I4, findExpr.Value.Vt);
            Assert.Equal(0L, findExpr.Value.Int64);
        }
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (dv_cdec2):
        // 2-arg CDec in DefaultValue is admitted and evaluates to VT_I4 0.
        var defaultContext = new ExpressionContext(1033, TextCompareMode.Database, DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)), ExpressionUse.DefaultValue);
        using (BoundExpression? defaultExpr = BoundExpression.Compile("CDec(1, 2)", schema, defaultContext, out ExpressionFailure? defaultFail))
        {
            Assert.Null(defaultFail);
            Assert.NotNull(defaultExpr);
            Assert.True(defaultExpr!.Evaluate(new EmptyRow()), defaultExpr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I4, defaultExpr.Value.Vt);
            Assert.Equal(0L, defaultExpr.Value.Int64);
        }
    }

    [Theory]
    [InlineData("[CDec](1)", "[CDec]")]
    [InlineData("VBA.CDec(1)", "VBA.CDec")]
    [InlineData("[VBA].[CDec](1)", "[VBA].[CDec]")]
    [InlineData("VBA.CCur(1)", "VBA.CCur")]
    [InlineData("[VBA].[CDbl](1)", "[VBA].[CDbl]")]
    public void Recorded_bracketed_and_qualified_calls_fail_3085_with_raw_spelling(string expression, string expectedName)
    {
        // evidence/r-fix-expr-sql/cdec-argument-forms (952cd70a13.a1 #128, #139, #150, #271, #282).
        var schema = new EmptySchema();
        using BoundExpression? expr = BoundExpression.Compile(expression, schema, QueryContext, out ExpressionFailure? fail);
        Assert.Null(expr);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3085, fail.Number);
        Assert.Equal($"Undefined function '{expectedName}' in expression.", fail.Message);
    }

    [Theory]
    [InlineData("[Len](1)", "[Len]")]
    [InlineData("VBA.Len(1)", "VBA.Len")]
    [InlineData("[VBA].[CLng](1)", "[VBA].[CLng]")]
    [InlineData("`CDec`(1)", "`CDec`")]
    [InlineData("[VBA].CDec(1)", "[VBA].CDec")]
    [InlineData("VBA.[CDec](1)", "VBA.[CDec]")]
    [InlineData("VBA.CDbl(1)", "VBA.CDbl")]
    [InlineData("[VBA].[CCur](1)", "[VBA].[CCur]")]
    public void Bracketed_and_qualified_calls_fail_3085_with_raw_spelling_per_r_q129(string expression, string expectedName)
    {
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (sel_brk_*, sel_vba*, sel_bt_*):
        // bracketed, backticked, and dot-qualified calls in standalone SQL queries fail 3085 with their raw spelling.
        var schema = new EmptySchema();
        using BoundExpression? expr = BoundExpression.Compile(expression, schema, QueryContext, out ExpressionFailure? fail);
        Assert.Null(expr);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3085, fail.Number);
        Assert.Equal($"Undefined function '{expectedName}' in expression.", fail.Message);
    }
}
