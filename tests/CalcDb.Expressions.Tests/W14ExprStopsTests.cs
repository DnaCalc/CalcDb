using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 14 (<c>W-02, W-06, R-EXPR-1</c>) tests for non-ASCII <c>UCase</c>/<c>LCase</c> (<c>r-expr-1b/str-case-folding</c>),
/// CP-1252 <c>Chr</c>/<c>Chr$</c>/<c>Asc</c> (<c>r-expr-1b/str-chr-asc-range</c>), Null argument errors
/// (<c>r-expr-1b/null-propagation-functions</c>), and <c>Str$</c> (<c>r-expr-1b/info-result-vartype-text-date</c>).
/// </summary>
public sealed class W14ExprStopsTests
{
    private static TextCollation HostTextOrder(uint lcid) =>
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid);

    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        HostTextOrder(1033));

    private static readonly EmptySchema Schema = new();

    private static BoundExpression Bind(string text)
    {
        BoundExpression? expr = BoundExpression.Compile(text, Schema, QueryContext, out ExpressionFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(expr);
        return expr!;
    }

    private static string EvalText(string text)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Bstr, expr.Value.Vt);
        return Bstrs.Chars(expr.Value.Pointer).ToString();
    }

    private static void AssertEvalAce(string text, int expectedNumber)
    {
        using BoundExpression expr = Bind(text);
        Assert.False(expr.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.False(expr.LastFailure!.IsNotModelled, expr.LastFailure.ToString());
        Assert.Equal(expectedNumber, expr.LastFailure.Number);
    }

    private static void AssertEvalOpen(string text, string expectedNotModelled)
    {
        using BoundExpression expr = Bind(text);
        Assert.False(expr.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.True(expr.LastFailure!.IsNotModelled, expr.LastFailure.ToString());
        Assert.Equal(expectedNotModelled, expr.LastFailure.NotModelled);
    }

    [Theory]
    // r-expr-1b/str-case-folding calls 7..96
    [InlineData("UCase('é')", "É")]
    [InlineData("UCase('ÿ')", "Ÿ")]
    [InlineData("LCase('É')", "é")]
    [InlineData("UCase('ǆ')", "Ǆ")]
    [InlineData("UCase('ı')", "ı")]
    [InlineData("LCase('Σ')", "σ")]
    [InlineData("UCase('ς')", "ς")]
    [InlineData("UCase('æ')", "Æ")]
    [InlineData("LCase('Æ')", "æ")]
    [InlineData("UCase('µ')", "µ")]
    [InlineData("UCase('œ')", "Œ")]
    [InlineData("UCase('ſ')", "ſ")]
    [InlineData("UCase('ﬁ')", "ﬁ")]
    [InlineData("LCase('K')", "K")]
    [InlineData("UCase('ａ')", "Ａ")]
    [InlineData("UCase('а')", "А")]
    [InlineData("UCase('α')", "Α")]
    [InlineData("UCase('ẞ')", "ẞ")]
    [InlineData("LCase('ẞ')", "ẞ")]
    [InlineData("UCase('\uD801\uDC28')", "\uD801\uDC00")]
    [InlineData("UCase('\uD83D')", "\uD83D")]
    [InlineData("LCase('ABC' & Chr(0) & 'DEF')", "abc\0def")]
    [InlineData("UCase('a' & Chr(0) & 'b')", "A\0B")]
    public void UCase_and_LCase_match_str_case_folding_record(string exprText, string expected)
    {
        Assert.Equal(expected, EvalText(exprText));
    }

    [Theory]
    // r-expr-1b/str-chr-asc-range (acp=1252)
    [InlineData("Chr(128)", "€")]
    [InlineData("Chr(129)", "\u0081")]
    [InlineData("Chr(255)", "ÿ")]
    [InlineData("Chr$(128)", "€")]
    [InlineData("Chr$(255)", "ÿ")]
    public void Chr_cp1252_matches_str_chr_asc_range_record(string exprText, string expected)
    {
        Assert.Equal(expected, EvalText(exprText));
    }

    [Theory]
    // r-expr-1b/str-chr-asc-range (acp=1252)
    [InlineData("Asc(Chr(128))", 128)]
    [InlineData("Asc(Chr(255))", 255)]
    [InlineData("Asc('é')", 233)]
    public void Asc_cp1252_matches_str_chr_asc_range_record(string exprText, short expected)
    {
        using BoundExpression expr = Bind(exprText);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, expr.Value.Vt);
        Assert.Equal(expected, (short)expr.Value.Int64);
    }

    [Fact]
    public void Chr_and_Asc_errors_and_unrecorded_neighbours()
    {
        // r-expr-1b/str-chr-asc-range calls 31, 47, 51
        AssertEvalAce("Chr(-1)", 5);
        AssertEvalAce("Chr(256)", 5);
        AssertEvalAce("Chr(True)", 5);
        AssertEvalAce("Chr(Null)", 3464);

        // Non-1252 code page in Asc stays refused by name (under ACP=1252, r-def-expr-sql/str-stored-length-and-codes
        // call 14 records Windows WideCharToMultiByte(1252, 0, ...) best-fit/default mapping).
        var non1252 = new ExpressionContext(1041, TextCompareMode.Database, use: ExpressionUse.Query);
        using BoundExpression? non1252Asc = BoundExpression.Compile("Asc('α')", new EmptySchema(), non1252, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.False(non1252Asc!.Evaluate(EmptyRow.Instance));
        Assert.Equal("NotModelled.AscCodePage", non1252Asc.LastFailure!.NotModelled);
    }

    [Fact]
    public void Null_propagation_functions_match_record_and_keep_unrecorded_refusals()
    {
        // r-expr-1b/null-propagation-functions calls 43, 51, 119, 195, 231, 235
        AssertEvalAce("Right('a', Null)", 3464);
        AssertEvalAce("Left('a', Null)", 3464);
        AssertEvalAce("Mid('a', 1, Null)", 94);
        AssertEvalAce("Chr(Null)", 3464);
        AssertEvalAce("Val(Null)", 3464);
        AssertEvalAce("DateSerial(Null, 1, 1)", 3464);
        AssertEvalAce("DateSerial(2024, Null, 1)", 3464);

        // evidence/r-q96-ready-gate/calcvba-vba-string-date-array-and-error-edges-accdb (71c347521d.a1 call 112):
        // Mid('a', Null, 1) fails ACE 3464.
        AssertEvalAce("Mid('a', Null, 1)", 3464);

        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 18, 20, 23, 44, 45..57):
        // Left/Right(Null, Null), Mid(Null, Null, 1), and DateSerial(2024, 1, Null) fail 3464;
        // Mid(Null, 1, Null) short-circuits to VT_NULL; unrecorded Mid('a', Null, Null) stays refused by name.
        AssertEvalAce("Left(Null, Null)", 3464);
        AssertEvalAce("Right(Null, Null)", 3464);
        AssertEvalAce("Mid(Null, Null, 1)", 3464);
        using (BoundExpression midNullNull = Bind("Mid(Null, 1, Null)"))
        {
            Assert.True(midNullNull.Evaluate(EmptyRow.Instance), midNullNull.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.Null, midNullNull.Value.Vt);
        }
        // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_mid_ann): Mid('a', Null, Null) fails 3464.
        AssertEvalAce("Mid('a', Null, Null)", 3464);
        AssertEvalAce("DateSerial(2024, 1, Null)", 3464);
    }

    [Fact]
    public void StrDollar_matches_info_result_vartype_text_date_call_131()
    {
        Assert.Equal(" 1", EvalText("Str$(1)"));
        using BoundExpression vt = Bind("VarType(Str$(1))");
        Assert.True(vt.Evaluate(EmptyRow.Instance), vt.LastFailure?.ToString());
        Assert.Equal(8, (int)vt.Value.Int64);
        Assert.Equal("String", EvalText("TypeName(Str$(1))"));
        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 29): Str$(Null) fails 94.
        AssertEvalAce("Str$(Null)", 94);
    }

    [Fact]
    public void Wave25_semicolon_3075_hex_literals_verdict_numeric_and_ansi92_like()
    {
        // evidence/r-cat-1b/qd-create-invalid-sql call #34: semicolon inside expression raises syntax error (3077 at Expression layer; mapped to 3075 in SqlBinder).
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("(1 > 1;"))
        {
            Assert.NotNull(syn.Failure);
            Assert.Equal(3077, syn.Failure!.Number);
            Assert.Equal("Syntax error in expression.", syn.Failure.Message);
            Assert.True(syn.Failure.FullClauseExcerpt);
        }

        // evidence/r-fix-wire-ado/create-sql-extra call #16: bare '0x' fails 3075 syntax error;
        // calls #20..#48: even-length hex literal produces VT_ARRAY|VT_UI1 bytes.
        using (ExpressionSyntax bareHex = ExpressionSyntax.Parse("0x"))
        {
            Assert.NotNull(bareHex.Failure);
            Assert.Equal(3077, bareHex.Failure!.Number);
        }
        using (BoundExpression hexExpr = Bind("0x0102FE"))
        {
            Assert.True(hexExpr.Evaluate(EmptyRow.Instance), hexExpr.LastFailure?.ToString());
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), hexExpr.Value.Vt);
            byte[] actual;
            unsafe
            {
                actual = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(hexExpr.Value.Pointer, 0), 3).ToArray();
            }
            Assert.Equal(new byte[] { 0x01, 0x02, 0xFE }, actual);
        }

        // evidence/r-cursor-1b/filter-expression-forms call #333: numeric 1 as a WHERE/Filter verdict passes (true).
        using (BoundExpression verdict = Bind("1"))
        {
            Assert.Equal(RowTest.Match, verdict.Test(EmptyRow.Instance));
        }

        // evidence/r-sort-3b/lg-ado-like (#20..#40): ExpressionContext.WithAnsi92Like(true) controls LIKE wildcard syntax.
        ExpressionContext ansiCtx = QueryContext.WithAnsi92Like(true);
        using (BoundExpression ansiPercent = BoundExpression.Compile("'abc' LIKE 'a%'", Schema, ansiCtx, out ExpressionFailure? f1)!)
        {
            Assert.Null(f1);
            Assert.True(ansiPercent.Evaluate(EmptyRow.Instance));
            Assert.Equal(-1, (short)ansiPercent.Value.Int64);
        }
        using (BoundExpression ansiStar = BoundExpression.Compile("'abc' LIKE 'a*'", Schema, ansiCtx, out ExpressionFailure? f2)!)
        {
            Assert.Null(f2);
            Assert.True(ansiStar.Evaluate(EmptyRow.Instance));
            Assert.Equal(0, (short)ansiStar.Value.Int64);
        }
    }

    [Fact]
    public void Wave95_vba_hex_literal_sets_full_clause_excerpt_while_concat_survives()
    {
        // evidence/r-wire/expr-literal-tags calls 279, 286, 290, 297, 301, 308:
        // VBA hex literals (&H...) fail 3077/3075 MissingOperator with FullClauseExcerpt=true.
        foreach (string expr in new[] { "&H7FFFFFFF", "TypeName(&H7FFFFFFF)", "&HFFFF", "&H80000000&", "TypeName(&H80000000&)" })
        {
            using ExpressionSyntax syn = ExpressionSyntax.ParseFragment(expr, 0, out _);
            Assert.NotNull(syn.Failure);
            Assert.Equal(3077, syn.Failure!.Number);
            Assert.Equal(ExpressionMessages.MissingOperator, syn.Failure.Message);
            Assert.True(syn.Failure.FullClauseExcerpt, expr);
        }

        // evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix calls 245 (&H), 252 (&HG), 259 (&O17), 280 (&B101):
        // leading '&' (unexpected operator symbol in primary position) also quotes the full clause expression.
        foreach (string leadingAmp in new[] { "&H", "&HG", "&O17", "&B101" })
        {
            using ExpressionSyntax syn = ExpressionSyntax.ParseFragment(leadingAmp, 0, out _);
            Assert.NotNull(syn.Failure);
            Assert.Equal(3077, syn.Failure!.Number);
            Assert.Equal(ExpressionMessages.MissingOperator, syn.Failure.Message);
            Assert.True(syn.Failure.FullClauseExcerpt, leadingAmp);
        }

        // Negative boundary (Gate 4 Major #3): unrecorded primary symbols (',', '!', '.') do not claim FullClauseExcerpt.
        foreach (string unrecorded in new[] { ", 1", "1 + , 2", "!1" })
        {
            using ExpressionSyntax syn = ExpressionSyntax.ParseFragment(unrecorded, 0, out _);
            Assert.NotNull(syn.Failure);
            Assert.Equal(3077, syn.Failure!.Number);
            Assert.False(syn.Failure.FullClauseExcerpt, unrecorded);
        }

        // Neighbour: binary '&' string concatenation with a right-hand identifier starting with H still parses as Concatenate.
        using ExpressionSyntax concat = ExpressionSyntax.Parse("'x'&H1");
        Assert.Null(concat.Failure);
        Assert.Equal(SyntaxKind.Binary, concat.Root!.Kind);
        Assert.Equal(ScalarOperation.Concatenate, concat.Root.Operation);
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
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }
}
