using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 83 Track 1 expression, LIKE/ALIKE pattern, predicate truthiness, financial built-in, and field validation-rule
/// tests (W-06/W-07/R-EXPR-1):
/// <list type="bullet">
///   <item><c>r-expr-1/pat-01-wildcard-modes</c> (<c>8a80744779.a1</c> #7/#11/#35/#39): <c>LIKE</c> vs <c>ALIKE</c> wildcard modes; unrecorded <c>NOT ALIKE</c> and Find <c>ALIKE</c> stay refused.</item>
///   <item><c>r-expr-1/pat-02-bracket-classes</c> (<c>1040bfba7a.a1</c> #9..#85): bracket classes under both <c>LIKE</c> and <c>ALIKE</c>.</item>
///   <item><c>r-expr-1/pat-04-05-structural-diagnostics</c> (<c>7cb5b6d540.a1</c> #9..#41): lazy error 93 (<c>0x800A005D</c>) including after <c>*</c> / <c>%</c> wildcards.</item>
///   <item><c>r-expr-1/pat-10-13-character-boundaries</c> (<c>6a181bed64.a1</c> #9..#21): UTF-16 code-unit <c>?</c>/<c>_</c> and <c>#</c> digit boundaries under <c>LIKE</c> and <c>ALIKE</c>.</item>
///   <item><c>r-expr-1/d-predicate-consumers</c> (<c>cac6cb9e52.a1</c> #9..#129): <c>WHERE</c>, <c>IIf</c>, and <c>FindFirst</c> predicate truthiness for Decimal, text, and Null.</item>
///   <item><c>r-expr-1/inv-number-conversion-financial</c> (<c>723a60fdb5.a1</c> #21, #157..#201): <c>Sgn(Null)</c> returns Null and <c>FV/PV/NPer/Rate/DDB/SLN/SYD</c> match ACE 16.</item>
///   <item><c>r-expr-1/mut-validation-rules</c> (<c>9d6f3c59df.a1</c> #15..#205) &amp; <c>r-fix-expr-sql/validation-rule-literals</c> (<c>e7c3545cec.a1</c>): bare string literals reject non-Null LONG values (<c>RuleVerdict.Reject</c> / 3316) while admitting Null, and constant failing field rule <c>"1/0"</c> binds and returns <c>RuleVerdict.Failed</c> (3802) while constant succeeding 0-field rules stay <c>NotModelled.FieldRuleForm</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave83ExprLikeAndRulesTests
{
    private static ExpressionContext QueryContext(bool ansi92Like = false) => new(
        1033u,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033u) : PortableTextCollation.For(1033u),
        ansi92Like);

    private static ExpressionContext FindContext() => new(
        1033u,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Find,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033u) : PortableTextCollation.For(1033u));

    private static ColumnDescriptor MakeCol(string name, int ordinal, byte typeCode, int length, bool isFixed, int fixedOffset = 0, int varIdx = 0) => new()
    {
        Name = name,
        TypeCode = typeCode,
        PhysicalNumber = ordinal,
        VariableIndex = varIdx,
        ColumnId = ordinal,
        TypeInfo = 0,
        Flags = (byte)(isFixed ? 1 : 0),
        ExtendedFlags = 0,
        FixedOffset = fixedOffset,
        Length = length,
        IsFixed = isFixed,
    };

    private static TableDefinition SimpleTable() => new()
    {
        FirstPage = 2,
        Segments = [],
        RowCount = 0,
        TableType = 0x4E,
        MaxColumns = 3,
        VariableColumns = 1,
        ColumnCount = 3,
        LogicalIndexCount = 0,
        RealIndexCount = 0,
        OwnedMap = default,
        FreeMap = default,
        Columns =
        [
            MakeCol("ID", 0, NativeTypes.Long, 4, true, fixedOffset: 0),
            MakeCol("S", 1, NativeTypes.Text, 100, false, varIdx: 0),
            MakeCol("V", 2, NativeTypes.Long, 4, true, fixedOffset: 4),
        ],
    };

    private static (bool Ok, NativeVariant Value, ExpressionFailure? Failure) Eval(string expr, ExpressionSchema schema, IExpressionRow row, ExpressionContext? ctx = null)
    {
        using BoundExpression? bound = BoundExpression.Compile(expr, schema, ctx ?? QueryContext(), out ExpressionFailure? bf);
        if (bound is null)
        {
            return (false, default, bf);
        }
        if (!bound.Evaluate(row))
        {
            return (false, default, bound.LastFailure);
        }
        return (true, bound.Value, null);
    }

    [Fact]
    public void Alike_always_uses_Ansi92_wildcards_while_NotAlike_and_FindAlike_stay_refused()
    {
        // r-expr-1/pat-01-wildcard-modes (8a80744779.a1 #7, #11, #35, #39).
        var schema = new ExpressionSchema(SimpleTable());
        using OwnedVariant sQ = OwnedVariant.FromText("Q");
        using OwnedVariant sQStar = OwnedVariant.FromText("Q*");
        using OwnedVariant sQPct = OwnedVariant.FromText("Q%");
        using OwnedVariant sQ7 = OwnedVariant.FromText("Q7");
        using OwnedVariant sQStar7 = OwnedVariant.FromText("Q*7");
        using OwnedVariant sQ7Pct = OwnedVariant.FromText("Q7%");

        static short EvalBool(string expr, ExpressionSchema s, OwnedVariant text, bool ansi92 = false)
        {
            using BoundExpression? b = BoundExpression.Compile(expr, s, QueryContext(ansi92), out ExpressionFailure? bf);
            Assert.Null(bf);
            using var cur = new TextCursor(text);
            Assert.True(b!.Evaluate(new SingleTextRow(cur)), b.LastFailure?.ToString());
            return (short)b.Value.Int64;
        }

        // DAO default (ANSI-89) LIKE: '*' and '?' are wildcards, '%' and '_' are literal.
        Assert.Equal(-1, EvalBool("S LIKE 'Q*'", schema, sQ));
        Assert.Equal(-1, EvalBool("S LIKE 'Q*'", schema, sQ7));
        Assert.Equal(0, EvalBool("S LIKE 'Q%'", schema, sQ));
        Assert.Equal(-1, EvalBool("S LIKE 'Q%'", schema, sQPct));
        Assert.Equal(-1, EvalBool("S LIKE 'Q?'", schema, sQ7));
        Assert.Equal(0, EvalBool("S LIKE 'Q_'", schema, sQ7));

        // DAO ALIKE: always ANSI-92 ('%' and '_' wildcards, '*' and '?' literal).
        Assert.Equal(0, EvalBool("S ALIKE 'Q*'", schema, sQ));
        Assert.Equal(-1, EvalBool("S ALIKE 'Q*'", schema, sQStar));
        Assert.Equal(-1, EvalBool("S ALIKE 'Q%'", schema, sQ));
        Assert.Equal(-1, EvalBool("S ALIKE 'Q%'", schema, sQ7Pct));
        Assert.Equal(-1, EvalBool("S ALIKE 'Q*%'", schema, sQStar));
        Assert.Equal(-1, EvalBool("S ALIKE 'Q*%'", schema, sQStar7));
        Assert.Equal(0, EvalBool("S ALIKE 'Q*%'", schema, sQ7Pct));
        Assert.Equal(0, EvalBool("S ALIKE 'Q?'", schema, sQ7));
        Assert.Equal(-1, EvalBool("S ALIKE 'Q_'", schema, sQ7));

        // Unrecorded NOT ALIKE and Find ALIKE stay explicitly refused by name.
        using ExpressionSyntax notAlike = ExpressionSyntax.Parse("S NOT ALIKE 'Q%'");
        Assert.Equal("NotModelled.NotAlike", notAlike.Failure?.NotModelled);

        using BoundExpression? findAlike = BoundExpression.Compile("S ALIKE 'Q%'", schema, FindContext(), out ExpressionFailure? findFail);
        Assert.Null(findAlike);
        Assert.Equal("NotModelled.Alike", findFail?.NotModelled);
    }

    [Theory]
    [InlineData("S LIKE 'q*['", "x", false, null)]
    [InlineData("S LIKE 'q*['", "qx", false, 93)]
    [InlineData("S LIKE 'q*['", "q", false, null)]
    [InlineData("S LIKE 'q*['", "", false, null)]
    [InlineData("S LIKE 'q*['", "yq", false, null)]
    [InlineData("S LIKE 'q*['", "xqx", false, null)]
    [InlineData("S LIKE 'q*['", "qabc", false, 93)]
    [InlineData("S LIKE 'q*[C-A]'", "x", false, null)]
    [InlineData("S LIKE 'q*[C-A]'", "qx", false, 93)]
    [InlineData("S LIKE 'q*[C-A]'", "q", false, null)]
    [InlineData("S LIKE 'q*[C-A]'", "qabc", false, 93)]
    [InlineData("S ALIKE 'q%['", "x", false, null)]
    [InlineData("S ALIKE 'q%['", "qx", false, 93)]
    [InlineData("S ALIKE 'q%['", "q", false, null)]
    [InlineData("S ALIKE 'q%['", "qabc", false, 93)]
    [InlineData("S ALIKE 'q%[C-A]'", "x", false, null)]
    [InlineData("S ALIKE 'q%[C-A]'", "qx", false, 93)]
    [InlineData("S ALIKE 'q%[C-A]'", "q", false, null)]
    [InlineData("S ALIKE 'q%[C-A]'", "qabc", false, 93)]
    public void Malformed_pattern_after_star_or_percent_raises_93_lazily_matching_pat_04_05(string expr, string subject, bool expectedMatch, int? expectedError)
    {
        // r-expr-1/pat-04-05-structural-diagnostics (7cb5b6d540.a1 #17, #21, #25, #29).
        var schema = new ExpressionSchema(SimpleTable());
        using OwnedVariant text = OwnedVariant.FromText(subject);
        using BoundExpression? bound = BoundExpression.Compile(expr, schema, QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(bound);

        using var cur = new TextCursor(text);
        bool ok = bound!.Evaluate(new SingleTextRow(cur));
        if (expectedError is { } err)
        {
            Assert.False(ok);
            Assert.NotNull(bound.LastFailure);
            Assert.False(bound.LastFailure!.IsNotModelled);
            Assert.Equal(err, bound.LastFailure.Number);
        }
        else
        {
            Assert.True(ok, bound.LastFailure?.ToString());
            Assert.Equal(expectedMatch ? (short)-1 : (short)0, (short)bound.Value.Int64);
        }
    }

    [Theory]
    [InlineData("Null", RowTest.NoMatch)]
    [InlineData("0", RowTest.NoMatch)]
    [InlineData("1", RowTest.Match)]
    [InlineData("-1", RowTest.Match)]
    [InlineData("2", RowTest.Match)]
    [InlineData("2.5", RowTest.Match)]
    [InlineData("''", RowTest.Match)]
    [InlineData("'1'", RowTest.Match)]
    [InlineData("'0'", RowTest.NoMatch)]
    [InlineData("'q'", RowTest.Match)]
    [InlineData("'True'", RowTest.Match)]
    public void Predicate_truthiness_in_WHERE_matches_d_predicate_consumers(string expr, RowTest expected)
    {
        // r-expr-1/d-predicate-consumers (cac6cb9e52.a1 #9, #17, #25, #33, #41, #49, #57, #65, #73, #81, #89).
        var schema = new ExpressionSchema(SimpleTable());
        using BoundExpression? bound = BoundExpression.Compile(expr, schema, QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.Equal(expected, bound!.Test(EmptyExpressionRow.Instance));
    }

    [Fact]
    public void Predicate_unrecorded_False_string_stays_refused_and_FindFirst_still_rejects_nonBoolean_3001()
    {
        // r-expr-1/d-predicate-consumers (#106..#128): FindFirst admits Null, rejects 0/1/-1/2/2.5/''/'1'/'0'/'q'/'True' with 3001, CVErr(5) with 3072.
        var schema = new ExpressionSchema(SimpleTable());
        using BoundExpression? falseStr = BoundExpression.Compile("'False'", schema, QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.Equal(RowTest.Failed, falseStr!.Test(EmptyExpressionRow.Instance));
        Assert.Equal("NotModelled.PredicateValue", falseStr.LastFailure?.NotModelled);

        using FindCriteria? nullFind = FindCriteria.Bind("Null", schema, FindContext(), out ExpressionFailure? nf);
        Assert.Null(nf);
        Assert.NotNull(nullFind);

        foreach (string nonBool in new[] { "0", "1", "-1", "2", "2.5", "''", "'1'", "'0'", "'q'", "'True'" })
        {
            using FindCriteria? fc = FindCriteria.Bind(nonBool, schema, FindContext(), out ExpressionFailure? ff);
            Assert.Null(fc);
            Assert.Equal(3001, ff?.Number);
        }

        using FindCriteria? cverr = FindCriteria.Bind("CVErr(5)", schema, FindContext(), out ExpressionFailure? cf);
        Assert.Null(cverr);
        Assert.Equal(3072, cf?.Number);
    }

    [Fact]
    public void Sgn_Null_and_financial_builtins_match_inv_number_conversion_financial()
    {
        // r-expr-1/inv-number-conversion-financial (723a60fdb5.a1 #21, #157..#201).
        var schema = new ExpressionSchema(SimpleTable());

        var sgnNull = Eval("Sgn(Null)", schema, EmptyExpressionRow.Instance);
        Assert.True(sgnNull.Ok, sgnNull.Failure?.ToString());
        Assert.Equal((ushort)VarType.Null, sgnNull.Value.Vt);

        Assert.Equal(1268.2503013196979, Eval("FV(0.01, 12, -100)", schema, EmptyExpressionRow.Instance).Value.Double, 12);
        Assert.Equal(1125.5077473484637, Eval("PV(0.01, 12, -100)", schema, EmptyExpressionRow.Instance).Value.Double, 12);
        Assert.Equal(10.588644459423275, Eval("NPer(0.01, -100, 1000)", schema, EmptyExpressionRow.Instance).Value.Double, 12);
        Assert.Equal(0.02922854076913396, Eval("Rate(12, -100, 1000)", schema, EmptyExpressionRow.Instance).Value.Double, 12);
        Assert.Equal(400.0, Eval("DDB(1000, 100, 5, 1)", schema, EmptyExpressionRow.Instance).Value.Double, 12);
        Assert.Equal(180.0, Eval("SLN(1000, 100, 5)", schema, EmptyExpressionRow.Instance).Value.Double, 12);
        Assert.Equal(300.0, Eval("SYD(1000, 100, 5, 1)", schema, EmptyExpressionRow.Instance).Value.Double, 12);

        // #177 NPer(0, 0, 1000) and #185 Rate(1, 0, 0) fail 5 (Invalid procedure call).
        var nperErr = Eval("NPer(0, 0, 1000)", schema, EmptyExpressionRow.Instance);
        Assert.False(nperErr.Ok);
        Assert.Equal(5, nperErr.Failure?.Number);

        var rateErr = Eval("Rate(1, 0, 0)", schema, EmptyExpressionRow.Instance);
        Assert.False(rateErr.Ok);
        Assert.Equal(5, rateErr.Failure?.Number);

        // Scale-invariant Rate convergence (Gate 4): large cash flows converge to the same rate.
        Assert.Equal(0.02922854076913396, Eval("Rate(12, -100000000000, 1000000000000)", schema, EmptyExpressionRow.Instance).Value.Double, 12);

        // Too-few arguments on SLN/SYD fail eval-time AceError.ArgumentCountMismatch (101, matching Pmt/IPmt/PPmt).
        var slnShort = Eval("SLN(1000, 100)", schema, EmptyExpressionRow.Instance);
        Assert.False(slnShort.Ok);
        Assert.Equal(AceError.ArgumentCountMismatch, slnShort.Failure?.Number);
        var sydShort = Eval("SYD(1000, 100, 5)", schema, EmptyExpressionRow.Instance);
        Assert.False(sydShort.Ok);
        Assert.Equal(AceError.ArgumentCountMismatch, sydShort.Failure?.Number);

        // ALIKE outside SQL query (ValidationRule, DefaultValue) stays refused NotModelled.Alike.
        var binder = new ExpressionRuleBinder(QueryContext());
        Assert.Null(binder.BindFieldRule(SimpleTable(), SimpleTable().Columns[1], "ALIKE 'Q%'", out string? ruleAlikeNa));
        Assert.StartsWith("NotModelled.Alike", ruleAlikeNa, StringComparison.Ordinal);

        // Unrecorded WHERE predicate zero-spelling ('0.0') and Double (1.5e0) stay refused NotModelled.PredicateValue.
        using (BoundExpression? z0 = BoundExpression.Compile("'0.0'", schema, QueryContext(), out _))
        {
            Assert.Equal(RowTest.Failed, z0!.Test(EmptyExpressionRow.Instance));
            Assert.StartsWith("NotModelled.PredicateValue", z0.LastFailure?.ToString(), StringComparison.Ordinal);
        }
        using (BoundExpression? dbl = BoundExpression.Compile("CDbl(1.5)", schema, QueryContext(), out _))
        {
            Assert.Equal(RowTest.Failed, dbl!.Test(EmptyExpressionRow.Instance));
            Assert.StartsWith("NotModelled.PredicateValue", dbl.LastFailure?.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Field_validation_rules_for_bare_string_literals_and_constant_1_div_0_match_mut_validation_rules()
    {
        // r-expr-1/mut-validation-rules (9d6f3c59df.a1 #75..#205) and r-fix-expr-sql/validation-rule-literals (e7c3545cec.a1).
        TableDefinition table = SimpleTable();
        ColumnDescriptor vCol = table.Columns[2]; // V LONG
        var binder = new ExpressionRuleBinder(QueryContext());

        // Bare string literals on LONG column V reject non-Null values with RuleVerdict.Reject (3316/3317) and admit Null.
        foreach (string ruleText in new[] { "''", "'1'", "'q'" })
        {
            using IMutationRule? rule = binder.BindFieldRule(table, vCol, ruleText, out string? notAdmitted);
            Assert.Null(notAdmitted);
            Assert.NotNull(rule);
            Assert.Equal(RuleVerdict.Reject, rule!.Evaluate(new LongFieldCursor(vCol, 5)).Verdict);
            Assert.Equal(RuleVerdict.Reject, rule.Evaluate(new LongFieldCursor(vCol, 0)).Verdict);
            Assert.Equal(RuleVerdict.Admit, rule.Evaluate(new LongFieldCursor(vCol, null)).Verdict);
        }

        // Constant failing rule "1/0" binds and fails evaluation with RuleVerdict.Failed (3802).
        using (IMutationRule? div0 = binder.BindFieldRule(table, vCol, "1/0", out string? div0Na))
        {
            Assert.Null(div0Na);
            Assert.NotNull(div0);
            Assert.Equal(RuleVerdict.Failed, div0!.Evaluate(new LongFieldCursor(vCol, 5)).Verdict);
        }

        // Unrecorded constant succeeding 0-field rule "1 < 2" stays refused as NotModelled.FieldRuleForm (qualified.md EXPR-MUTATION Open).
        using (IMutationRule? constOk = binder.BindFieldRule(table, vCol, "1 < 2", out string? constNa))
        {
            Assert.Null(constNa);
            Assert.NotNull(constOk);
            RuleResult res = constOk!.Evaluate(new LongFieldCursor(vCol, 5));
            Assert.Equal(RuleVerdict.NotModelled, res.Verdict);
            Assert.StartsWith("NotModelled.FieldRuleForm", res.Detail, StringComparison.Ordinal);
        }
    }

    private sealed class EmptyExpressionRow : IExpressionRow
    {
        public static readonly EmptyExpressionRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SingleTextRow(IRecordCursor cursor) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => cursor;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class TextCursor(OwnedVariant text) : StubCursor
    {
        public override FieldResult Read(ColumnDescriptor column) =>
            new(new NativeValue(NativeKind.Text) { Text = new string(Bstrs.Chars(text.Pointer->Pointer)) }, null);
    }

    private sealed class LongFieldCursor(ColumnDescriptor target, int? value) : StubCursor
    {
        public override FieldResult Read(ColumnDescriptor column)
        {
            if (column.Ordinal != target.Ordinal || value is null)
            {
                return new FieldResult(NativeValue.Null, null);
            }
            return new FieldResult(new NativeValue(NativeKind.Long) { Integer = value.Value, Bits = (uint)value.Value }, null);
        }
    }

    private abstract class StubCursor : IRecordCursor
    {
        public TableDefinition Table => SimpleTable();
        public bool HasCurrent => true;
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public MoveOutcome MoveFirst() => MoveOutcome.Moved;
        public MoveOutcome MoveLast() => MoveOutcome.Moved;
        public MoveOutcome MoveNext() => MoveOutcome.Moved;
        public MoveOutcome MovePrevious() => MoveOutcome.Moved;
        public MoveOutcome Move(long rows) => MoveOutcome.Moved;
        public byte[]? GetBookmark(out CursorFailure? failure) { failure = null; return null; }
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => null;
        public abstract FieldResult Read(ColumnDescriptor column);
        public TextFieldRead ReadText(ColumnDescriptor column) => new(Read(column));
        public void Dispose() { }
    }
}
