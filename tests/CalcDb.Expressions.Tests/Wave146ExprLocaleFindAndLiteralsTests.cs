using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 146 Track 2 expression parser, literal, operator, and <c>VarType</c>/<c>TypeName</c> tests
/// (<c>R-EXPR-1</c>, <c>W-06/restricted-scalar</c>) grounded in sealed ACE 16 records:
/// <list type="bullet">
///   <item><c>evidence/r-def-expr-sql/expr-literals-date-forms</c> (<c>0073d8d417.a1</c>).</item>
///   <item><c>evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix</c> (<c>4cbddc6477.a1</c>).</item>
///   <item><c>evidence/r-def-expr-sql/expr-operator-spellings</c> (<c>85baddffce.a1</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave146ExprLocaleFindAndLiteralsTests
{
    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033) : PortableTextCollation.For(1033));

    private sealed class EmptySchema : ExpressionSchema;

    private sealed class EmptyRow : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SingleSlotSchema(string name, VarType declared) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && name.Equals(node.Text, StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, declared, StaticType.Value, OperandOrigin.Field)
                : null;
    }

    private sealed class SingleSlotRow(NativeVariant value) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slot == 0 ? value : default;
    }

    [Theory]
    [InlineData("#2024-03-05 25:00# AS v", "#2024-03-05 25:00")]
    [InlineData("#2024-02-30# AS v", "#2024-02-30")]
    [InlineData("#2023-02-29# AS v", "#2023-02-29")]
    [InlineData("#24:00# AS v", "#24:00")]
    [InlineData("#March 5, 2024# AS v", "#March 5")]
    [InlineData("#Tuesday# AS v", "#Tuesday")]
    [InlineData("#9999-12-31 23:59:59.999# AS v", "#9999-12-31 23:59:59.999")]
    [InlineData("#10000-01-01# AS v", "#10000-01-01")]
    [InlineData("#2024-03-05T10:00# AS v", "#2024-03-05T10:00")]
    [InlineData("#2024-03-05 10:00:00.5# AS v", "#2024-03-05 10:00:00.5")]
    [InlineData("## AS v", "#")]
    [InlineData("#abc# AS v", "#abc")]
    [InlineData("#1# AS v", "#1")]
    [InlineData("#2024# AS v", "#2024")]
    public void Invalid_date_literals_set_exact_excerpt_before_closing_hash_or_comma(string sqlExpr, string expectedPrefix)
    {
        // evidence/r-def-expr-sql/expr-literals-date-forms calls 7, 14, 21, 63, 105, 119, 175, 182, 196, 203, 224, 231, 238, 245.
        using ExpressionSyntax syntax = ExpressionSyntax.ParseFragment(sqlExpr, 0, out _);
        Assert.NotNull(syntax.Failure);
        Assert.False(syntax.Failure!.IsNotModelled);
        Assert.Equal(3077, syntax.Failure.Number);
        Assert.Equal(ExpressionMessages.DateSyntax, syntax.Failure.Message);
        Assert.True(syntax.Failure.ExactExcerpt);
        Assert.Equal(expectedPrefix, sqlExpr[..syntax.Failure.Site]);
    }

    [Theory]
    [InlineData("1# AS v", ExpressionMessages.DateSyntax, "1#", true, false)]
    [InlineData("1.5# AS v", ExpressionMessages.DateSyntax, "1.5#", true, false)]
    [InlineData("1@ AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("1.5@ AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("1& AS v", ExpressionMessages.MissingOperator, "1&", true, false)]
    [InlineData("1.5& AS v", ExpressionMessages.MissingOperator, "1.5&", true, false)]
    [InlineData("1% AS v", ExpressionMessages.SyntaxError, null, false, true)]
    [InlineData("1.5% AS v", ExpressionMessages.SyntaxError, null, false, true)]
    [InlineData("5 % 3 AS v", ExpressionMessages.SyntaxError, null, false, true)]
    [InlineData("1_000 AS v", ExpressionMessages.SyntaxError, null, false, true)]
    [InlineData("1E AS v", ExpressionMessages.NumberSyntax, "1", true, false)]
    [InlineData("1E+ AS v", ExpressionMessages.NumberSyntax, "1E", true, false)]
    [InlineData("1 ^= 2 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("1 >< 2 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("1 =< 2 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("1 => 2 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("1 == 1 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("1 <=> 1 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("1 && 1 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("5 // 3 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("5 ** 2 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("&O17 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    [InlineData("&B101 AS v", ExpressionMessages.MissingOperator, null, false, true)]
    public void Numeric_suffixes_incomplete_exponents_and_bad_operators_report_recorded_errors(
        string sqlExpr,
        string expectedMessage,
        string? expectedPrefix,
        bool expectedExact,
        bool expectedFullClause)
    {
        // evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix & expr-operator-spellings.
        using ExpressionSyntax syntax = ExpressionSyntax.ParseFragment(sqlExpr, 0, out _);
        Assert.NotNull(syntax.Failure);
        Assert.False(syntax.Failure!.IsNotModelled);
        Assert.Equal(3077, syntax.Failure.Number);
        Assert.Equal(expectedMessage, syntax.Failure.Message);
        Assert.Equal(expectedFullClause, syntax.Failure.FullClauseExcerpt);
        if (expectedPrefix is not null)
        {
            Assert.Equal(expectedExact, syntax.Failure.ExactExcerpt);
            Assert.Equal(expectedPrefix, sqlExpr[..syntax.Failure.Site]);
        }
    }

    [Fact]
    public void Parameter_marker_at_sign_neighbours_match_r_q129()
    {
        // @p without allowForeignParameterMarkers stays NotModelled.ParameterMarker.
        using (ExpressionSyntax atP = ExpressionSyntax.ParseFragment("@p", 0, out _))
        {
            Assert.NotNull(atP.Failure);
            Assert.Equal("NotModelled.ParameterMarker", atP.Failure!.NotModelled);
        }

        // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (lx_at2_foo, lx_1atp):
        // @@IDENTITY and 1@p in SQL fragments fail syntax error (MissingOperator, fullClauseExcerpt).
        foreach (string expr in new[] { "@@IDENTITY", "1@p" })
        {
            using ExpressionSyntax syntax = ExpressionSyntax.ParseFragment(expr, 0, out _);
            Assert.NotNull(syntax.Failure);
            Assert.False(syntax.Failure!.IsNotModelled);
            Assert.Equal(ExpressionMessages.MissingOperator, syntax.Failure.Message);
            Assert.True(syntax.Failure.FullClauseExcerpt);
        }
    }

    [Theory]
    [InlineData("1.2.3")]
    [InlineData("1.2.2")]
    [InlineData("1..2")]
    public void Multi_dot_numeric_literals_stay_refused_outside_sql_fragments(string expr)
    {
        // Negative boundary: multi-dot numeric literals are probed only in SQL queries
        // (evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb);
        // non-SQL contexts (Find, ValidationRule, DefaultValue, CalculatedColumn) stay refused by name.
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(expr);
        Assert.NotNull(syntax.Failure);
        Assert.Equal("NotModelled.MultiDotNumericLiteral", syntax.Failure!.NotModelled);

        using BoundExpression? calc = BoundExpression.CompileCalculated(expr, new EmptySchema(), QueryContext, out ExpressionFailure? calcFail);
        Assert.Null(calc);
        Assert.NotNull(calcFail);
        Assert.Equal("NotModelled.MultiDotNumericLiteral", calcFail!.NotModelled);
    }

    [Theory]
    [InlineData("0.0.0")]
    [InlineData("1.2.3")]
    [InlineData("1.2.2")]
    [InlineData("1.1.1")]
    [InlineData("2.3.4")]
    [InlineData("5.6.7")]
    [InlineData("11.59.59")]
    [InlineData("011.059.059")]
    public void Sql_fragment_multi_dot_numeric_literals_in_range_evaluate_to_integer_zero(string expr)
    {
        // evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb (753b8196ea.a1 calls 13..37)
        // and evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix (4cbddc6477.a1 call 140).
        using ExpressionSyntax syntax = ExpressionSyntax.ParseFragment($"{expr} AS v", 0, out _);
        Assert.Null(syntax.Failure);
        using BoundExpression? bound = BoundExpression.Bind(syntax, new EmptySchema(), QueryContext, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(bound);
        Assert.True(bound!.Evaluate(new EmptyRow()));
        Assert.Equal(VarType.I2, (VarType)bound.Value.Vt);
        Assert.Equal((short)0, unchecked((short)bound.Value.Int64));
    }

    [Theory]
    [InlineData("12.0.0 AS v", "12.0.")]
    [InlineData("11.60.0 AS v", "11.60.")]
    [InlineData("11.59.60 AS v", "11.59.6")]
    [InlineData("-1.2.3 AS v", "-1.2.")]
    [InlineData("1.2.3E1 AS v", "1.2.3E")]
    [InlineData("1.2.3.4 AS v", "1.2.3.")]
    [InlineData("1..2 AS v", "1..")]
    [InlineData("1.2. AS v", "1.2")]
    [InlineData(".1.2 AS v", ".1.")]
    public void Sql_fragment_malformed_or_out_of_range_multi_dot_literals_report_exact_number_syntax_excerpts(
        string sqlExpr,
        string expectedExcerpt)
    {
        // evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb (753b8196ea.a1 calls 41..49).
        using ExpressionSyntax syntax = ExpressionSyntax.ParseFragment(sqlExpr, 0, out _);
        Assert.NotNull(syntax.Failure);
        Assert.False(syntax.Failure!.IsNotModelled);
        Assert.Equal(3077, syntax.Failure.Number);
        Assert.Equal(ExpressionMessages.NumberSyntax, syntax.Failure.Message);
        Assert.True(syntax.Failure.ExactExcerpt);
        Assert.Equal(expectedExcerpt, sqlExpr[..syntax.Failure.Site]);
    }

    [Theory]
    [InlineData("+1.2.3 AS v")]
    [InlineData("- 1.2.3 AS v")]
    [InlineData("--1.2.3 AS v")]
    [InlineData("+-1.2.3 AS v")]
    [InlineData("-+1.2.3 AS v")]
    [InlineData("1.2.3_0 AS v")]
    [InlineData("1.2.3# AS v")]
    [InlineData("1.2.3@ AS v")]
    [InlineData("1.2.3a AS v")]
    public void Sql_fragment_unprobed_unary_or_suffixed_multi_dot_literals_stay_refused_by_name(string sqlExpr)
    {
        // Negative boundary (Gate 4): only bare 3-segment literals and single adjacent '-1.2.3' are probed in 753b8196ea.a1;
        // other unary prefixes and trailing suffixes stay refused as NotModelled.MultiDotNumericLiteral.
        using ExpressionSyntax syntax = ExpressionSyntax.ParseFragment(sqlExpr, 0, out _);
        Assert.NotNull(syntax.Failure);
        Assert.Equal("NotModelled.MultiDotNumericLiteral", syntax.Failure!.NotModelled);
    }

    [Fact]
    public void In_list_admits_trailing_comma_and_refuses_empty_list()
    {
        // evidence/r-def-expr-sql/expr-operator-spellings (85baddffce.a1 calls 602, 609):
        // SQL query expressions accept a single-item trailing comma (1 In (1,) -> -1) and refuse empty In ().
        // Non-fragment contexts keep trailing comma refused so unrecorded Find/validation/default rules are not widened.
        using ExpressionSyntax okSyntax = ExpressionSyntax.ParseFragment("1 In (1,) AS v", 0, out _);
        Assert.Null(okSyntax.Failure);
        using BoundExpression? ok = BoundExpression.Bind(okSyntax, new EmptySchema(), QueryContext, out ExpressionFailure? fOk);
        Assert.Null(fOk);
        Assert.NotNull(ok);
        Assert.True(ok!.Evaluate(new EmptyRow()));
        Assert.Equal(VarType.I2, (VarType)ok.Value.Vt);
        Assert.Equal((short)-1, unchecked((short)ok.Value.Int64));

        using BoundExpression? nonFragment = BoundExpression.Compile("1 In (1,)", new EmptySchema(), QueryContext, out ExpressionFailure? fNonFrag);
        Assert.Null(nonFragment);
        Assert.NotNull(fNonFrag);
        Assert.Equal(3077, fNonFrag!.Number);

        using ExpressionSyntax emptyIn = ExpressionSyntax.ParseFragment("1 In () AS v", 0, out _);
        Assert.NotNull(emptyIn.Failure);
        Assert.Equal(ExpressionMessages.MissingOperator, emptyIn.Failure!.Message);
        Assert.Equal("1 In (", "1 In () AS v"[..emptyIn.Failure.Site]);
    }

    [Fact]
    public void Hex_byte_literal_reports_vartype_8_and_typename_string_while_non_literal_byte_array_stays_refused()
    {
        // evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix calls 287 (0xFF) and 294 (0x10).
        using BoundExpression? vtLit = BoundExpression.Compile("VarType(0xFF)", new EmptySchema(), QueryContext, out ExpressionFailure? f1);
        Assert.Null(f1);
        Assert.True(vtLit!.Evaluate(new EmptyRow()));
        Assert.Equal(8, unchecked((int)vtLit.Value.Int64));

        using BoundExpression? tnLit = BoundExpression.Compile("TypeName(0x10)", new EmptySchema(), QueryContext, out ExpressionFailure? f2);
        Assert.Null(f2);
        Assert.True(tnLit!.Evaluate(new EmptyRow()));
        Assert.Equal("String", Bstrs.Chars(tnLit.Value.Pointer).ToString());

        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (vt_CBin, vt_CLongBin, rs_p_bin_*, rs_p_lbin_*):
        // non-DATETIME2 VT_ARRAY|VT_UI1 values (Binary/LongBinary columns and parameters) report VarType = 8 and TypeName = "String".
        nint psa = SafeArrays.Create(VarType.UI1, (0, 1));
        *(byte*)SafeArrays.ElementPointer(psa, 0) = 0xFF;
        using OwnedVariant nonLiteralBytes = OwnedVariant.TakeArray(psa, VarType.UI1);
        var binSchema = new SingleSlotSchema("BinCol", VarType.Empty);
        var binRow = new SingleSlotRow(*nonLiteralBytes.Pointer);

        using BoundExpression? vtBin = BoundExpression.Compile("VarType(BinCol)", binSchema, QueryContext, out ExpressionFailure? f3);
        Assert.Null(f3);
        Assert.True(vtBin!.Evaluate(binRow), vtBin.LastFailure?.ToString());
        Assert.Equal(8, unchecked((int)vtBin.Value.Int64));

        using BoundExpression? tnBin = BoundExpression.Compile("TypeName(BinCol)", binSchema, QueryContext, out ExpressionFailure? f4);
        Assert.Null(f4);
        Assert.True(tnBin!.Evaluate(binRow), tnBin.LastFailure?.ToString());
        Assert.Equal("String", Bstrs.Chars(tnBin.Value.Pointer).ToString());
    }

    [Fact]
    public void Chained_like_reports_boolean_vartype_and_typename_while_not_like_reports_integer()
    {
        // evidence/r-def-expr-sql/expr-operator-spellings calls 210 ('a' Not Like 'b'), 217 (Not 'a' Like 'b'), 224 ('a' Like 'a' Like 'a').
        using BoundExpression? vtLike = BoundExpression.Compile("VarType('a' Like 'a' Like 'a')", new EmptySchema(), QueryContext, out _);
        Assert.True(vtLike!.Evaluate(new EmptyRow()));
        Assert.Equal(11, unchecked((int)vtLike.Value.Int64));

        using BoundExpression? tnLike = BoundExpression.Compile("TypeName('a' Like 'a' Like 'a')", new EmptySchema(), QueryContext, out _);
        Assert.True(tnLike!.Evaluate(new EmptyRow()));
        Assert.Equal("Boolean", Bstrs.Chars(tnLike.Value.Pointer).ToString());

        using BoundExpression? vtNotLike = BoundExpression.Compile("VarType('a' Not Like 'b')", new EmptySchema(), QueryContext, out _);
        Assert.True(vtNotLike!.Evaluate(new EmptyRow()));
        Assert.Equal(2, unchecked((int)vtNotLike.Value.Int64));

        using BoundExpression? tnNotLike = BoundExpression.Compile("TypeName(Not 'a' Like 'b')", new EmptySchema(), QueryContext, out _);
        Assert.True(tnNotLike!.Evaluate(new EmptyRow()));
        Assert.Equal("Integer", Bstrs.Chars(tnNotLike.Value.Pointer).ToString());
    }

    [Fact]
    public void Gate4_negative_boundaries_for_unterminated_hash_non_sql_at_and_multi_item_in_trailing_comma()
    {
        // Gate 4 Major #2: unterminated '#' before a later SELECT comma does NOT claim ExactExcerpt=true.
        using ExpressionSyntax unclosed = ExpressionSyntax.ParseFragment("#2024-03-05 AS a, 1 AS b", 0, out _);
        Assert.NotNull(unclosed.Failure);
        Assert.Equal(ExpressionMessages.DateSyntax, unclosed.Failure!.Message);
        Assert.False(unclosed.Failure.ExactExcerpt);

        // Gate 4 Major #2: unclosed '#' followed by a later valid date literal does NOT cut at the column separator comma.
        using ExpressionSyntax crossCol = ExpressionSyntax.ParseFragment("#2024-03-05 AS a, #2024-03-06# AS b", 0, out _);
        Assert.NotNull(crossCol.Failure);
        Assert.Equal(ExpressionMessages.DateSyntax, crossCol.Failure!.Message);
        Assert.NotEqual("#2024-03-05 AS a", "#2024-03-05 AS a, #2024-03-06# AS b"[..Math.Min(crossCol.Failure.Site, "#2024-03-05 AS a, #2024-03-06# AS b".Length)]);

        // Gate 4 Minor #6: non-SQL routes (Parse, e.g. Find/ValidationRule) keep 1@ as NotModelled.ParameterMarker
        // and refuse multi-item trailing-comma IN lists.
        using ExpressionSyntax nonSqlAt = ExpressionSyntax.Parse("1@");
        Assert.NotNull(nonSqlAt.Failure);
        Assert.Equal("NotModelled.ParameterMarker", nonSqlAt.Failure!.NotModelled);

        using ExpressionSyntax multiIn = ExpressionSyntax.ParseFragment("1 In (1, 2,) AS v", 0, out _);
        Assert.NotNull(multiIn.Failure);
        Assert.Equal(ExpressionMessages.ExtraParenthesis, multiIn.Failure!.Message);

        using ExpressionSyntax findTrailingIn = ExpressionSyntax.Parse("1 In (1,)");
        Assert.NotNull(findTrailingIn.Failure);
        Assert.Equal(ExpressionMessages.ExtraParenthesis, findTrailingIn.Failure!.Message);
    }
}
