using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 80 ACE 16 parity regression tests for <c>CalcDb.Expressions</c> (<c>W-06</c>, <c>R-EXPR-1</c>):
/// <list type="bullet">
///   <item><c>Replace('\uFF21', 'a', 'X')</c> does not fold fullwidth to ASCII
///     (<c>r-def-expr-sql/str-stored-case-trim-reverse</c> call 50[19].1[1].2).</item>
///   <item><c>CLngLng(CDec(2.5))</c> reports inner <c>CDec</c> 3075 wrong arity before outer 3085 undefined function
///     (<c>r-def-expr-sql/expr-clnglng-clngptr</c> calls 161, 168).</item>
///   <item>44 recorded non-Jet SQL function names fail 3085 in Query while keeping Find as <c>NotModelled.Function</c>,
///     plus <c>IN</c> without <c>()</c>, vertical bars <c>||</c>, and <c>@@ROWCOUNT</c>/<c>@@VERSION</c>/<c>@@ERROR</c>/<c>@@SPID</c>
///     (<c>r-def-expr-sql/expr-nonjet-function-names</c>).</item>
///   <item>Top-level trailing comma syntax error (<c>r-def-expr-sql/expr-domain-criteria-and-failures</c> call 231),
///     empty date literal <c>##</c> site (<c>r-def-expr-sql/expr-domain-per-row</c> call 106[2].1[1].2),
///     unterminated string literal site (<c>r-expr-1/bind-names-and-literals</c> call 49, <c>r-err-1b/sql-unterminated-string</c> calls 7, 15),
///     and exponent &gt; 308 overflow digit site (<c>r-expr-1b/cmp-cross-types</c> calls 143, 147).</item>
///   <item>Domain statistical functions <c>DStDev</c>, <c>DStDevP</c>, <c>DVar</c>, <c>DVarP</c> inventory binding
///     (<c>r-def-expr-sql/expr-domain-aggregate-values</c> calls 231..308).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave80ExprAceParityTests
{
    private static ExpressionContext QueryContext(uint lcid = 1033) =>
        new(
            lcid,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Query,
            OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid));

    private static ExpressionContext FindContext(uint lcid = 1033) =>
        new(
            lcid,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Find,
            OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid));

    [Fact]
    public void Replace_does_not_fold_fullwidth_A_to_ascii_a_and_keeps_unprobed_fullwidth_case_refused()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // r-def-expr-sql/str-stored-case-trim-reverse (884b906301.a1 call 50[19].1[1].2): Replace('\uFF21', 'a', 'X') == "\uFF21".
        using (BoundExpression? expr = BoundExpression.Compile("Replace('\uFF21', 'a', 'X')", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(expr!.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
            Assert.Equal("\uFF21", Bstrs.Chars(expr.Value.Pointer).ToString());
        }

        // Unprobed fullwidth-to-fullwidth case fold remains honestly refused.
        using (BoundExpression? expr = BoundExpression.Compile("Replace('\uFF21', '\uFF41', 'X')", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.ReplaceWidthFold", expr.LastFailure!.NotModelled);
        }
    }

    [Theory]
    [InlineData("CLngLng(CDec(2.5))")]
    [InlineData("CLngLng(CDec('79228162514264337593543950335'))")]
    public void Unknown_outer_function_reports_inner_CDec_wrong_arity_3075_before_3085(string text)
    {
        // r-def-expr-sql/expr-clnglng-clngptr (07c24b48b6.a1 calls 161, 168)
        using BoundExpression? expr = BoundExpression.Compile(text, new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
        Assert.Null(expr);
        Assert.NotNull(bf);
        Assert.False(bf!.IsNotModelled, bf.ToString());
        Assert.Equal(3075, bf.Number);
        Assert.Equal(ExpressionMessages.WrongArgumentCount, bf.Message);
    }

    [Theory]
    [InlineData("COALESCE(Null, 1)", "COALESCE")]
    [InlineData("NULLIF(1, 1)", "NULLIF")]
    [InlineData("IFNULL(Null, 1)", "IFNULL")]
    [InlineData("CONVERT(1, 'x')", "CONVERT")]
    [InlineData("UPPER('a')", "UPPER")]
    [InlineData("LOWER('A')", "LOWER")]
    [InlineData("LENGTH('abc')", "LENGTH")]
    [InlineData("CHAR_LENGTH('abc')", "CHAR_LENGTH")]
    [InlineData("CHARACTER_LENGTH('abc')", "CHARACTER_LENGTH")]
    [InlineData("SUBSTRING('abc', 2, 1)", "SUBSTRING")]
    [InlineData("SUBSTR('abc', 2, 1)", "SUBSTR")]
    [InlineData("CONCAT('a', 'b')", "CONCAT")]
    [InlineData("GETDATE()", "GETDATE")]
    [InlineData("SYSDATE()", "SYSDATE")]
    [InlineData("TODAY()", "TODAY")]
    [InlineData("CEILING(1.2)", "CEILING")]
    [InlineData("CEIL(1.2)", "CEIL")]
    [InlineData("FLOOR(1.8)", "FLOOR")]
    [InlineData("POWER(2, 3)", "POWER")]
    [InlineData("SQRT(4)", "SQRT")]
    [InlineData("TRUNC(1.8)", "TRUNC")]
    [InlineData("TRUNCATE(1.8, 0)", "TRUNCATE")]
    [InlineData("RAND()", "RAND")]
    [InlineData("RANDOM()", "RANDOM")]
    [InlineData("NEWID()", "NEWID")]
    [InlineData("UUID()", "UUID")]
    [InlineData("STR_TO_DATE('2024-03-05', '%Y-%m-%d')", "STR_TO_DATE")]
    [InlineData("DATE_ADD(#2024-03-05#, 1)", "DATE_ADD")]
    [InlineData("REPLICATE('a', 2)", "REPLICATE")]
    [InlineData("REVERSE('abc')", "REVERSE")]
    [InlineData("STUFF('abc', 2, 1, 'x')", "STUFF")]
    [InlineData("CHARINDEX('b', 'abc')", "CHARINDEX")]
    [InlineData("ASCII('a')", "ASCII")]
    [InlineData("CHAR(65)", "CHAR")]
    [InlineData("NCHAR(65)", "NCHAR")]
    [InlineData("UNICODE('a')", "UNICODE")]
    [InlineData("SIGN(-1)", "SIGN")]
    [InlineData("LN(1)", "LN")]
    [InlineData("USER()", "USER")]
    [InlineData("DATABASE()", "DATABASE")]
    [InlineData("VERSION()", "VERSION")]
    [InlineData("LAST_INSERT_ID()", "LAST_INSERT_ID")]
    [InlineData("DB_NAME()", "DB_NAME")]
    [InlineData("OBJECT_ID('One')", "OBJECT_ID")]
    public void Recorded_nonjet_functions_fail_3085_in_query_and_3072_or_not_modelled_in_find(string exprText, string fnName)
    {
        // r-def-expr-sql/expr-nonjet-function-names (d5108985ae.a1)
        using (BoundExpression? q = BoundExpression.Compile(exprText, new EmptySchema(), QueryContext(), out ExpressionFailure? qf))
        {
            Assert.Null(q);
            Assert.NotNull(qf);
            Assert.False(qf!.IsNotModelled, qf.ToString());
            Assert.Equal(3085, qf.Number);
            Assert.Equal($"Undefined function '{fnName}' in expression.", qf.Message);
        }

        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 145..146):
        // COALESCE and SQRT in FindFirst fail 3072 "Unknown function name"; remaining 42 unprobed names stay NotModelled.Function.
        using (BoundExpression? f = BoundExpression.Compile(exprText, new EmptySchema(), FindContext(), out ExpressionFailure? ff))
        {
            Assert.Null(f);
            Assert.NotNull(ff);
            if (fnName is "COALESCE" or "SQRT")
            {
                Assert.False(ff!.IsNotModelled, ff.ToString());
                Assert.Equal(3072, ff.Number);
                Assert.Equal(ExpressionMessages.UnknownFunction, ff.Message);
            }
            else
            {
                Assert.Equal("NotModelled.Function", ff!.NotModelled);
            }
        }
    }

    [Fact]
    public void Syntax_errors_produce_exact_ace_messages_and_sites()
    {
        // r-def-expr-sql/expr-domain-criteria-and-failures call 231: trailing comma -> Syntax error (comma)
        using (ExpressionSyntax comma = ExpressionSyntax.Parse("ID, N"))
        {
            Assert.NotNull(comma.Failure);
            Assert.Equal(ExpressionMessages.CommaSyntax, comma.Failure!.Message);
        }

        // r-def-expr-sql/expr-domain-per-row call 106[2].1[1].2: empty date 'DT > ##' -> site right after first '#'
        using (ExpressionSyntax date = ExpressionSyntax.Parse("DT > ##"))
        {
            Assert.NotNull(date.Failure);
            Assert.Equal(ExpressionMessages.DateSyntax, date.Failure!.Message);
            Assert.Equal("DT > #", "DT > ##"[..date.Failure.Site]);
        }

        // r-expr-1/bind-names-and-literals call 49 & r-err-1b/sql-unterminated-string calls 7, 15: unterminated string -> site at end
        using (ExpressionSyntax str = ExpressionSyntax.Parse("Code = 'abc"))
        {
            Assert.NotNull(str.Failure);
            Assert.Equal(ExpressionMessages.StringSyntax, str.Failure!.Message);
            Assert.Equal("Code = 'abc", "Code = 'abc"[..str.Failure.Site]);
        }

        // r-expr-1b/cmp-cross-types calls 143, 147: 1E309 stops at overflowing exponent digit '9'
        using (ExpressionSyntax num = ExpressionSyntax.Parse("1E308 < 1E309"))
        {
            Assert.NotNull(num.Failure);
            Assert.Equal(ExpressionMessages.NumberSyntax, num.Failure!.Message);
            Assert.Equal("1E308 < 1E30", "1E308 < 1E309"[..num.Failure.Site]);
        }

        // r-def-expr-sql/expr-nonjet-function-names calls 196, 210, 553..574
        using (ExpressionSyntax inNoParen = ExpressionSyntax.Parse("POSITION('b' IN 'abc')"))
        {
            Assert.NotNull(inNoParen.Failure);
            Assert.Equal(ExpressionMessages.InOperatorWithoutParens, inNoParen.Failure!.Message);
        }
        using (ExpressionSyntax bars = ExpressionSyntax.Parse("'a' || 'b'"))
        {
            Assert.NotNull(bars.Failure);
            Assert.Equal(ExpressionMessages.InvalidVerticalBars, bars.Failure!.Message);
        }
        foreach (string globalName in new[] { "@@ROWCOUNT", "@@VERSION", "@@ERROR", "@@SPID" })
        {
            using ExpressionSyntax g = ExpressionSyntax.Parse(globalName);
            Assert.NotNull(g.Failure);
            Assert.False(g.Failure!.IsNotModelled, g.Failure.ToString());
            Assert.Equal(ExpressionMessages.MissingOperator, g.Failure.Message);
        }
    }

    [Theory]
    [InlineData("DStDev('V', 'Dm')")]
    [InlineData("DStDevP('V', 'Dm')")]
    [InlineData("DVar('V', 'Dm')")]
    [InlineData("DVarP('V', 'Dm')")]
    public void Domain_variance_and_stdev_functions_bind_in_query_and_fail_3072_in_find(string exprText)
    {
        // r-def-expr-sql/expr-domain-aggregate-values calls 231..308
        using (BoundExpression? q = BoundExpression.Compile(exprText, new EmptySchema(), QueryContext(), out ExpressionFailure? qf))
        {
            Assert.Null(qf);
            Assert.NotNull(q);
            Assert.True(q!.UsesDomainFunctions);
        }
        using (BoundExpression? f = BoundExpression.Compile(exprText, new EmptySchema(), FindContext(), out ExpressionFailure? ff))
        {
            Assert.Null(f);
            Assert.NotNull(ff);
            Assert.Equal(3072, ff!.Number);
            Assert.Equal(ExpressionMessages.FunctionNotAvailable, ff.Message);
        }
    }

    private sealed class EmptySchema : ExpressionSchema;

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();

        public CalcDb.Isam.IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => ScalarLiterals.Null;
    }
}
