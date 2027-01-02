using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 82 ACE 16 parity regression tests for <c>CalcDb.Expressions</c> (<c>W-06</c>, <c>R-EXPR-1</c>):
/// <list type="bullet">
///   <item>Compare mode <c>3</c> (text compare) across <c>InStr</c>, <c>Replace</c>, and <c>StrComp</c>
///     (<c>r-expr-1b/str-instr-compare-modes</c> call 19, <c>r-expr-1b/str-replace-args</c> call 43,
///     <c>r-expr-1b/str-strcomp-and-text-operators</c> call 71, <c>r-expr-1/pat-15-strcomp-selector</c> call 29),
///     with unrecorded compare modes (<c>&gt; 3</c>) kept refused as <c>NotModelled.Scalar.TextCompareMode</c>.</item>
///   <item><c>String(n, code)</c> with low byte &gt;= 128 under ACP 1252
///     (<c>r-expr-1b/str-trim-space-string</c> calls 135, 147).</item>
///   <item>2-arg <c>Mid(nonNullText, Null)</c> failing 3464
///     (<c>r-expr-1/a-optional-arguments</c> call 45).</item>
///   <item><c>Asc(s)</c> non-ASCII Windows CP-1252 best-fit and <c>'?'</c> (63) fallback
///     (<c>r-def-expr-sql/str-stored-length-and-codes</c> call 14).</item>
///   <item><c>Val(x)</c> extended forms: leading <c>+</c>, unsigned <c>&amp;H</c>/<c>&amp;O</c> radix forms,
///     numeric and Date inputs, and Double overflow -&gt; 6 (<c>r-expr-1b/conv-val-forms</c> calls 7..139).</item>
///   <item><c>DateSerial(y, m, d)</c> two-digit years <c>0..99</c>, <c>year = -1</c> -&gt; 1999,
///     and out-of-range dates failing 5 (<c>r-expr-1b/date-serial-edges</c> calls 7..199).</item>
///   <item><c>Sqr</c>/<c>Exp</c>/<c>Log</c>/<c>Atn</c> parity and honest refusal of <c>Sin</c>/<c>Cos</c>/<c>Tan</c>
///     (<c>r-expr-1b/num-sqr-exp-log-trig</c> calls 7..195).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave82ExprAceParityTests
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

    private static ExpressionContext QueryContext(uint lcid = 7177) =>
        new(
            lcid,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Query,
            OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid));

    private static BoundExpression Bind(string exprText, ExpressionContext? ctx = null, ExpressionSchema? schema = null)
    {
        BoundExpression? bound = BoundExpression.Compile(exprText, schema ?? new EmptySchema(), ctx ?? QueryContext(), out ExpressionFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(bound);
        return bound;
    }

    [Fact]
    public void Compare_mode_3_uses_text_compare_across_InStr_Replace_and_StrComp()
    {
        // r-expr-1b/str-instr-compare-modes call 19, r-expr-1b/str-replace-args call 43,
        // r-expr-1b/str-strcomp-and-text-operators call 71, r-expr-1/pat-15-strcomp-selector call 29.
        ExpressionContext ctx = QueryContext();
        if (ctx.TextOrder is null)
        {
            return;
        }

        using BoundExpression instr3 = Bind("InStr(1, 'ABC', 'b', 3)", ctx);
        Assert.True(instr3.Evaluate(EmptyRow.Instance), instr3.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I4, instr3.Value.Vt);
        Assert.Equal(2, (int)instr3.Value.Int64);

        using BoundExpression repl3 = Bind("Replace('aaa', 'a', 'b', 1, -1, 3)", ctx);
        Assert.True(repl3.Evaluate(EmptyRow.Instance), repl3.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Bstr, repl3.Value.Vt);
        Assert.Equal("bbb", Bstrs.Chars(repl3.Value.Pointer).ToString());

        using BoundExpression scAb3 = Bind("StrComp('a', 'b', 3)", ctx);
        Assert.True(scAb3.Evaluate(EmptyRow.Instance), scAb3.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, scAb3.Value.Vt);
        Assert.Equal((short)-1, (short)scAb3.Value.Int64);

        using BoundExpression scAa3 = Bind("StrComp('a', 'A', 3)", ctx);
        Assert.True(scAa3.Evaluate(EmptyRow.Instance), scAa3.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, scAa3.Value.Vt);
        Assert.Equal((short)0, (short)scAa3.Value.Int64);

        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (is_cmp4, rp_cmp4):
        // compare = 4 uses text compare in InStr and Replace; StrComp(..., 4) stays NotModelled.Scalar.TextCompareMode.
        using (BoundExpression is4 = Bind("InStr(1, 'ABC', 'b', 4)", ctx))
        {
            Assert.True(is4.Evaluate(EmptyRow.Instance), is4.LastFailure?.ToString());
            Assert.Equal(2, (int)is4.Value.Int64);
        }
        using (BoundExpression rp4 = Bind("Replace('AaA', 'a', 'b', 1, -1, 4)", ctx))
        {
            Assert.True(rp4.Evaluate(EmptyRow.Instance), rp4.LastFailure?.ToString());
            Assert.Equal("bbb", Bstrs.Chars(rp4.Value.Pointer).ToString());
        }
        using (BoundExpression refused = Bind("StrComp('a', 'b', 4)", ctx))
        {
            Assert.False(refused.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.Scalar.TextCompareMode", refused.LastFailure?.NotModelled);
        }
    }

    [Theory]
    // r-expr-1b/str-trim-space-string calls 107, 111, 131, 135, 147
    [InlineData("String(3, 256)", "\u0000\u0000\u0000")]
    [InlineData("String(3, 65.5)", "BBB")]
    [InlineData("String(3, 0)", "\u0000\u0000\u0000")]
    [InlineData("String(3, -1)", "ÿÿÿ")]
    [InlineData("String(3, True)", "ÿÿÿ")]
    public void String_cp1252_and_low_byte_matches_str_trim_space_string(string exprText, string expected)
    {
        using BoundExpression expr = Bind(exprText);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Bstr, expr.Value.Vt);
        Assert.Equal(expected, Bstrs.Chars(expr.Value.Pointer).ToString());
    }

    [Fact]
    public void Mid_two_arg_null_start_fails_3464_while_unrecorded_neighbours_stay_open()
    {
        // r-expr-1/a-optional-arguments calls 37, 41, 45, 57, 77
        using BoundExpression midNullStart = Bind("Mid('abcd', Null)");
        Assert.False(midNullStart.Evaluate(EmptyRow.Instance));
        Assert.False(midNullStart.LastFailure!.IsNotModelled);
        Assert.Equal(3464, midNullStart.LastFailure.Number);

        using BoundExpression midNullLen = Bind("Mid('abcd', 2, Null)");
        Assert.False(midNullLen.Evaluate(EmptyRow.Instance));
        Assert.Equal(94, midNullLen.LastFailure!.Number);

        using BoundExpression instrNullStart = Bind("InStr(Null, 'abcd', 'c')");
        Assert.False(instrNullStart.Evaluate(EmptyRow.Instance));
        Assert.Equal(94, instrNullStart.LastFailure!.Number);

        using BoundExpression roundNullDigits = Bind("Round(2.5, Null)");
        Assert.False(roundNullDigits.Evaluate(EmptyRow.Instance));
        Assert.Equal(3464, roundNullDigits.LastFailure!.Number);

        // evidence/r-q96-ready-gate/calcvba-vba-string-date-array-and-error-edges-accdb (71c347521d.a1 call 112):
        // 3-arg Mid('abcd', Null, 1) -> 3464.
        using BoundExpression mid3NullStart = Bind("Mid('abcd', Null, 1)");
        Assert.False(mid3NullStart.Evaluate(EmptyRow.Instance));
        Assert.Equal(3464, mid3NullStart.LastFailure!.Number);

        // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_mid_nn, na_mid_ann, na_mid_numn):
        // Mid(Null, Null), Mid('abcd', Null, Null), and Mid(123, Null) all fail ACE 3464.
        foreach (string nullStartExpr in new[] { "Mid(Null, Null)", "Mid('abcd', Null, Null)", "Mid(123, Null)" })
        {
            using BoundExpression failed = Bind(nullStartExpr);
            Assert.False(failed.Evaluate(EmptyRow.Instance));
            Assert.False(failed.LastFailure!.IsNotModelled);
            Assert.Equal(3464, failed.LastFailure.Number);
        }
    }

    [Theory]
    // r-def-expr-sql/str-stored-length-and-codes call 14 (15[0..33].1[1].2): CP-1252 best-fit and '?' (63) fallback.
    [InlineData(0xD800, 0x0000, 63)] // ID 6: lone high surrogate
    [InlineData(0xDC00, 0x0000, 63)] // ID 7: lone low surrogate
    [InlineData(0xD834, 0xDD1E, 63)] // ID 8: surrogate pair
    [InlineData(0xFFFE, 0x0000, 63)] // ID 10: noncharacter
    [InlineData(0x00DF, 0x0000, 223)] // ID 14: sharp s
    [InlineData(0x00E9, 0x0000, 233)] // ID 17: e-acute
    [InlineData(0x00A0, 0x0000, 160)] // ID 18: NBSP
    [InlineData(0x200B, 0x0000, 63)]  // ID 20: ZWSP
    [InlineData(0x00AD, 0x0000, 173)] // ID 21: soft hyphen
    [InlineData(0xFF21, 0x0000, 65)]  // ID 22: fullwidth A -> 'A'
    [InlineData(0x00C5, 0x0000, 197)] // ID 26: A-ring
    [InlineData(0x212B, 0x0000, 197)] // ID 27: Angstrom -> 'Å'
    [InlineData(0x0130, 0x0000, 73)]  // ID 28: Latin capital I with dot above -> 'I'
    [InlineData(0x0131, 0x0000, 105)] // ID 31: Latin small dotless i -> 'i'
    [InlineData(0x30A2, 0x0000, 63)]  // ID 32: Katakana A
    [InlineData(0x3042, 0x0000, 63)]  // ID 33: Hiragana A
    [InlineData(0xDC00, 0xD800, 63)]  // ID 34: reversed surrogate pair
    public void Asc_cp1252_best_fit_and_fallback_matches_str_stored_length_and_codes(ushort u0, ushort u1, short expected)
    {
        string text = u1 == 0 ? new string((char)u0, 1) : new string([(char)u0, (char)u1]);
        var schema = new SingleSlotSchema("T", VarType.Bstr);
        using BoundExpression expr = Bind("Asc(T)", QueryContext(7177), schema);
        nint bstr = Bstrs.FromUnits(text.Length, text, static (dst, src) => src.AsSpan().CopyTo(dst));
        try
        {
            var row = new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr });
            Assert.True(expr.Evaluate(row), expr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I2, expr.Value.Vt);
            Assert.Equal(expected, (short)expr.Value.Int64);
        }
        finally
        {
            Bstrs.Free(bstr);
        }
    }

    [Theory]
    // r-expr-1b/conv-val-forms calls 7..139
    [InlineData("Val('12abc')", 12.0)]
    [InlineData("Val(' 12')", 12.0)]
    [InlineData("Val('1 2')", 12.0)]
    [InlineData("Val('1,5')", 1.0)]
    [InlineData("Val('.5')", 0.5)]
    [InlineData("Val('-.5')", -0.5)]
    [InlineData("Val('+5')", 5.0)]
    [InlineData("Val('1e')", 1.0)]
    [InlineData("Val('1e+')", 1.0)]
    [InlineData("Val('1d3')", 1000.0)]
    [InlineData("Val('&HFF')", 255.0)]
    [InlineData("Val('&HFFFF')", -1.0)]
    [InlineData("Val('&H8000')", -32768.0)]
    [InlineData("Val('&H7FFF')", 32767.0)]
    [InlineData("Val('&HFFFFFFFF')", -1.0)]
    [InlineData("Val('&O17')", 15.0)]
    [InlineData("Val('&O177777')", -1.0)]
    [InlineData("Val('&H')", 0.0)]
    [InlineData("Val('')", 0.0)]
    [InlineData("Val(12)", 12.0)]
    [InlineData("Val(1.5)", 1.5)]
    [InlineData("Val('1.2.3')", 1.2)]
    [InlineData("Val(' - 5')", -5.0)]
    [InlineData("Val('0x10')", 0.0)]
    [InlineData("Val('１２')", 0.0)]
    [InlineData("Val('1' & Chr(9) & '2')", 12.0)]
    [InlineData("Val('$5')", 0.0)]
    [InlineData("Val(True)", -1.0)]
    [InlineData("Val('True')", 0.0)]
    [InlineData("Val(#2024-03-05#)", 2024.0)]
    [InlineData("Val('&H1G')", 1.0)]
    [InlineData("Val('1e5x')", 100000.0)]
    public void Val_forms_match_conv_val_forms_record(string exprText, double expected)
    {
        using BoundExpression expr = Bind(exprText, QueryContext(7177));
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.R8, expr.Value.Vt);
        Assert.Equal(expected, expr.Value.Double);
    }

    [Fact]
    public void Val_errors_and_unrecorded_neighbours()
    {
        // r-expr-1b/conv-val-forms calls 83 (Null -> 3464) and 119 ('1E400' -> 6 Overflow).
        using BoundExpression nullVal = Bind("Val(Null)");
        Assert.False(nullVal.Evaluate(EmptyRow.Instance));
        Assert.Equal(3464, nullVal.LastFailure!.Number);

        using BoundExpression overflowVal = Bind("Val('1E400')");
        Assert.False(overflowVal.Evaluate(EmptyRow.Instance));
        Assert.Equal(6, overflowVal.LastFailure!.Number);

        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 139, 149, 154, 164):
        // >32-bit hex/octal, '-&HFF', and non-H/O '&X...' return 0.0.
        foreach (string zeroExpr in new[]
        {
            "Val('&H100000000')",
            "Val('&O40000000000')",
            "Val('-&HFF')",
            "Val('&X1')",
        })
        {
            using BoundExpression zero = Bind(zeroExpr);
            Assert.True(zero.Evaluate(EmptyRow.Instance), zero.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.R8, zero.Value.Vt);
            Assert.Equal(0.0, zero.Value.Double);
        }

        // Unrecorded Val neighbours stay NotModelled.Scalar.ValForm.
        foreach (string openExpr in new[]
        {
            "Val('+&HFF')",
            "Val('&H0000000010000')",
            "Val('&O200000')",
            "Val('&H8000&')",
            "Val(CDbl(1.5))",
        })
        {
            using BoundExpression open = Bind(openExpr);
            Assert.False(open.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.Scalar.ValForm", open.LastFailure?.NotModelled);
        }
    }

    [Theory]
    // r-expr-1b/date-serial-edges calls 7..195
    [InlineData("DateSerial(2024, 0, 0)", 45260.0)]
    [InlineData("DateSerial(2024, 1, 0)", 45291.0)]
    [InlineData("DateSerial(2024, 3, 0)", 45351.0)]
    [InlineData("DateSerial(2024, -1, 1)", 45231.0)]
    [InlineData("DateSerial(2024, 1, -30)", 45261.0)]
    [InlineData("DateSerial(2024, 14, 32)", 45720.0)]
    [InlineData("DateSerial(0, 1, 1)", 36526.0)]
    [InlineData("DateSerial(29, 1, 1)", 47119.0)]
    [InlineData("DateSerial(30, 1, 1)", 47484.0)]
    [InlineData("DateSerial(99, 12, 31)", 36525.0)]
    [InlineData("DateSerial(100, 1, 1)", -657434.0)]
    [InlineData("DateSerial(1899, 12, 30)", 0.0)]
    [InlineData("DateSerial(1899, 12, 29)", -1.0)]
    [InlineData("DateSerial(1900, 2, 29)", 61.0)]
    [InlineData("DateSerial(1900, 1, 0)", 1.0)]
    [InlineData("DateSerial(9999, 12, 31)", 2958465.0)]
    [InlineData("DateSerial(1, 1, 1)", 36892.0)]
    [InlineData("DateSerial(2024.5, 1.5, 1.5)", 45324.0)]
    [InlineData("DateSerial(2024, 2, 29.5)", 45352.0)]
    [InlineData("DateSerial(-1, 1, 1)", 36161.0)]
    [InlineData("DateSerial('2024', '2', '3')", 45325.0)]
    [InlineData("DateSerial(CByte(24), 1, 1)", 45292.0)]
    public void DateSerial_edges_match_date_serial_edges_record(string exprText, double expectedSerial)
    {
        using BoundExpression expr = Bind(exprText, QueryContext(7177));
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Date, expr.Value.Vt);
        Assert.Equal(expectedSerial, expr.Value.Double);
    }

    [Fact]
    public void DateSerial_bounds_and_unrecorded_negative_years()
    {
        // r-expr-1b/date-serial-edges calls 71, 91, 99, 107, 111
        foreach ((string exprText, int expectedError) in new[]
        {
            ("DateSerial(9999, 12, 32)", 5),
            ("DateSerial(100, 1, -1)", 5),
            ("DateSerial(32768, 1, 1)", 6),
            ("DateSerial(2024, 'x', 1)", 3464),
            ("DateSerial(2024, 1, 2147483648)", 6),
        })
        {
            using BoundExpression expr = Bind(exprText);
            Assert.False(expr.Evaluate(EmptyRow.Instance));
            Assert.False(expr.LastFailure!.IsNotModelled);
            Assert.Equal(expectedError, expr.LastFailure.Number);
        }

        // Negative years < -1 have no deciding record and stay NotModelled.Scalar.DateOutOfRange.
        using BoundExpression neg2 = Bind("DateSerial(-2, 1, 1)");
        Assert.False(neg2.Evaluate(EmptyRow.Instance));
        Assert.Equal("NotModelled.Scalar.DateOutOfRange", neg2.LastFailure?.NotModelled);

        // Unbisected two-digit years 31..98 and non-Gregorian / unrecognized LCIDs stay NotModelled.Scalar.TwoDigitYear.
        using BoundExpression unbisected50 = Bind("DateSerial(50, 1, 1)");
        Assert.False(unbisected50.Evaluate(EmptyRow.Instance));
        Assert.Equal("NotModelled.Scalar.TwoDigitYear", unbisected50.LastFailure?.NotModelled);

        using BoundExpression badLcid = Bind("DateSerial(29, 1, 1)", QueryContext(0x7FFFFFFEu));
        Assert.False(badLcid.Evaluate(EmptyRow.Instance));
        Assert.Equal("NotModelled.Scalar.TwoDigitYear", badLcid.LastFailure?.NotModelled);
    }

    [Fact]
    public void Trig_functions_and_Atn_match_num_sqr_exp_log_trig_exact_bits()
    {
        // evidence/r-expr-1b/num-sqr-exp-log-trig (d02a976b9a.a1 calls 87, 95, 99, 107) and
        // evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb (3a5e4a1b37.a1):
        // Sin/Cos/Tan use the bit-exact TrigKernel in Query and match exact IEEE-754 double bits.
        foreach ((string exprText, ulong expectedBits) in new[]
        {
            ("Sin(0)", 0x0000_0000_0000_0000UL),
            ("Cos(0)", 0x3FF0_0000_0000_0000UL),
            ("Tan(1)", 0x3FF8_EB24_5CBE_E3A7UL),
        })
        {
            using BoundExpression bound = Bind(exprText);
            Assert.True(bound.Evaluate(EmptyRow.Instance), bound.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.R8, bound.Value.Vt);
            Assert.Equal(expectedBits, BitConverter.DoubleToUInt64Bits(bound.Value.Double));
        }

        using BoundExpression atnMax = Bind("Atn(1E308)");
        Assert.True(atnMax.Evaluate(EmptyRow.Instance));
        Assert.Equal(1.5707963267948966, atnMax.Value.Double);
    }
}
