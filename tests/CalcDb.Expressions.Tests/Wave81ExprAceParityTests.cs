using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 81 ACE 16 parity regression tests for <c>CalcDb.Expressions</c> (<c>W-06</c>, <c>R-EXPR-1</c>):
/// <list type="bullet">
///   <item><c>NoSuchFunc(1)</c> fails 3085 in Query and stays <c>NotModelled.Function</c> in Find
///     (<c>r-expr-1/bind-names-and-literals</c> <c>6d103e5942.a1</c> call 61).</item>
///   <item><c>InStrRev</c> evaluation, Null -&gt; 3464, invalid start -&gt; 5, binary/text compare modes,
///     and unrecorded compare-mode refusal (<c>r-expr-1/inv-string-functions</c> call 65-66,
///     <c>r-expr-1b/null-propagation-functions</c> calls 95, 99,
///     <c>r-expr-1b/info-result-vartype-numeric</c> calls 179-180,
///     <c>r-expr-1b/str-instr-compare-modes</c> calls 123-171).</item>
///   <item><c>Hex(B)</c> on non-negative stored BigInt (<c>VT_I8</c>) succeeds while negative <c>VT_I8</c>,
///     <c>Hex$</c>, and <c>Oct</c> stay <c>NotModelled.HexOctRange</c>
///     (<c>r-def-expr-sql/expr-bigint-stored-compare-convert</c> <c>014eddcefe.a1</c> call 186[0].1[1].2,
///     <c>r-fix-expr-sql/bigint-stored-compare-convert</c> <c>30231878df.a1</c> calls 320[0..1]).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave81ExprAceParityTests
{
    private sealed class EmptySchema : ExpressionSchema;

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();

        public CalcDb.Isam.IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => ScalarLiterals.Null;
    }

    private sealed class SingleSlotSchema(string name, VarType declared) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && name.Equals(node.Text, StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, declared, StaticType.Value)
                : null;
    }

    private sealed class SingleSlotRow(NativeVariant value) : IExpressionRow
    {
        public CalcDb.Isam.IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => value;
    }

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
    public void NoSuchFunc_fails_3085_in_query_and_stays_not_modelled_in_find()
    {
        // r-expr-1/bind-names-and-literals (6d103e5942.a1 call 61): SELECT NoSuchFunc(1) FROM One -> 3085.
        using (BoundExpression? q = BoundExpression.Compile("NoSuchFunc(1)", new EmptySchema(), QueryContext(), out ExpressionFailure? qf))
        {
            Assert.Null(q);
            Assert.NotNull(qf);
            Assert.False(qf!.IsNotModelled, qf.ToString());
            Assert.Equal(3085, qf.Number);
            Assert.Equal("Undefined function 'NoSuchFunc' in expression.", qf.Message);
        }

        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (FindFirst NoSuchFunc): fails 3072 "Unknown function name".
        using (BoundExpression? f = BoundExpression.Compile("NoSuchFunc(1)", new EmptySchema(), FindContext(), out ExpressionFailure? ff))
        {
            Assert.Null(f);
            Assert.NotNull(ff);
            Assert.False(ff!.IsNotModelled, ff.ToString());
            Assert.Equal(3072, ff.Number);
            Assert.Equal(ExpressionMessages.UnknownFunction, ff.Message);
        }
    }

    [Theory]
    [InlineData("InStrRev('abcabc', 'c')", 6)]
    [InlineData("InStrRev('abcabc', 'b', -1)", 5)]
    [InlineData("InStrRev('abcabc', 'b', 4)", 2)]
    [InlineData("InStrRev('abcabc', 'b', 2)", 2)]
    [InlineData("InStrRev('abcabc', 'b', 3)", 2)]
    [InlineData("InStrRev('abcabc', 'b', 7)", 0)]
    [InlineData("InStrRev('abcabc', '', 3)", 3)]
    [InlineData("InStrRev('', 'a')", 0)]
    [InlineData("InStrRev('ABC', 'b', -1, 0)", 0)]
    [InlineData("InStrRev('abc', 'b', 1.5)", 2)]
    public void InStrRev_binary_and_start_positions_match_ace_records(string exprText, int expected)
    {
        // r-expr-1/inv-string-functions (06b3fa298d.a1 call 65-66),
        // r-expr-1b/str-instr-compare-modes (42938c474d.a1 calls 123-168).
        using BoundExpression? expr = BoundExpression.Compile(exprText, new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.True(expr!.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I4, expr.Value.Vt);
        Assert.Equal(expected, (int)expr.Value.Int64);
    }

    [Fact]
    public void InStrRev_text_compare_and_vartype_typename_match_ace_records()
    {
        // r-expr-1b/str-instr-compare-modes (42938c474d.a1 call 159-160): InStrRev('ABC', 'b', -1, 1) -> 2.
        using (BoundExpression? expr = BoundExpression.Compile("InStrRev('ABC', 'b', -1, 1)", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(expr!.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I4, expr.Value.Vt);
            Assert.Equal(2, (int)expr.Value.Int64);
        }

        // r-expr-1b/info-result-vartype-numeric (2ca10df6b5.a1 call 179-180): VarType = 3, TypeName = "Long".
        using (BoundExpression? vt = BoundExpression.Compile("VarType(InStrRev('a', 'a'))", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(vt!.Evaluate(EmptyRow.Instance), vt.LastFailure?.ToString());
            Assert.Equal(3, (int)vt.Value.Int64);
        }
        using (BoundExpression? tn = BoundExpression.Compile("TypeName(InStrRev('a', 'a'))", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(tn!.Evaluate(EmptyRow.Instance), tn.LastFailure?.ToString());
            Assert.Equal("Long", Bstrs.Chars(tn.Value.Pointer).ToString());
        }
    }

    [Theory]
    [InlineData("InStrRev(Null, 'a')", 3464)]
    [InlineData("InStrRev('a', Null)", 3464)]
    [InlineData("InStrRev('abc', 'b', Null)", 3464)]
    [InlineData("InStrRev('abcabc', 'b', 0)", 5)]
    [InlineData("InStrRev('abc', 'b', -2)", 5)]
    public void InStrRev_null_and_invalid_start_errors_match_ace_records(string exprText, int expectedAceError)
    {
        // r-expr-1b/null-propagation-functions (b2d04aed9f.a1 calls 95, 99),
        // r-expr-1b/str-instr-compare-modes (42938c474d.a1 calls 139, 163, 171).
        using BoundExpression? expr = BoundExpression.Compile(exprText, new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.False(expr!.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.False(expr.LastFailure!.IsNotModelled, expr.LastFailure.ToString());
        Assert.Equal(expectedAceError, expr.LastFailure.Number);
    }

    [Fact]
    public void InStrRev_recorded_and_unrecorded_compare_modes_match_ace_records()
    {
        // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 71-72, 75, 79-80, 83):
        // omitted compare defaults to case-insensitive text compare; compare 2 and 3 succeed; compare -1 fails 5;
        // Null compare fails 3464; compare > 3 stays NotModelled.Scalar.TextCompareMode.
        foreach ((string sql, int expected) in new[]
        {
            ("InStrRev('AbCdeAbC', 'abc')", 6),
            ("InStrRev('AbCdeAbC', 'abc', -1, 2)", 6),
            ("InStrRev('AbC', 'abc', -1, 3)", 1),
        })
        {
            using BoundExpression? ok = BoundExpression.Compile(sql, new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.True(ok!.Evaluate(EmptyRow.Instance), ok.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I4, ok.Value.Vt);
            Assert.Equal(expected, (int)ok.Value.Int64);
        }

        foreach ((string sql, int aceErr) in new[]
        {
            ("InStrRev('AbC', 'abc', -1, -1)", 5),
            ("InStrRev('abc', 'a', -1, Null)", 3464),
        })
        {
            using BoundExpression? err = BoundExpression.Compile(sql, new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.False(err!.Evaluate(EmptyRow.Instance));
            Assert.Equal(aceErr, err.LastFailure!.Number);
        }

        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (ir_cmp4): compare = 4 uses text compare.
        using (BoundExpression? cmp4 = BoundExpression.Compile("InStrRev('ABC', 'b', -1, 4)", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(cmp4!.Evaluate(EmptyRow.Instance), cmp4.LastFailure?.ToString());
            Assert.Equal(2, (int)cmp4.Value.Int64);
        }
    }

    [Theory]
    [InlineData(long.MaxValue, "7FFFFFFFFFFFFFFF")]
    [InlineData(5L, "5")]
    [InlineData(0L, "0")]
    public void Hex_of_non_negative_bigint_matches_ace_records(long input, string expectedHex)
    {
        // r-def-expr-sql/expr-bigint-stored-compare-convert (014eddcefe.a1 call 186[0].1[1].2),
        // r-fix-expr-sql/bigint-stored-compare-convert (30231878df.a1 calls 320[0..1]).
        var schema = new SingleSlotSchema("B", VarType.I8);
        using BoundExpression? expr = BoundExpression.Compile("Hex(B)", schema, QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        var row = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = input });
        Assert.True(expr!.Evaluate(row), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Bstr, expr.Value.Vt);
        Assert.Equal(expectedHex, Bstrs.Chars(expr.Value.Pointer).ToString());
    }

    [Theory]
    [InlineData("Hex(B)", -1L)]
    [InlineData("Hex$(B)", 5L)]
    [InlineData("Oct(B)", 5L)]
    public void Hex_negative_and_HexDollar_and_Oct_of_bigint_stay_refused_by_name(string exprText, long input)
    {
        var schema = new SingleSlotSchema("B", VarType.I8);
        using BoundExpression? expr = BoundExpression.Compile(exprText, schema, QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        var row = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = input });
        Assert.False(expr!.Evaluate(row));
        Assert.Equal("NotModelled.HexOctRange", expr.LastFailure!.NotModelled);
    }
}
